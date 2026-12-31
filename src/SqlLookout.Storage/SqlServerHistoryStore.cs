using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using SqlLookout.Core;

namespace SqlLookout.Storage;

/// <summary>
/// <see cref="IHistoryStore"/> in a SQL Server database that belongs to SqlLookout. Same tables and meaning as the SQLite
/// store. Schema version 2: each combination of instance, collector, metric and subject is one row of Series, and the
/// readings are narrow, page-compressed rows of Points keyed by (series, time). Alert times are fixed-width UTC text.
/// Values longer than the key columns allow are cut (see the Max constants). A version 1 database is converted when it is
/// opened (the old tables are renamed) and its rows are moved in the background by MigrateBatchAsync.
/// </summary>
public sealed class SqlServerHistoryStore : IHistoryStore
{
    private const int SchemaVersion = 2;
    private const string TimeFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    private const int MaxSubject = 400;
    private const int MaxKey = 450;
    private const string CaseInsensitive = "SQL_Latin1_General_CP1_CI_AS";

    private readonly string _connectionString;
    private SqlConnection _connection;
    private readonly bool _readOnly;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<(string Instance, string Collector, string Metric, string? Subject), int> _knownKeys = [];
    private bool _compress;

    private readonly record struct GateSlot(string Method, long WaitedTicks, long StartedTicks);

    /// <summary>Runs deleted per statement when purging, so each transaction and the log stay small.</summary>
    public int PurgeBatchSize { get; init; } = 5000;

    /// <summary>Readings deleted per statement when purging; below SQL Server's 5000-lock escalation limit so a purge never locks the whole table.</summary>
    public int PointPurgeBatchSize { get; init; } = 4000;

    /// <summary>Create the tables and indexes with page compression. Falls back to none when the server does not offer it; false forces that.</summary>
    public bool Compression { get; init; } = true;

    public HistoryLocation Location
    {
        get
        {
            var parts = new SqlConnectionStringBuilder(_connectionString);
            return new(parts.DataSource, parts.InitialCatalog, null);
        }
    }

    /// <param name="readOnly">Nothing is created or changed and every write method throws. Used by the MCP server.</param>
    public SqlServerHistoryStore(string connectionString, bool readOnly = false)
    {
        _readOnly = readOnly;
        _connectionString = connectionString;
        _connection = new SqlConnection(connectionString);
    }

    private async Task<GateSlot> EnterAsync(CancellationToken ct, [CallerMemberName] string method = "")
    {
        var asked = Stopwatch.GetTimestamp();
        await _gate.WaitAsync(ct);
        try
        {
            await EnsureLiveAsync(ct);
        }
        catch
        {
            _gate.Release();
            throw;
        }
        var got = Stopwatch.GetTimestamp();
        return new GateSlot(method, got - asked, got);
    }

    /// <summary>
    /// A connection that the server or the network closed still looks open until it is used, and the pool cannot tell
    /// either. A one-row query finds out; a broken connection is replaced, with the pool emptied of its dead siblings.
    /// </summary>
    private async Task EnsureLiveAsync(CancellationToken ct)
    {
        if (_connection.State == ConnectionState.Open)
        {
            try
            {
                await using var ping = _connection.CreateCommand();
                ping.CommandText = "SELECT 1;";
                await ping.ExecuteScalarAsync(ct);
                return;
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
            }
        }
        // A broken connection object is not reused: it is dropped, together with the pool's dead siblings, and a new one is opened.
        try
        {
            SqlConnection.ClearPool(_connection);
            await _connection.DisposeAsync();
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
        }
        _connection = new SqlConnection(_connectionString);
        await _connection.OpenAsync(ct);
    }

    private void Leave(GateSlot slot)
    {
        StoreTrace.Current?.Add(slot.Method, slot.WaitedTicks, Stopwatch.GetTimestamp() - slot.StartedTicks);
        _gate.Release();
    }

    private void RequireWritable()
    {
        if (_readOnly) throw new InvalidOperationException("This history store was opened read-only.");
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _connection.OpenAsync(ct);
        const string notHistory = "This is not a SqlLookout history database of a version this program can read.";
        // The table is looked up first: a query that names a missing table fails when it is compiled, not when it runs.
        int? version = null;
        await using (var check = _connection.CreateCommand())
        {
            check.CommandText = "SELECT OBJECT_ID(N'SchemaVersion', N'U');";
            if (await check.ExecuteScalarAsync(ct) is not (null or DBNull))
            {
                check.CommandText = "SELECT MAX(Version) FROM SchemaVersion;";
                if (await check.ExecuteScalarAsync(ct) is int v) version = v;
            }
        }

        if (_readOnly)
        {
            // A version 1 database has to be opened by the service once (which converts it); this program cannot read its layout.
            if (version != SchemaVersion) throw new InvalidOperationException(notHistory);
            return;
        }

        if (version > SchemaVersion) throw new InvalidOperationException(notHistory);

        var compress = Compression && await CompressionSupportedAsync(ct);
        _compress = compress;

        // A database whose tables came from version 1 (with or without the version row) is converted below.
        var legacy = version == 1;
        if (version is null)
        {
            await using var probe = _connection.CreateCommand();
            probe.CommandText = "SELECT OBJECT_ID(N'Samples', N'U');";
            legacy = await probe.ExecuteScalarAsync(ct) is not (null or DBNull);
        }

        if (legacy) await UpgradeFromVersion1Async(compress, ct);
        else await CreateTablesAsync(compress, 1, null, ct);
    }

