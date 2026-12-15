using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlLookout.Core;
using SqlLookout.Storage;

namespace SqlLookout.Tests;

/// <summary>Schema version 2 of the SQL Server history store: conversion of a version 1 database, compression, purge.</summary>
[Collection(SqlServerTestDb.LocalServerCollection)]
public sealed class SqlServerHistoryMigrationTests : IAsyncLifetime
{
    private static readonly DateTime T0 = new(2026, 10, 19, 1, 0, 0, DateTimeKind.Utc);
    private SqlServerTestDb _db = null!;

    public async Task InitializeAsync() => _db = await SqlServerTestDb.CreateAsync();

    public async Task DisposeAsync() => await _db.DisposeAsync();

    /// <summary>The version 1 layout exactly as the old store created it (copy, so these tests keep working when the code moves on).</summary>
    private const string V1Ddl = """
        CREATE TABLE Runs (
            Id         BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
            Instance   NVARCHAR(64)  COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
            Collector  NVARCHAR(64)  NOT NULL,
            StartedUtc NVARCHAR(24)  NOT NULL,
            DurationMs BIGINT        NOT NULL,
            Status     NVARCHAR(32)  NOT NULL,
            Message    NVARCHAR(MAX) NULL
        );
        CREATE TABLE Samples (
            Id           BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
            RunId        BIGINT        NOT NULL REFERENCES Runs(Id) ON DELETE CASCADE,
            Instance     NVARCHAR(64)  COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
            Collector    NVARCHAR(64)  NOT NULL,
            CollectedUtc NVARCHAR(24)  NOT NULL,
            Metric       NVARCHAR(128) NOT NULL,
            Subject      NVARCHAR(400) NULL,
            Value        FLOAT         NULL,
            [Text]       NVARCHAR(MAX) NULL
        );
        CREATE TABLE SampleKeys (
            Instance   NVARCHAR(64)  COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
            Collector  NVARCHAR(64)  NOT NULL,
            Metric     NVARCHAR(128) NOT NULL,
            Subject    NVARCHAR(400) NOT NULL,
            HasSubject INT           NOT NULL,
            PRIMARY KEY NONCLUSTERED (Instance, Collector, Metric, Subject, HasSubject)
        );
        CREATE TABLE Alerts ([Key] NVARCHAR(450) NOT NULL PRIMARY KEY, Instance NVARCHAR(64) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
            Severity NVARCHAR(32) NOT NULL, Title NVARCHAR(MAX) NOT NULL, Detail NVARCHAR(MAX) NOT NULL,
            FirstUtc NVARCHAR(24) NOT NULL, LastNotifiedUtc NVARCHAR(24) NOT NULL, ResolvedUtc NVARCHAR(24) NULL);
        CREATE TABLE AlertLog (Id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY, [Key] NVARCHAR(450) NOT NULL,
            Instance NVARCHAR(64) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, Severity NVARCHAR(32) NOT NULL,
            Title NVARCHAR(MAX) NOT NULL, Detail NVARCHAR(MAX) NOT NULL, FirstUtc NVARCHAR(24) NOT NULL, ResolvedUtc NVARCHAR(24) NULL);
        CREATE TABLE State ([Key] NVARCHAR(256) NOT NULL PRIMARY KEY, [Value] NVARCHAR(MAX) NOT NULL);
        CREATE TABLE SchemaVersion (Version INT NOT NULL);
        INSERT INTO SchemaVersion (Version) VALUES (1);
        CREATE INDEX IX_Samples_Lookup ON Samples (Instance, Collector, Metric, Subject, CollectedUtc);
        CREATE INDEX IX_Samples_Series ON Samples (Instance, Metric, Subject, CollectedUtc);
        CREATE INDEX IX_Samples_Time ON Samples (CollectedUtc);
        CREATE INDEX IX_Samples_Run ON Samples (RunId);
        CREATE INDEX IX_Runs_Time ON Runs (StartedUtc);
        CREATE INDEX IX_Runs_Lookup ON Runs (Instance, Collector, Id);
        CREATE INDEX IX_AlertLog_Key ON AlertLog ([Key], ResolvedUtc);
        CREATE INDEX IX_AlertLog_Time ON AlertLog (FirstUtc);
        """;

    private sealed record RunData(string Instance, string Collector, DateTime When, CollectionResult Result, TimeSpan Duration);

