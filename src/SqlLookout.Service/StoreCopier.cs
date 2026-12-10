using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using SqlLookout.Storage;

namespace SqlLookout.Service;

/// <summary>
/// Copies the settings and the history from a SQLite data file into an empty SQL Server store, so an install that
/// started on SQLite can move to SQL Server without setting everything up again. The data file is only read. The copy
/// is one transaction: it lands whole or not at all.
/// </summary>
public static class StoreCopier
{
    /// <summary>
    /// The tables in copy order and, for tables with a unique key, the key columns. The small and keyed tables go first
    /// and the history last (Samples refer to Runs), so a problem shows within minutes, not after hours of history.
    /// </summary>
    private static readonly (string Table, string[] Key)[] Tables =
    [
        ("Users", ["UserName"]),
        ("Instances", ["Name"]),
        ("Settings", ["Key"]),
        ("ApiKeys", []),
        ("SampleKeys", ["Instance", "Collector", "Metric", "Subject", "HasSubject"]),
        ("Alerts", ["Key"]),
        ("State", ["Key"]),
        ("AlertLog", []),
        ("Runs", []),
        ("Samples", []),
    ];

    private const long ProgressEvery = 1_000_000;

    private const int BatchRows = 10_000;

    public sealed record TableCount(string Table, long Rows);

    public static async Task<IReadOnlyList<TableCount>> CopyAsync(string sqliteFile, string sqlServerConnection,
        ISecretProtector protector, Action<string>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(sqliteFile)) throw new InvalidOperationException($"No data file at {sqliteFile}.");

        // The stores create their own tables, so the target gets exactly the schema the program expects.
        await using (var settings = SettingsStore.ForSqlServer(sqlServerConnection, protector))
            await settings.InitializeAsync(ct);
        await using (var history = new SqlServerHistoryStore(sqlServerConnection))
            await history.InitializeAsync(ct);

        var sourceText = new SqliteConnectionStringBuilder { DataSource = sqliteFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        await using var source = new SqliteConnection(sourceText);
        await source.OpenAsync(ct);
        await using var target = new SqlConnection(sqlServerConnection);
        await target.OpenAsync(ct);

        foreach (var (table, _) in Tables)
        {
            await using var check = target.CreateCommand();
            check.CommandText = $"SELECT CASE WHEN EXISTS (SELECT 1 FROM [{table}]) THEN 1 ELSE 0 END;";
            if ((int)(await check.ExecuteScalarAsync(ct))! == 1)
                throw new InvalidOperationException(
                    $"The SQL Server database '{target.Database}' already holds SqlLookout data (table {table}). Copy only into a new, empty database, so nothing there is overwritten or mixed.");
        }

        var counts = new List<TableCount>();
        await using var transaction = (SqlTransaction)await target.BeginTransactionAsync(ct);
        foreach (var (table, key) in Tables)
        {
            var rows = await CopyTableAsync(source, target, transaction, table, key, progress, ct);
            counts.Add(new TableCount(table, rows));
            progress?.Invoke($"{table}: {rows:N0} rows");
        }
        await transaction.CommitAsync(ct);
        return counts;
    }

    private sealed record TargetColumn(string Name, string Type, int MaxLength);