    /// <summary>True when the server accepts DATA_COMPRESSION (Enterprise, or any edition since 2016 SP1); older Standard editions do not.</summary>
    private async Task<bool> CompressionSupportedAsync(CancellationToken ct)
    {
        try
        {
            await ExecuteAsync("CREATE TABLE #slk_compression_probe (a INT) WITH (DATA_COMPRESSION = PAGE); DROP TABLE #slk_compression_probe;", ct);
            return true;
        }
        catch (SqlException)
        {
            return false;
        }
    }

    /// <summary>
    /// Version 1 to 2 without copying anything now: the old history tables are renamed with the suffix _v1, the new tables
    /// are created next to them and the version is set, all in one transaction. The old rows are moved afterwards, a
    /// batch at a time, by <see cref="MigrateBatchAsync(CancellationToken)"/>. New run ids start above the old ones, so
    /// the old runs keep their ids without colliding with runs written in the meantime.
    /// </summary>
    private async Task UpgradeFromVersion1Async(bool compress, CancellationToken ct)
    {
        await using var tx = (SqlTransaction)await _connection.BeginTransactionAsync(ct);
        long seed = 1;
        await using (var cmd = _connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT CONVERT(BIGINT, IDENT_CURRENT(N'Runs')) WHERE OBJECT_ID(N'Runs', N'U') IS NOT NULL;";
            if (await cmd.ExecuteScalarAsync(ct) is long last) seed = last + 1;
            cmd.CommandText = """
                IF OBJECT_ID(N'Samples', N'U') IS NOT NULL EXEC sp_rename N'Samples', N'Samples_v1';
                IF OBJECT_ID(N'Runs', N'U') IS NOT NULL EXEC sp_rename N'Runs', N'Runs_v1';
                IF OBJECT_ID(N'SampleKeys', N'U') IS NOT NULL DROP TABLE SampleKeys;
                -- The move reads the old readings by RunId only. The three wide indexes were most of the old size; dropping
                -- them frees that space at once and makes each batch's delete cheaper.
                IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Samples_Lookup' AND object_id = OBJECT_ID(N'Samples_v1')) DROP INDEX IX_Samples_Lookup ON Samples_v1;
                IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Samples_Series' AND object_id = OBJECT_ID(N'Samples_v1')) DROP INDEX IX_Samples_Series ON Samples_v1;
                IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Samples_Time' AND object_id = OBJECT_ID(N'Samples_v1')) DROP INDEX IX_Samples_Time ON Samples_v1;
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Samples_Run' AND object_id = OBJECT_ID(N'Samples_v1')) AND OBJECT_ID(N'Samples_v1', N'U') IS NOT NULL
                    CREATE INDEX IX_Samples_Run ON Samples_v1 (RunId);
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await CreateTablesAsync(compress, seed, tx, ct);
        await using (var cmd = _connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "IF EXISTS (SELECT 1 FROM SchemaVersion) UPDATE SchemaVersion SET Version = 2; ELSE INSERT INTO SchemaVersion (Version) VALUES (2);";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private async Task CreateTablesAsync(bool compress, long runSeed, SqlTransaction? tx, CancellationToken ct)
    {
        var table = compress ? " WITH (DATA_COMPRESSION = PAGE)" : "";
        var constraint = table; // a constraint index does not inherit the table setting
        await ExecuteAsync($"""
            IF OBJECT_ID(N'Series', N'U') IS NULL
            CREATE TABLE Series (
                Id         INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Series PRIMARY KEY,
                Instance   NVARCHAR(64)  COLLATE {CaseInsensitive} NOT NULL,
                Collector  NVARCHAR(64)  NOT NULL,
                Metric     NVARCHAR(128) NOT NULL,
                Subject    NVARCHAR({MaxSubject}) NOT NULL,
                HasSubject BIT           NOT NULL,
                CONSTRAINT UQ_Series_Key UNIQUE (Instance, Collector, Metric, Subject, HasSubject){constraint}
            ){table};
            IF OBJECT_ID(N'Runs', N'U') IS NULL
            CREATE TABLE Runs (
                Id         BIGINT IDENTITY({runSeed},1) NOT NULL CONSTRAINT PK_Runs PRIMARY KEY,
                Instance   NVARCHAR(64)  COLLATE {CaseInsensitive} NOT NULL,
                Collector  NVARCHAR(64)  NOT NULL,
                StartedUtc DATETIME2(3)  NOT NULL,
                DurationMs BIGINT        NOT NULL,
                Status     NVARCHAR(32)  NOT NULL,
                Message    NVARCHAR(MAX) NULL
            ){table};
            IF OBJECT_ID(N'Points', N'U') IS NULL
            CREATE TABLE Points (
                SeriesId     INT           NOT NULL,
                CollectedUtc DATETIME2(3)  NOT NULL,
                RunId        BIGINT        NOT NULL,
                Value        FLOAT         NULL,
                [Text]       NVARCHAR(MAX) NULL
            ){table};
            IF OBJECT_ID(N'Alerts', N'U') IS NULL
            CREATE TABLE Alerts (
                [Key]           NVARCHAR({MaxKey}) NOT NULL PRIMARY KEY,
                Instance        NVARCHAR(64)  COLLATE {CaseInsensitive} NOT NULL,
                Severity        NVARCHAR(32)  NOT NULL,
                Title           NVARCHAR(MAX) NOT NULL,
                Detail          NVARCHAR(MAX) NOT NULL,
                FirstUtc        NVARCHAR(24)  NOT NULL,
                LastNotifiedUtc NVARCHAR(24)  NOT NULL,
                ResolvedUtc     NVARCHAR(24)  NULL
            );
            IF OBJECT_ID(N'AlertLog', N'U') IS NULL
            CREATE TABLE AlertLog (
                Id          BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                [Key]       NVARCHAR({MaxKey}) NOT NULL,
                Instance    NVARCHAR(64)  COLLATE {CaseInsensitive} NOT NULL,
                Severity    NVARCHAR(32)  NOT NULL,
                Title       NVARCHAR(MAX) NOT NULL,
                Detail      NVARCHAR(MAX) NOT NULL,
                FirstUtc    NVARCHAR(24)  NOT NULL,
                ResolvedUtc NVARCHAR(24)  NULL
            );
            IF OBJECT_ID(N'State', N'U') IS NULL
            CREATE TABLE State (
                [Key]   NVARCHAR(256) NOT NULL PRIMARY KEY,
                [Value] NVARCHAR(MAX) NOT NULL
            );
            IF OBJECT_ID(N'SchemaVersion', N'U') IS NULL
            BEGIN
                CREATE TABLE SchemaVersion (Version INT NOT NULL);
                INSERT INTO SchemaVersion (Version) VALUES ({SchemaVersion});
            END
            """, ct, tx);

        // The series are read by (SeriesId, time): the clustered key is the only index the readings need. It is not unique,
        // because one run may hold the same reading twice (SQL Server then adds a hidden number to the duplicates only).
        await CreateIndexAsync("CX_Points", "Points", "CLUSTERED", "SeriesId, CollectedUtc, RunId", compress, ct, tx);
        await CreateIndexAsync("IX_Points_Time", "Points", "", "CollectedUtc", compress, ct, tx);
        await CreateIndexAsync("IX_Runs_Time", "Runs", "", "StartedUtc", compress, ct, tx);
        await CreateIndexAsync("IX_Runs_Lookup", "Runs", "", "Instance, Collector, Id", compress, ct, tx);
        await CreateIndexAsync("IX_AlertLog_Key", "AlertLog", "", "[Key], ResolvedUtc", false, ct, tx);
        await CreateIndexAsync("IX_AlertLog_Time", "AlertLog", "", "FirstUtc", false, ct, tx);
    }

    private Task CreateIndexAsync(string name, string table, string kind, string columns, bool compress, CancellationToken ct, SqlTransaction? tx = null) =>
        ExecuteAsync($"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{name}' AND object_id = OBJECT_ID(N'{table}')) CREATE {kind} INDEX {name} ON {table} ({columns}){(compress ? " WITH (DATA_COMPRESSION = PAGE)" : "")};", ct, tx);

    /// <summary>
    /// Creates the version 1 shaped tables Runs_v1 and Samples_v1 for <c>copy-to-sqlserver</c>, which fills them from a SQLite
    /// file and then lets <see cref="MigrateBatchAsync(CancellationToken)"/> move the rows into the current tables.
    /// </summary>
    public static async Task CreateLegacyTablesAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            IF OBJECT_ID(N'Runs_v1', N'U') IS NULL
            CREATE TABLE Runs_v1 (
                Id         BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                Instance   NVARCHAR(64)  COLLATE {CaseInsensitive} NOT NULL,
                Collector  NVARCHAR(64)  NOT NULL,
                StartedUtc NVARCHAR(24)  NOT NULL,
                DurationMs BIGINT        NOT NULL,
                Status     NVARCHAR(32)  NOT NULL,
                Message    NVARCHAR(MAX) NULL
            );
            IF OBJECT_ID(N'Samples_v1', N'U') IS NULL
            BEGIN
                CREATE TABLE Samples_v1 (
                    Id           BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    RunId        BIGINT        NOT NULL,
                    Instance     NVARCHAR(64)  COLLATE {CaseInsensitive} NOT NULL,
                    Collector    NVARCHAR(64)  NOT NULL,
                    CollectedUtc NVARCHAR(24)  NOT NULL,
                    Metric       NVARCHAR(128) NOT NULL,
                    Subject      NVARCHAR({MaxSubject}) NULL,
                    Value        FLOAT         NULL,
                    [Text]       NVARCHAR(MAX) NULL
                );
                CREATE INDEX IX_Samples_Run ON Samples_v1 (RunId);
            END
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---- Moving the version 1 rows ----------------------------------------------------------------------------------

    /// <summary>Version 1 runs not moved yet (an estimate from the table statistics), or 0 when nothing is left.</summary>
    public long LegacyRunsLeft { get; private set; }

    /// <summary>Readings moved from the version 1 tables since this object was created.</summary>
    public long LegacyPointsMoved { get; private set; }

    /// <summary>Runs moved per migration batch; 0 (the default) starts at 200 and adapts to how long a batch takes.</summary>
    public int MigrationBatchRuns { get; init; }

    private int _migrationRuns;
    private bool _identityChecked;

    /// <summary>Moves one batch of the old (version 1) history into the current tables; true while more is left.</summary>
    public Task<bool> MigrateBatchAsync(CancellationToken ct) => MigrateBatchAsync(null, ct);

    /// <summary>
    /// Moves one batch of the old (version 1) history, newest runs first, into the current tables in one short transaction
    /// and deletes what was moved, so it can be stopped at any time and called again. Runs started before
    /// <paramref name="keepSinceUtc"/> are deleted without being moved. The batch size adapts so that one batch takes a
    /// second or two and collection and the web pages are not held up. Returns true while more is left; when the old
    /// tables are empty they are dropped and false is returned.
    /// </summary>
    public async Task<bool> MigrateBatchAsync(DateTime? keepSinceUtc, CancellationToken ct = default)
    {
        RequireWritable();
        var slot = await EnterAsync(ct);
        try
        {
            if (await ScalarAsync("SELECT OBJECT_ID(N'Runs_v1', N'U');", ct) is null or DBNull) return false;

            if (!_identityChecked)
            {
                // Insurance for a store that was not upgraded here (copy-to-sqlserver): new run ids must start above the old ones.
                await ExecuteAsync("""
                    DECLARE @max BIGINT = (SELECT MAX(Id) FROM Runs_v1);
                    DECLARE @next BIGINT = @max + 1;
                    IF @max IS NOT NULL AND CONVERT(BIGINT, IDENT_CURRENT(N'Runs')) <= @max DBCC CHECKIDENT (N'Runs', RESEED, @next) WITH NO_INFOMSGS;
                    """, ct);
                _identityChecked = true;
            }

            if (_migrationRuns == 0) _migrationRuns = MigrationBatchRuns > 0 ? MigrationBatchRuns : 200;
            var watch = Stopwatch.StartNew();
            long runs;
            long points;
            await using (var tx = (SqlTransaction)await _connection.BeginTransactionAsync(ct))
            {
                await using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandTimeout = 300;
                cmd.CommandText = """
                    DECLARE @lo BIGINT = (SELECT MIN(Id) FROM (SELECT TOP (@n) Id FROM Runs_v1 ORDER BY Id DESC) AS x);
                    IF @lo IS NULL
                    BEGIN
                        -- No runs left: remove readings that belong to no run (cannot happen with version 1's own constraint) and finish.
                        DECLARE @orphans INT;
                        DELETE TOP (20000) FROM Samples_v1;
                        SET @orphans = @@ROWCOUNT;
                        SELECT CONVERT(BIGINT, -1), CONVERT(BIGINT, @orphans);
                        RETURN;
                    END

                    INSERT INTO Series (Instance, Collector, Metric, Subject, HasSubject)
                    SELECT DISTINCT s.Instance, s.Collector, s.Metric, ISNULL(s.Subject, N''), CASE WHEN s.Subject IS NULL THEN 0 ELSE 1 END
                    FROM Samples_v1 s JOIN Runs_v1 r ON r.Id = s.RunId
                    WHERE s.RunId >= @lo AND (@cut IS NULL OR r.StartedUtc >= @cut)
                      AND NOT EXISTS (SELECT 1 FROM Series k WHERE k.Instance = s.Instance AND k.Collector = s.Collector AND k.Metric = s.Metric
                                        AND k.Subject = ISNULL(s.Subject, N'') AND k.HasSubject = CASE WHEN s.Subject IS NULL THEN 0 ELSE 1 END);

                    DECLARE @runs BIGINT, @points BIGINT;
                    SET IDENTITY_INSERT Runs ON;
                    INSERT INTO Runs (Id, Instance, Collector, StartedUtc, DurationMs, Status, Message)
                    SELECT r.Id, r.Instance, r.Collector, CONVERT(DATETIME2(3), r.StartedUtc, 127), r.DurationMs, r.Status, r.Message
                    FROM Runs_v1 r
                    WHERE r.Id >= @lo AND (@cut IS NULL OR r.StartedUtc >= @cut) AND NOT EXISTS (SELECT 1 FROM Runs x WHERE x.Id = r.Id);
                    SET @runs = @@ROWCOUNT;
                    SET IDENTITY_INSERT Runs OFF;

                    INSERT INTO Points (SeriesId, CollectedUtc, RunId, Value, [Text])
                    SELECT k.Id, CONVERT(DATETIME2(3), s.CollectedUtc, 127), s.RunId, s.Value, s.[Text]
                    FROM Samples_v1 s
                    JOIN Runs_v1 r ON r.Id = s.RunId
                    JOIN Series k ON k.Instance = s.Instance AND k.Collector = s.Collector AND k.Metric = s.Metric
                                 AND k.Subject = ISNULL(s.Subject, N'') AND k.HasSubject = CASE WHEN s.Subject IS NULL THEN 0 ELSE 1 END
                    WHERE s.RunId >= @lo AND (@cut IS NULL OR r.StartedUtc >= @cut);
                    SET @points = @@ROWCOUNT;

                    DELETE FROM Samples_v1 WHERE RunId >= @lo;
                    DELETE FROM Runs_v1 WHERE Id >= @lo;
                    SELECT @runs, @points;
                    """;
                cmd.Parameters.AddWithValue("@n", _migrationRuns);
                cmd.Parameters.Add(new SqlParameter("@cut", SqlDbType.NVarChar, 24) { Value = keepSinceUtc is { } k ? FormatTime(k) : DBNull.Value });
                await using (var reader = await cmd.ExecuteReaderAsync(ct))
                {
                    await reader.ReadAsync(ct);
                    runs = reader.GetInt64(0);
                    points = reader.GetInt64(1);
                }
                await tx.CommitAsync(ct);
            }

            if (runs == -1)
            {
                if (points > 0) return true;
                await ExecuteAsync("DROP TABLE Samples_v1; DROP TABLE Runs_v1;", ct);
                LegacyRunsLeft = 0;
                return false;
            }

            LegacyPointsMoved += points;
            var elapsed = watch.Elapsed;
            if (MigrationBatchRuns == 0 && elapsed < TimeSpan.FromSeconds(1)) _migrationRuns = Math.Min(_migrationRuns * 2, 5000);
            else if (MigrationBatchRuns == 0 && elapsed > TimeSpan.FromSeconds(3)) _migrationRuns = Math.Max(_migrationRuns / 2, 20);
            LegacyRunsLeft = Convert.ToInt64(await ScalarAsync(
                "SELECT COALESCE(SUM(rows), 0) FROM sys.partitions WHERE object_id = OBJECT_ID(N'Runs_v1') AND index_id IN (0, 1);", ct));
            _knownKeys.Clear();
            return true;
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task AppendAsync(string instance, string collector, DateTime collectedUtc, TimeSpan duration,
        CollectionResult result, CancellationToken ct = default)
    {
        RequireWritable();
        var when = ToDb(collectedUtc);
        var slot = await EnterAsync(ct);
        try
        {
            await using var tx = (SqlTransaction)await _connection.BeginTransactionAsync(ct);

            await using var runCmd = _connection.CreateCommand();
            runCmd.Transaction = tx;
            runCmd.CommandText = """
                INSERT INTO Runs (Instance, Collector, StartedUtc, DurationMs, Status, Message)
                OUTPUT INSERTED.Id
                VALUES (@i, @c, @t, @d, @s, @m);
                """;
            runCmd.Parameters.AddWithValue("@i", instance);
            runCmd.Parameters.AddWithValue("@c", collector);
            runCmd.Parameters.Add(TimeParameter("@t", when));
            runCmd.Parameters.AddWithValue("@d", (long)duration.TotalMilliseconds);
            runCmd.Parameters.AddWithValue("@s", result.Status.ToString());
            runCmd.Parameters.AddWithValue("@m", (object?)result.Message ?? DBNull.Value);
            var runId = Convert.ToInt64(await runCmd.ExecuteScalarAsync(ct));

            await using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO Points (SeriesId, CollectedUtc, RunId, Value, [Text]) VALUES (@k, @t, @r, @v, @x);";
            var pSeries = cmd.Parameters.Add("@k", SqlDbType.Int);
            cmd.Parameters.Add(TimeParameter("@t", when));
            cmd.Parameters.AddWithValue("@r", runId);
            var pValue = cmd.Parameters.Add("@v", SqlDbType.Float);
            var pText = cmd.Parameters.Add("@x", SqlDbType.NVarChar, -1);
            foreach (var s in result.Samples)
            {
                pSeries.Value = await SeriesIdAsync(tx, instance, collector, s.Metric, Cap(s.Subject, MaxSubject), ct);
                pValue.Value = (object?)s.Value ?? DBNull.Value;
                pText.Value = (object?)s.Text ?? DBNull.Value;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            // A failed batch may have registered series that were rolled back; forget them so the next run writes them again.
            _knownKeys.Clear();
            throw;
        }
        finally
        {
            Leave(slot);
        }
    }

    /// <summary>The id of a series, created when it is new. Known ones come from memory.</summary>
    private async Task<int> SeriesIdAsync(SqlTransaction tx, string instance, string collector, string metric, string? subject, CancellationToken ct)
    {
        var key = (instance, collector, metric, subject);
        if (_knownKeys.TryGetValue(key, out var known)) return known;

        await using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DECLARE @id INT = (SELECT Id FROM Series WITH (UPDLOCK, HOLDLOCK)
                               WHERE Instance = @i AND Collector = @c AND Metric = @m AND Subject = @s AND HasSubject = @h);
            IF @id IS NULL
            BEGIN
                INSERT INTO Series (Instance, Collector, Metric, Subject, HasSubject) VALUES (@i, @c, @m, @s, @h);
                SET @id = CONVERT(INT, SCOPE_IDENTITY());
            END
            SELECT @id;
            """;
        cmd.Parameters.Add("@i", SqlDbType.NVarChar, 64).Value = instance;
        cmd.Parameters.Add("@c", SqlDbType.NVarChar, 64).Value = collector;
        cmd.Parameters.Add("@m", SqlDbType.NVarChar, 128).Value = metric;
        cmd.Parameters.Add("@s", SqlDbType.NVarChar, MaxSubject).Value = subject ?? "";
        cmd.Parameters.Add("@h", SqlDbType.Bit).Value = subject is not null;
        var id = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        _knownKeys[key] = id;
        return id;
    }

    public async Task<IReadOnlyList<string>> ListInstancesAsync(CancellationToken ct = default)
    {
        var slot = await EnterAsync(ct);
        try
        {
            await using var cmd = _connection.CreateCommand();
            // One index seek per instance instead of reading every run: each step finds the next larger instance name.
            cmd.CommandText = """
                DECLARE @found TABLE (Instance NVARCHAR(64) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL);
                DECLARE @next NVARCHAR(64) = (SELECT MIN(Instance) FROM Runs);
                WHILE @next IS NOT NULL
                BEGIN
                    INSERT INTO @found VALUES (@next);
                    SET @next = (SELECT MIN(Instance) FROM Runs WHERE Instance > @next);
                END
                SELECT Instance FROM @found ORDER BY Instance;
                """;
            var list = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) list.Add(reader.GetString(0));
            return list;
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task<IReadOnlyList<StoredSample>> GetLatestAsync(string instance, CancellationToken ct = default)
    {
        var slot = await EnterAsync(ct);
        try
        {
            await using var cmd = _connection.CreateCommand();
            // One backward seek on the clustered key (SeriesId, time) per series. A series without readings (purged) gives no row.
            cmd.CommandText = """
                SELECT s.Collector, s.Metric, CASE WHEN s.HasSubject = 1 THEN s.Subject END, p.CollectedUtc, p.Value, p.[Text]
                FROM Series s
                CROSS APPLY (SELECT TOP 1 CollectedUtc, Value, [Text] FROM Points WHERE SeriesId = s.Id ORDER BY CollectedUtc DESC, RunId DESC) p
                WHERE s.Instance = @i
                ORDER BY s.Collector, s.Metric, s.HasSubject, s.Subject;
                """;
            cmd.Parameters.Add("@i", SqlDbType.NVarChar, 64).Value = instance;
            var list = new List<StoredSample>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(new StoredSample(
                    instance,
                    reader.GetString(0),
                    FromDb(reader.GetDateTime(3)),
                    new Sample(
                        reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(4) ? null : reader.GetDouble(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5))));
            }
            return list;
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task<IReadOnlyList<(DateTime Utc, double Value)>> GetSeriesAsync(
        string instance, string metric, string? subject, DateTime sinceUtc, CancellationToken ct = default)
    {
        var slot = await EnterAsync(ct);
        try
        {
            subject = Cap(subject, MaxSubject);
            await using var cmd = _connection.CreateCommand();
            // The series (one per collector that reports this metric) are found first, then each is read as one range of the clustered key.
            cmd.CommandText = $"""
                SELECT p.CollectedUtc, p.Value FROM Series s
                JOIN Points p ON p.SeriesId = s.Id
                WHERE s.Instance = @i AND s.Metric = @m AND {(subject is null ? "s.HasSubject = 0" : "s.HasSubject = 1 AND s.Subject = @s")}
                  AND p.CollectedUtc >= @t AND p.Value IS NOT NULL
                ORDER BY p.CollectedUtc, p.RunId;
                """;
            cmd.Parameters.Add("@i", SqlDbType.NVarChar, 64).Value = instance;
            cmd.Parameters.Add("@m", SqlDbType.NVarChar, 128).Value = metric;
            if (subject is not null) cmd.Parameters.Add("@s", SqlDbType.NVarChar, MaxSubject).Value = subject;
            cmd.Parameters.Add(TimeParameter("@t", ToDb(sinceUtc)));
            var list = new List<(DateTime, double)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) list.Add((FromDb(reader.GetDateTime(0)), reader.GetDouble(1)));
            return list;
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task<IReadOnlyList<StoredRun>> GetRecentRunsAsync(
        string instance, string collector, int count, CancellationToken ct = default)
    {
        var slot = await EnterAsync(ct);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT TOP (@n) StartedUtc, Status, Message FROM Runs
                WHERE Instance = @i AND Collector = @c ORDER BY Id DESC;
                """;
            cmd.Parameters.AddWithValue("@i", instance);
            cmd.Parameters.AddWithValue("@c", collector);
            cmd.Parameters.AddWithValue("@n", count);
            var list = new List<StoredRun>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(new StoredRun(collector, FromDb(reader.GetDateTime(0)),
                    Enum.Parse<CollectionStatus>(reader.GetString(1)),
                    reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
            return list;
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task<IReadOnlyList<AlertRecord>> GetActiveAlertsAsync(CancellationToken ct = default)
    {
        var slot = await EnterAsync(ct);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT [Key], Instance, Severity, Title, Detail, FirstUtc, LastNotifiedUtc
                FROM Alerts WHERE ResolvedUtc IS NULL ORDER BY Instance, [Key];
                """;
            var list = new List<AlertRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(new AlertRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), ParseTime(reader.GetString(5)),
                    ParseTime(reader.GetString(6)), null));
            }
            return list;
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task UpsertAlertAsync(AlertRecord alert, CancellationToken ct = default)
    {
        RequireWritable();
        var key = Cap(alert.Key, MaxKey)!;
        var slot = await EnterAsync(ct);
        try
        {
            await using var cmd = _connection.CreateCommand();
            // In an UPDATE every right-hand side sees the old row, so FirstUtc keeps its value while the problem stayed open.
            cmd.CommandText = """
                UPDATE Alerts SET
                    Severity = @s, Title = @t, Detail = @d, LastNotifiedUtc = @n, ResolvedUtc = NULL,
                    FirstUtc = CASE WHEN ResolvedUtc IS NULL THEN FirstUtc ELSE @f END
                WHERE [Key] = @k;
                IF @@ROWCOUNT = 0
                    INSERT INTO Alerts ([Key], Instance, Severity, Title, Detail, FirstUtc, LastNotifiedUtc, ResolvedUtc)
                    VALUES (@k, @i, @s, @t, @d, @f, @n, NULL);
                """;
            cmd.Parameters.AddWithValue("@k", key);
            cmd.Parameters.AddWithValue("@i", alert.Instance);
            cmd.Parameters.AddWithValue("@s", alert.Severity);
            cmd.Parameters.AddWithValue("@t", alert.Title);
            cmd.Parameters.AddWithValue("@d", alert.Detail);
            cmd.Parameters.AddWithValue("@f", FormatTime(alert.FirstUtc));
            cmd.Parameters.AddWithValue("@n", FormatTime(alert.LastNotifiedUtc));
            await cmd.ExecuteNonQueryAsync(ct);

            // The log: refresh the open row, or start one (a new problem, one that came back, or one open before the log existed).
            await using var log = _connection.CreateCommand();
            log.CommandText = """
                UPDATE AlertLog SET Severity = @s, Title = @t, Detail = @d WHERE [Key] = @k AND ResolvedUtc IS NULL;
                IF @@ROWCOUNT = 0
                    INSERT INTO AlertLog ([Key], Instance, Severity, Title, Detail, FirstUtc, ResolvedUtc)
                    SELECT @k, @i, @s, @t, @d, FirstUtc, NULL FROM Alerts WHERE [Key] = @k;
                """;
            log.Parameters.AddWithValue("@k", key);
            log.Parameters.AddWithValue("@i", alert.Instance);
            log.Parameters.AddWithValue("@s", alert.Severity);
            log.Parameters.AddWithValue("@t", alert.Title);
            log.Parameters.AddWithValue("@d", alert.Detail);
            await log.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task ResolveAlertAsync(string key, DateTime resolvedUtc, CancellationToken ct = default)
    {
        RequireWritable();
        var slot = await EnterAsync(ct);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                UPDATE Alerts SET ResolvedUtc = @t WHERE [Key] = @k AND ResolvedUtc IS NULL;
                UPDATE AlertLog SET ResolvedUtc = @t WHERE [Key] = @k AND ResolvedUtc IS NULL;
                """;
            cmd.Parameters.AddWithValue("@k", Cap(key, MaxKey)!);
            cmd.Parameters.AddWithValue("@t", FormatTime(resolvedUtc));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task<IReadOnlyList<AlertRecord>> GetAlertLogAsync(DateTime sinceUtc, string? instance, CancellationToken ct = default)
    {
        var slot = await EnterAsync(ct);
        try
        {
            await using var cmd = _connection.CreateCommand();
            // Still open, or ended after the cutoff. Times are fixed-width text, so string comparison orders them.
            cmd.CommandText = $"""
                SELECT [Key], Instance, Severity, Title, Detail, FirstUtc, ResolvedUtc
                FROM AlertLog
                WHERE (ResolvedUtc IS NULL OR ResolvedUtc >= @since) AND (@i IS NULL OR Instance = @i COLLATE {CaseInsensitive})
                ORDER BY FirstUtc DESC, Id DESC;
                """;
            cmd.Parameters.AddWithValue("@since", FormatTime(sinceUtc));
            cmd.Parameters.Add(new SqlParameter("@i", SqlDbType.NVarChar, 64) { Value = (object?)instance ?? DBNull.Value });
            var list = new List<AlertRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var first = ParseTime(reader.GetString(5));
                list.Add(new AlertRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), first, first, reader.IsDBNull(6) ? null : ParseTime(reader.GetString(6))));
            }
            return list;
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task<string?> GetStateAsync(string key, CancellationToken ct = default)
    {
        var slot = await EnterAsync(ct);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT [Value] FROM State WHERE [Key] = @k;";
            cmd.Parameters.AddWithValue("@k", key);
            return (string?)await cmd.ExecuteScalarAsync(ct);
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task SetStateAsync(string key, string value, CancellationToken ct = default)
    {
        RequireWritable();
        var slot = await EnterAsync(ct);
        try
        {
            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                UPDATE State SET [Value] = @v WHERE [Key] = @k;
                IF @@ROWCOUNT = 0 INSERT INTO State ([Key], [Value]) VALUES (@k, @v);
                """;
            cmd.Parameters.AddWithValue("@k", key);
            cmd.Parameters.AddWithValue("@v", value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            Leave(slot);
        }
    }

    public async Task<int> PurgeOlderThanAsync(DateTime cutoffUtc, CancellationToken ct = default)
    {
        RequireWritable();
        var cutoff = ToDb(cutoffUtc);
        var removed = 0;

        // Readings go by time straight from the clustered/time index, in statements small enough (under the 5000-lock
        // escalation limit) that they never lock the table. The gate is released between statements so collection goes on.
        while (true)
        {
            var slot = await EnterAsync(ct);
            int n;
            try
            {
                await using var batch = _connection.CreateCommand();
                batch.CommandTimeout = 300;
                batch.CommandText = "DELETE TOP (@n) FROM Points WHERE CollectedUtc < @t;";
                batch.Parameters.AddWithValue("@n", PointPurgeBatchSize);
                batch.Parameters.Add(TimeParameter("@t", cutoff));
                n = await batch.ExecuteNonQueryAsync(ct);
            }
            finally
            {
                Leave(slot);
            }
            if (n < PointPurgeBatchSize) break;
        }

        while (true)
        {
            var slot = await EnterAsync(ct);
            int n;
            try
            {
                await using var batch = _connection.CreateCommand();
                batch.CommandTimeout = 300;
                batch.CommandText = "DELETE TOP (@n) FROM Runs WHERE StartedUtc < @t;";
                batch.Parameters.AddWithValue("@n", PurgeBatchSize);
                batch.Parameters.Add(TimeParameter("@t", cutoff));
                n = await batch.ExecuteNonQueryAsync(ct);
                removed += n;
            }
            finally
            {
                Leave(slot);
            }
            if (n < PurgeBatchSize) break;
        }

        var last = await EnterAsync(ct);
        try
        {
            // Forget series that no longer have any reading (a dropped database, say); each check is one seek on the clustered key.
            await using var cmd = _connection.CreateCommand();
            cmd.CommandTimeout = 300;
            cmd.CommandText = """
                DELETE FROM Series WHERE NOT EXISTS (SELECT 1 FROM Points p WHERE p.SeriesId = Series.Id);
                DELETE FROM AlertLog WHERE ResolvedUtc IS NOT NULL AND ResolvedUtc < @t;
                """;
            cmd.Parameters.AddWithValue("@t", FormatTime(cutoffUtc));
            await cmd.ExecuteNonQueryAsync(ct);
            _knownKeys.Clear();
            return removed;
        }
        finally
        {
            Leave(last);
        }
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, SqlTransaction? tx = null)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<object?> ScalarAsync(string sql, CancellationToken ct)
    {
        await using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(ct);
    }

    private static string? Cap(string? text, int max) => text is null || text.Length <= max ? text : text[..max];

    // Alert times stay fixed-width UTC text (the tables are tiny); refusing non-UTC input stops silent time-zone bugs.
    private static string FormatTime(DateTime utc) =>
        utc.Kind == DateTimeKind.Utc
            ? utc.ToString(TimeFormat, CultureInfo.InvariantCulture)
            : throw new ArgumentException("History times must be UTC.", nameof(utc));

    private static DateTime ParseTime(string text) =>
        DateTime.ParseExact(text, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    /// <summary>A UTC time cut to whole milliseconds (what version 1's text format kept) for DATETIME2(3).</summary>
    private static DateTime ToDb(DateTime utc) =>
        utc.Kind == DateTimeKind.Utc
            ? utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMillisecond))
            : throw new ArgumentException("History times must be UTC.", nameof(utc));

    private static DateTime FromDb(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static SqlParameter TimeParameter(string name, DateTime utc) =>
        new(name, SqlDbType.DateTime2) { Scale = 3, Value = utc };

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
        _gate.Dispose();
    }
}