    private static readonly string LongSubject = new('q', 400);

    /// <summary>Ten rounds of runs for two instances and two collectors: subjects, no subject, a long subject, text, null values.</summary>
    private static List<RunData> Model(int rounds = 10)
    {
        var runs = new List<RunData>();
        for (var i = 0; i < rounds; i++)
        {
            var t = T0.AddMinutes(5 * i).AddMilliseconds(123);
            foreach (var instance in new[] { "srv", "Other" })
            {
                runs.Add(new RunData(instance, "disk", t, CollectionResult.Ok([
                    new Sample("free", "C:\\", i), new Sample("free", "D:\\", 100 + i), new Sample("free", LongSubject, 7 + i),
                    new Sample("age", "Sales", null), new Sample("free", "", 5)]), TimeSpan.FromMilliseconds(40 + i)));
                runs.Add(new RunData(instance, "cpu", t, CollectionResult.Ok([
                    new Sample("cpu_pct", null, 10 + i), new Sample("note", null, null, "hello " + i)]), TimeSpan.FromMilliseconds(5)));
            }
            if (i % 4 == 0)
                runs.Add(new RunData("srv", "backup", t, CollectionResult.Unsupported("not here " + i), TimeSpan.Zero));
        }
        return runs;
    }

    private static string V1Time(DateTime t) => t.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>Writes runs into the version 1 tables the way the old store did (SQL as it was).</summary>
    private static async Task FillV1Async(string connectionString, IEnumerable<RunData> runs)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync();
        foreach (var run in runs)
        {
            long id;
            await using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO Runs (Instance, Collector, StartedUtc, DurationMs, Status, Message) OUTPUT INSERTED.Id VALUES (@i, @c, @t, @d, @s, @m);";
                cmd.Parameters.AddWithValue("@i", run.Instance);
                cmd.Parameters.AddWithValue("@c", run.Collector);
                cmd.Parameters.AddWithValue("@t", V1Time(run.When));
                cmd.Parameters.AddWithValue("@d", (long)run.Duration.TotalMilliseconds);
                cmd.Parameters.AddWithValue("@s", run.Result.Status.ToString());
                cmd.Parameters.AddWithValue("@m", (object?)run.Result.Message ?? DBNull.Value);
                id = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }
            foreach (var s in run.Result.Samples)
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    IF NOT EXISTS (SELECT 1 FROM SampleKeys WHERE Instance = @i AND Collector = @c AND Metric = @m AND Subject = @s AND HasSubject = @h)
                        INSERT INTO SampleKeys (Instance, Collector, Metric, Subject, HasSubject) VALUES (@i, @c, @m, @s, @h);
                    INSERT INTO Samples (RunId, Instance, Collector, CollectedUtc, Metric, Subject, Value, [Text]) VALUES (@r, @i, @c, @t, @m, @sn, @v, @x);
                    """;
                cmd.Parameters.AddWithValue("@r", id);
                cmd.Parameters.AddWithValue("@i", run.Instance);
                cmd.Parameters.AddWithValue("@c", run.Collector);
                cmd.Parameters.AddWithValue("@t", V1Time(run.When));
                cmd.Parameters.AddWithValue("@m", s.Metric);
                cmd.Parameters.AddWithValue("@s", s.Subject ?? "");
                cmd.Parameters.AddWithValue("@h", s.Subject is null ? 0 : 1);
                cmd.Parameters.AddWithValue("@sn", (object?)s.Subject ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@v", (object?)s.Value ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@x", (object?)s.Text ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync();
            }
        }
    }

    private static async Task AppendAllAsync(SqlServerHistoryStore store, IEnumerable<RunData> runs)
    {
        foreach (var r in runs) await store.AppendAsync(r.Instance, r.Collector, r.When, r.Duration, r.Result);
    }

    private async Task<bool> LegacyTablesExistAsync() =>
        await _db.ScalarAsync("SELECT OBJECT_ID(N'Runs_v1', N'U');") is not DBNull and not null
        || await _db.ScalarAsync("SELECT OBJECT_ID(N'Samples_v1', N'U');") is not DBNull and not null;

    private async Task<List<string>> ListAsync(string sql)
    {
        await using var c = new SqlConnection(_db.ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        var list = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(r.GetString(0));
        return list;
    }

    private static async Task MigrateAllAsync(SqlServerHistoryStore store, DateTime? keepSince = null)
    {
        var guard = 0;
        while (await store.MigrateBatchAsync(keepSince, CancellationToken.None)) Assert.True(++guard < 1000, "migration does not finish");
    }

    /// <summary>Everything the interface can return for the model's instances, so two stores can be compared.</summary>
    private static async Task<List<object>> ReadAllAsync(SqlServerHistoryStore store)
    {
        var all = new List<object> { await store.ListInstancesAsync() };
        foreach (var instance in new[] { "srv", "Other", "none" })
        {
            all.Add(await store.GetLatestAsync(instance));
            foreach (var collector in new[] { "disk", "cpu", "backup" })
            {
                all.Add(await store.GetRecentRunsAsync(instance, collector, 7));
                all.Add(await store.GetRecentRunsAsync(instance, collector, 1000));
            }
            foreach (var (metric, subject) in new (string, string?)[]
                     { ("free", "C:\\"), ("free", "D:\\"), ("free", LongSubject), ("free", new string('q', 450)), ("free", ""), ("free", null),
                       ("age", "Sales"), ("cpu_pct", null), ("note", null), ("nothing", null) })
            {
                all.Add(await store.GetSeriesAsync(instance, metric, subject, T0));
                all.Add(await store.GetSeriesAsync(instance, metric, subject, T0.AddMinutes(22)));
            }
        }
        return all;
    }

    [Fact]
    public async Task A_version_1_database_gives_the_same_answers_after_it_is_opened_and_converted()
    {
        var model = Model();
        await _db.ExecuteAsync(V1Ddl);
        await FillV1Async(_db.ConnectionString, model);
        await _db.ExecuteAsync("INSERT INTO State ([Key], [Value]) VALUES ('k', 'v');");

        // The same history written by the version 2 code in another database is what version 1 would have answered.
        await using var reference = await SqlServerTestDb.CreateAsync();
        await using var expected = new SqlServerHistoryStore(reference.ConnectionString);
        await expected.InitializeAsync();
        await AppendAllAsync(expected, model);
        var want = await ReadAllAsync(expected);

        await using var store = new SqlServerHistoryStore(_db.ConnectionString) { MigrationBatchRuns = 7 };
        await store.InitializeAsync();

        // Opening is quick and leaves the old rows where they were; the version is 2 and the old tables carry a suffix.
        Assert.Equal(2, await _db.ScalarAsync("SELECT MAX(Version) FROM SchemaVersion;"));
        Assert.NotEqual(0L, Convert.ToInt64(await _db.ScalarAsync("SELECT COUNT(*) FROM Samples_v1;")));
        Assert.Equal(0L, Convert.ToInt64(await _db.ScalarAsync("SELECT COUNT(*) FROM Points;")));
        Assert.Equal("v", await store.GetStateAsync("k"));

        // A read-only program (the MCP server) can open a database that is still being converted.
        await using (var reader = new SqlServerHistoryStore(_db.ConnectionString, readOnly: true))
            await reader.InitializeAsync();

        // The newest runs come first: after one batch the latest value of every series is already there.
        Assert.True(await store.MigrateBatchAsync(CancellationToken.None));
        Assert.Equal(9, (await store.GetLatestAsync("srv")).Single(s => s.Sample.Metric == "cpu_pct").Sample.Value - 10);

        await MigrateAllAsync(store);

        Assert.False(await LegacyTablesExistAsync());
        Assert.Equal(model.Sum(r => r.Result.Samples.Count), Convert.ToInt32(await _db.ScalarAsync("SELECT COUNT(*) FROM Points;")));
        var got = await ReadAllAsync(store);
        Assert.Equal(want.Count, got.Count);
        for (var i = 0; i < want.Count; i++) Assert.Equal(want[i], got[i]);

        // Spot checks against the data itself.
        var latest = await store.GetLatestAsync("srv");
        Assert.Equal(400, latest.Where(s => s.Sample.Subject?.StartsWith('q') == true).Select(s => s.Sample.Subject!.Length).Single());
        Assert.Equal("hello 9", latest.Single(s => s.Sample.Metric == "note").Sample.Text);
        Assert.Null(latest.Single(s => s.Sample.Subject == "Sales").Sample.Value);
        Assert.Contains(latest, s => s.Sample.Subject == "" && s.Sample.Value == 5);
        Assert.Equal(DateTimeKind.Utc, latest[0].CollectedUtc.Kind);
        Assert.Equal(T0.AddMinutes(45).AddMilliseconds(123), latest[0].CollectedUtc);
    }

    [Fact]
    public async Task A_conversion_stopped_after_one_batch_continues_after_a_restart_and_keeps_new_runs()
    {
        var model = Model(rounds: 6);
        await _db.ExecuteAsync(V1Ddl);
        await FillV1Async(_db.ConnectionString, model);
        var oldRuns = Convert.ToInt64(await _db.ScalarAsync("SELECT COUNT(*) FROM Runs;"));
        var oldSamples = model.Sum(r => r.Result.Samples.Count);

        var newWhen = T0.AddDays(1);
        await using (var first = new SqlServerHistoryStore(_db.ConnectionString) { MigrationBatchRuns = 5 })
        {
            await first.InitializeAsync();
            // A collection that arrives while the old rows are still waiting.
            await first.AppendAsync("srv", "cpu", newWhen, TimeSpan.Zero, CollectionResult.Ok([new Sample("cpu_pct", null, 99)]));
            Assert.True(await first.MigrateBatchAsync(CancellationToken.None));
            await first.AppendAsync("srv", "cpu", newWhen.AddMinutes(5), TimeSpan.Zero, CollectionResult.Ok([new Sample("cpu_pct", null, 98)]));
        }

        await using (var second = new SqlServerHistoryStore(_db.ConnectionString) { MigrationBatchRuns = 5 })
        {
            await second.InitializeAsync();
            Assert.True(await LegacyTablesExistAsync());
            Assert.True(await second.MigrateBatchAsync(CancellationToken.None));
            await MigrateAllAsync(second);
            await second.AppendAsync("srv", "cpu", newWhen.AddMinutes(10), TimeSpan.Zero, CollectionResult.Ok([new Sample("cpu_pct", null, 97)]));

            Assert.False(await LegacyTablesExistAsync());
            Assert.Equal(oldRuns + 3, Convert.ToInt64(await _db.ScalarAsync("SELECT COUNT(*) FROM Runs;")));
            Assert.Equal(oldRuns + 3, Convert.ToInt64(await _db.ScalarAsync("SELECT COUNT(DISTINCT Id) FROM Runs;")));
            Assert.Equal(oldSamples + 3, Convert.ToInt32(await _db.ScalarAsync("SELECT COUNT(*) FROM Points;")));
            // Old runs kept their ids; the runs written during the conversion have higher ones.
            Assert.Equal(1L, Convert.ToInt64(await _db.ScalarAsync("SELECT MIN(Id) FROM Runs;")));
            Assert.Equal(oldRuns, Convert.ToInt64(await _db.ScalarAsync("SELECT COUNT(*) FROM Runs WHERE StartedUtc < '2026-10-20';")));
            Assert.Equal(oldRuns, Convert.ToInt64(await _db.ScalarAsync("SELECT MAX(Id) FROM Runs WHERE StartedUtc < '2026-10-20';")));
            Assert.Equal(3L, Convert.ToInt64(await _db.ScalarAsync($"SELECT COUNT(*) FROM Runs WHERE Id > {oldRuns};")));

            var cpu = await second.GetSeriesAsync("srv", "cpu_pct", null, T0);
            Assert.Equal(6 + 3, cpu.Count);
            Assert.Equal([99, 98, 97], cpu.TakeLast(3).Select(p => p.Value));
            Assert.Equal(97, (await second.GetLatestAsync("srv")).Single(s => s.Sample.Metric == "cpu_pct").Sample.Value);
            Assert.Equal(9, (await second.GetRecentRunsAsync("srv", "cpu", 100)).Count);
        }
    }

    [Fact]
    public async Task Runs_older_than_the_cutoff_are_dropped_not_moved()
    {
        await _db.ExecuteAsync(V1Ddl);
        await FillV1Async(_db.ConnectionString, Model(rounds: 6));

        await using var store = new SqlServerHistoryStore(_db.ConnectionString) { MigrationBatchRuns = 4 };
        await store.InitializeAsync();
        await MigrateAllAsync(store, keepSince: T0.AddMinutes(15));

        Assert.False(await LegacyTablesExistAsync());
        Assert.Equal(T0.AddMinutes(15).AddMilliseconds(123), (await store.GetSeriesAsync("srv", "cpu_pct", null, T0)).First().Utc);
        Assert.Equal(3, (await store.GetSeriesAsync("srv", "cpu_pct", null, T0)).Count);
        // The old runs themselves go too, not only their readings.
        Assert.Equal(0L, Convert.ToInt64(await _db.ScalarAsync(
            $"SELECT COUNT(*) FROM Runs WHERE StartedUtc < '{T0.AddMinutes(15):yyyy-MM-ddTHH:mm:ss}';")));
    }

    [Fact]
    public async Task Without_compression_support_everything_works_and_nothing_is_compressed()
    {
        await using var store = new SqlServerHistoryStore(_db.ConnectionString) { Compression = false };
        await store.InitializeAsync();
        await AppendAllAsync(store, Model(rounds: 3));

        Assert.Equal(0L, Convert.ToInt64(await _db.ScalarAsync(
            "SELECT COUNT(*) FROM sys.partitions WHERE object_id IN (OBJECT_ID(N'Points'), OBJECT_ID(N'Runs'), OBJECT_ID(N'Series')) AND data_compression <> 0;")));
        Assert.Equal(3, (await store.GetSeriesAsync("srv", "cpu_pct", null, T0)).Count);
    }

    [Fact]
    public async Task Tables_are_page_compressed_by_default_where_the_server_allows_it()
    {
        await using var store = new SqlServerHistoryStore(_db.ConnectionString);
        await store.InitializeAsync();

        var compressed = Convert.ToInt64(await _db.ScalarAsync(
            "SELECT COUNT(*) FROM sys.partitions WHERE object_id IN (OBJECT_ID(N'Points'), OBJECT_ID(N'Runs'), OBJECT_ID(N'Series')) AND data_compression_desc = 'PAGE';"));
        // CX_Points, IX_Points_Time, Runs PK, IX_Runs_Time, IX_Runs_Lookup, Series PK, UQ_Series_Key
        Assert.True(compressed == 7L, "compressed partitions: " + compressed + " of " + string.Join(", ",
            await ListAsync("SELECT CONVERT(NVARCHAR(200), OBJECT_NAME(p.object_id)) COLLATE DATABASE_DEFAULT + N'.' + CONVERT(NVARCHAR(200), ISNULL(i.name, N'heap')) COLLATE DATABASE_DEFAULT + N'=' + CONVERT(NVARCHAR(50), p.data_compression_desc) COLLATE DATABASE_DEFAULT FROM sys.partitions p JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id WHERE p.object_id IN (OBJECT_ID(N'Points'), OBJECT_ID(N'Runs'), OBJECT_ID(N'Series'))")));
    }

    [Fact]
    public async Task Purge_removes_old_readings_and_series_with_none_left_and_keeps_the_rest()
    {
        await using var store = new SqlServerHistoryStore(_db.ConnectionString) { PurgeBatchSize = 3, PointPurgeBatchSize = 4 };
        await store.InitializeAsync();
        for (var i = 0; i < 8; i++)
            await store.AppendAsync("srv", "disk", T0.AddMinutes(i), TimeSpan.Zero, CollectionResult.Ok([new Sample("free", "C:\\", i), new Sample("free", "D:\\", i)]));
        await store.AppendAsync("srv", "old", T0, TimeSpan.Zero, CollectionResult.Ok([new Sample("gone", null, 1)]));

        var removed = await store.PurgeOlderThanAsync(T0.AddMinutes(5));

        Assert.Equal(5 + 1, removed);
        Assert.Equal(6L, Convert.ToInt64(await _db.ScalarAsync("SELECT COUNT(*) FROM Points;")));
        Assert.Equal(2L, Convert.ToInt64(await _db.ScalarAsync("SELECT COUNT(*) FROM Series;")));
        Assert.Equal([5.0, 6.0, 7.0], (await store.GetSeriesAsync("srv", "free", "C:\\", T0)).Select(p => p.Value));
        Assert.Equal(2, (await store.GetLatestAsync("srv")).Count);

        // A series that was forgotten is created again when it returns (the key cache was cleared too).
        await store.AppendAsync("srv", "old", T0.AddMinutes(9), TimeSpan.Zero, CollectionResult.Ok([new Sample("gone", null, 2)]));
        Assert.Equal(2, (await store.GetLatestAsync("srv")).Single(s => s.Sample.Metric == "gone").Sample.Value);
    }
}
