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
    /// <summary>The tables in copy order (Samples refer to Runs) and, for tables keyed by text, the key columns.</summary>
    private static readonly (string Table, string[] Key)[] Tables =
    [
        ("Users", ["UserName"]),
        ("Instances", ["Name"]),
        ("Settings", ["Key"]),
        ("ApiKeys", []),
        ("Runs", []),
        ("Samples", []),
        ("SampleKeys", ["Instance", "Collector", "Metric", "Subject", "HasSubject"]),
        ("Alerts", ["Key"]),
        ("AlertLog", []),
        ("State", ["Key"]),
    ];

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
            var rows = await CopyTableAsync(source, target, transaction, table, key, ct);
            counts.Add(new TableCount(table, rows));
            progress?.Invoke($"{table}: {rows:N0} rows");
        }
        await transaction.CommitAsync(ct);
        return counts;
    }

    private sealed record TargetColumn(string Name, string Type, int MaxLength);

    private static async Task<long> CopyTableAsync(SqliteConnection source, SqlConnection target, SqlTransaction transaction,
        string table, string[] key, CancellationToken ct)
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
        var keyIndexes = key.Select(k => columns.FindIndex(c => c.Name.Equals(k, StringComparison.OrdinalIgnoreCase))).ToArray();
        // SQL Server compares these keys without regard to case, and a text longer than its column is cut the same way
        // the SQL Server store cuts it; either can make two SQLite rows one. The first one is kept.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var bulk = new SqlBulkCopy(target, (hasIdentity ? SqlBulkCopyOptions.KeepIdentity : 0) | SqlBulkCopyOptions.CheckConstraints, transaction)
        {
            DestinationTableName = $"[{table}]",
            BulkCopyTimeout = 0,
        };
        foreach (var column in columns) bulk.ColumnMappings.Add(column.Name, column.Name);

        await using var select = source.CreateCommand();
        select.CommandText = $"SELECT {string.Join(", ", columns.Select(c => $"[{c.Name}]"))} FROM [{table}]"
            // A sample whose run was deleted has nothing to point to on SQL Server, where the reference is enforced.
            + (table == "Samples" ? " WHERE RunId IN (SELECT Id FROM Runs)" : "") + ";";
        long copied = 0;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            var values = new object[columns.Count];
            while (await reader.ReadAsync(ct))
            {
                for (var i = 0; i < columns.Count; i++) values[i] = Convert(reader.GetValue(i), columns[i]);
                if (keyIndexes.Length > 0 && !seen.Add(string.Join('\u0001', keyIndexes.Select(i => values[i] as string ?? values[i]?.ToString()))))
                    continue;
                batch.Rows.Add(values);
                copied++;
                if (batch.Rows.Count >= BatchRows)
                {
                    await bulk.WriteToServerAsync(batch, ct);
                    batch.Clear();
                }
            }
        }
        if (batch.Rows.Count > 0) await bulk.WriteToServerAsync(batch, ct);
        return copied;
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