    private static async Task<long> CopyTableAsync(SqliteConnection source, SqlConnection target, SqlTransaction transaction,
        string table, string[] key, Action<string>? progress, CancellationToken ct)
    {
        var sourceColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var info = source.CreateCommand())
        {
            info.CommandText = "SELECT name FROM pragma_table_info(@t);";
            info.Parameters.AddWithValue("@t", table);
            await using var reader = await info.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) sourceColumns.Add(reader.GetString(0));
        }
        // A data file from an older build may lack a table (the free edition has no schedules) or a column; what is
        // missing keeps the SQL Server default.
        if (sourceColumns.Count == 0) return 0;

        var columns = new List<TargetColumn>();
        bool hasIdentity;
        await using (var info = target.CreateCommand())
        {
            info.Transaction = transaction;
            info.CommandText = """
                SELECT COLUMN_NAME, DATA_TYPE, COALESCE(CHARACTER_MAXIMUM_LENGTH, 0) FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_NAME = @t AND TABLE_SCHEMA = SCHEMA_NAME() ORDER BY ORDINAL_POSITION;
                """;
            info.Parameters.AddWithValue("@t", table);
            await using (var reader = await info.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    if (sourceColumns.Contains(reader.GetString(0)))
                        columns.Add(new TargetColumn(reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
            info.CommandText = "SELECT OBJECTPROPERTY(OBJECT_ID(@t), 'TableHasIdentity');";
            hasIdentity = System.Convert.ToInt32(await info.ExecuteScalarAsync(ct)) == 1;
        }

        var batch = new DataTable();
        foreach (var column in columns) batch.Columns.Add(column.Name, ClrType(column.Type));
        var columnList = string.Join(", ", columns.Select(c => $"[{c.Name}]"));
        // SQLite keys are exact, while SQL Server ignores case, trailing spaces and (in the Chinese collations) full or
        // half width, and a text longer than its column is cut; any of these can make two SQLite rows one key. Keyed
        // rows therefore go to a staging table with the target's own column types and collations first, and SQL Server
        // itself keeps the first row of each key. (The UNION ALL leaves out an identity, so the order column can be one.)
        var keyed = key.Length > 0 && key.All(k => columns.Any(c => c.Name.Equals(k, StringComparison.OrdinalIgnoreCase)));
        if (keyed)
        {
            await using var stage = target.CreateCommand();
            stage.Transaction = transaction;
            stage.CommandText = $"""
                IF OBJECT_ID('tempdb..#stage') IS NOT NULL DROP TABLE #stage;
                SELECT TOP 0 {columnList} INTO #stage FROM [{table}] UNION ALL SELECT TOP 0 {columnList} FROM [{table}];
                ALTER TABLE #stage ADD [__Order] BIGINT IDENTITY(1, 1) NOT NULL;
                """;
            await stage.ExecuteNonQueryAsync(ct);
        }

        using var bulk = new SqlBulkCopy(target,
            (hasIdentity && !keyed ? SqlBulkCopyOptions.KeepIdentity : 0) | SqlBulkCopyOptions.CheckConstraints, transaction)
        {
            DestinationTableName = keyed ? "#stage" : $"[{table}]",
            BulkCopyTimeout = 0,
        };
        foreach (var column in columns) bulk.ColumnMappings.Add(column.Name, column.Name);

        await using var select = source.CreateCommand();
        select.CommandText = $"SELECT {columnList} FROM [{table}]"
            // A sample whose run was deleted has nothing to point to on SQL Server, where the reference is enforced.
            + (table == "Samples" ? " WHERE RunId IN (SELECT Id FROM Runs)" : "") + ";";
        long copied = 0;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            var values = new object[columns.Count];
            while (await reader.ReadAsync(ct))
            {
                for (var i = 0; i < columns.Count; i++) values[i] = Convert(reader.GetValue(i), columns[i]);
                batch.Rows.Add(values);
                copied++;
                if (copied % ProgressEvery == 0) progress?.Invoke($"  {table}: {copied:N0} rows so far ...");
                if (batch.Rows.Count >= BatchRows)
                {
                    await bulk.WriteToServerAsync(batch, ct);
                    batch.Clear();
                }
            }
        }
        if (batch.Rows.Count > 0) await bulk.WriteToServerAsync(batch, ct);
        if (!keyed) return copied;

        var keyList = string.Join(", ", key.Select(k => $"[{k}]"));
        await using var move = target.CreateCommand();
        move.Transaction = transaction;
        move.CommandTimeout = 0;
        move.CommandText = $"""
            {(hasIdentity ? $"SET IDENTITY_INSERT [{table}] ON;" : "")}
            INSERT INTO [{table}] ({columnList})
            SELECT {columnList} FROM (
                SELECT {columnList}, ROW_NUMBER() OVER (PARTITION BY {keyList} ORDER BY [__Order]) AS [__Rank] FROM #stage
            ) AS s WHERE [__Rank] = 1;
            {(hasIdentity ? $"SET IDENTITY_INSERT [{table}] OFF;" : "")}
            DROP TABLE #stage;
            """;
        var kept = await move.ExecuteNonQueryAsync(ct);
        if (kept < copied)
            progress?.Invoke($"  {table}: {copied - kept:N0} rows have the same key on SQL Server as an earlier row and were left out.");
        return kept;
    }

    private static Type ClrType(string sqlType) => sqlType switch
    {
        "int" => typeof(int),
        "bigint" => typeof(long),
        "float" => typeof(double),
        _ => typeof(string),
    };

    private static object Convert(object value, TargetColumn column)
    {
        if (value is DBNull) return DBNull.Value;
        switch (column.Type)
        {
            case "int": return System.Convert.ToInt32(value, CultureInfo.InvariantCulture);
            case "bigint": return System.Convert.ToInt64(value, CultureInfo.InvariantCulture);
            case "float": return System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }
        var text = System.Convert.ToString(value, CultureInfo.InvariantCulture)!;
        return column.MaxLength > 0 && text.Length > column.MaxLength ? text[..column.MaxLength] : text;
    }
}
