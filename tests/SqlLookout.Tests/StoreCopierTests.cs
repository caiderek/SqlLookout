using Microsoft.Data.Sqlite;
using SqlLookout.Core;
using SqlLookout.Service;
using SqlLookout.Storage;

namespace SqlLookout.Tests;

/// <summary>copy-to-sqlserver: a SQLite data file copied into a real, empty SQL Server database.</summary>
[Collection(SqlServerTestDb.LocalServerCollection)]
public sealed class StoreCopierTests : IAsyncLifetime
{
    private static readonly DateTime T0 = new(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc);
    private readonly FakeSecretProtector _protector = new();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "slk-copy-" + Guid.NewGuid().ToString("N"));
    private string File => Path.Combine(_folder, "sqllookout.db");
    private SqlServerTestDb _db = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        _db = await SqlServerTestDb.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
        await _db.DisposeAsync();
    }

    private async Task FillSqliteAsync()
    {
        await using (var settings = new SettingsStore(File, _protector))
        {
            await settings.InitializeAsync();
            await settings.CreateAdminAsync("admin-user", "a-long-password");
            await settings.SaveInstanceAsync(new InstanceRecord("prod", "PROD01", AuthModes.Sql, "monitor", EncryptModes.Trust, true, false, "tempdb"), "pw-for-prod", isNew: true);
        }
        await using (var history = new SqliteHistoryStore(File))
        {
            await history.InitializeAsync();
            var longSubject = new string('x', 500);
            await history.AppendAsync("prod", "disk", T0, TimeSpan.FromMilliseconds(5),
                CollectionResult.Ok([new Sample("free", "C:\\", 7), new Sample("free", longSubject, 8)]));
            await history.AppendAsync("prod", "disk", T0.AddMinutes(1), TimeSpan.FromMilliseconds(5),
                CollectionResult.Ok([new Sample("free", "C:\\", 6)]));
            await history.UpsertAlertAsync(new AlertRecord("prod|disk|C:\\", "prod", "Warning", "Disk low", "6 GB free", T0, T0, null));
            await history.SetStateAsync("last-summary", "2026-12-01");
        }
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Settings_and_history_arrive_and_keep_working_on_SQL_Server()
    {
        await FillSqliteAsync();

        var counts = await StoreCopier.CopyAsync(File, _db.ConnectionString, _protector);

        Assert.Equal(2, counts.Single(c => c.Table == "Runs").Rows);
        Assert.Equal(3, counts.Single(c => c.Table == "Samples").Rows);

        await using var settings = SettingsStore.ForSqlServer(_db.ConnectionString, _protector);
        await settings.InitializeAsync();
        Assert.Equal(LoginResult.Ok, await settings.VerifyLoginAsync("admin-user", "a-long-password", DateTime.UtcNow));
        Assert.Equal("tempdb", (await settings.GetInstanceAsync("PROD"))!.IgnoredDatabases);
        Assert.Contains("pw-for-prod", await settings.GetConnectionStringAsync("prod"));

        await using var history = new SqlServerHistoryStore(_db.ConnectionString);
        await history.InitializeAsync();
        var latest = await history.GetLatestAsync("prod");
        Assert.Equal(6, latest.Single(s => s.Sample.Subject == "C:\\").Sample.Value);
        Assert.Equal(400, latest.Single(s => s.Sample.Subject != "C:\\").Sample.Subject!.Length);
        Assert.Equal("Disk low", Assert.Single(await history.GetActiveAlertsAsync()).Title);
        Assert.Equal("2026-12-01", await history.GetStateAsync("last-summary"));

        // New rows go on after the copied ones: the copied ids do not collide with new ones.
        await history.AppendAsync("prod", "disk", T0.AddMinutes(2), TimeSpan.FromMilliseconds(5), CollectionResult.Ok([new Sample("free", "C:\\", 5)]));
        Assert.Equal(3, (await history.GetRecentRunsAsync("prod", "disk", 10)).Count);
        Assert.Equal(5, (await history.GetLatestAsync("prod")).Single(s => s.Sample.Subject == "C:\\").Sample.Value);
    }

    [Fact]
    public async Task A_database_that_already_holds_data_is_refused_and_left_as_it_was()
    {
        await FillSqliteAsync();
        await using (var existing = SettingsStore.ForSqlServer(_db.ConnectionString, _protector))
        {
            await existing.InitializeAsync();
            await existing.CreateAdminAsync("someone-else", "another-long-password");
        }

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StoreCopier.CopyAsync(File, _db.ConnectionString, _protector));

        Assert.Contains("already holds", refused.Message);
        Assert.Equal("someone-else", await _db.ScalarAsync("SELECT STRING_AGG(UserName, ',') FROM Users;"));
        Assert.Equal(0, await _db.ScalarAsync("SELECT COUNT(*) FROM Instances;"));
    }

    [Fact]
    public async Task Keys_that_SQL_Server_counts_as_the_same_are_copied_once()
    {
        await FillSqliteAsync();
        await using (var raw = new SqliteConnection($"Data Source={File};Pooling=False"))
        {
            await raw.OpenAsync();
            await using var cmd = raw.CreateCommand();
            // SQL Server ignores trailing spaces, and the usual Chinese collations ignore full / half width; SQLite does not.
            cmd.CommandText = """
                INSERT INTO SampleKeys (Instance, Collector, Metric, Subject, HasSubject) VALUES
                  ('prod', 'files', 'size', 'log', 1), ('prod', 'files', 'size', 'log ', 1),
                  ('prod', 'files', 'size', 'ABC', 1), ('prod', 'files', 'size', 'ＡＢＣ', 1);
                INSERT INTO State (Key, Value) VALUES ('mark', 'a'), ('mark ', 'b');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        await StoreCopier.CopyAsync(File, _db.ConnectionString, _protector);

        Assert.Equal(1, await _db.ScalarAsync("SELECT COUNT(*) FROM SampleKeys WHERE Collector = 'files' AND Subject = 'log';"));
        Assert.Equal(1, await _db.ScalarAsync("SELECT COUNT(*) FROM SampleKeys WHERE Collector = 'files' AND Subject = 'ABC';"));
        Assert.Equal(1, await _db.ScalarAsync("SELECT COUNT(*) FROM State WHERE [Key] = 'mark';"));
        Assert.Equal("a", await _db.ScalarAsync("SELECT Value FROM State WHERE [Key] = 'mark';"));
    }
}
