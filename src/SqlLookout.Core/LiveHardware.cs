using Microsoft.Data.SqlClient;

namespace SqlLookout.Core;

/// <summary>
/// The machine under a monitored instance and the settings that size SQL Server on it. Memory is in MB.
/// Sockets, cores per socket and NUMA nodes are null before SQL Server 2016 SP2, which does not report them.
/// </summary>
public sealed record HardwareInfo(
    string MachineName, string Edition, string Version, string Level,
    int LogicalCpus, int? Sockets, int? CoresPerSocket, int? NumaNodes, int SchedulersOnline,
    double TotalMemoryMb, double AvailableMemoryMb, string MemoryState, double SqlMemoryUsedMb,
    long MaxServerMemoryMb, long MinServerMemoryMb, int MaxDop, DateTime StartedServerTime, DateTime ServerNow)
{
    /// <summary>The value SQL Server ships with for "max server memory": no limit.</summary>
    public const long UnlimitedMaxMemoryMb = 2147483647;
    public bool MaxMemoryUnlimited => MaxServerMemoryMb >= UnlimitedMaxMemoryMb;
}

/// <summary>Read on demand when someone opens the Hardware tab, never stored. Needs VIEW SERVER STATE; works from SQL Server 2008.</summary>
public static class LiveHardware
{
    /// <summary>socket_count, cores_per_socket and numa_node_count were added to sys.dm_os_sys_info in 2016 SP2 (13.0.5026).</summary>
    public static bool HasSocketColumns(ServerInfo server) => server.IsAtLeast(13, 0, 5026);

    public static string Sql(ServerInfo server)
    {
        var sockets = HasSocketColumns(server) ? "i.socket_count, i.cores_per_socket, i.numa_node_count" : "NULL, NULL, NULL";
        return $"""
            SELECT CAST(SERVERPROPERTY('MachineName') AS nvarchar(128)), CAST(SERVERPROPERTY('Edition') AS nvarchar(128)),
                   CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)), CAST(SERVERPROPERTY('ProductLevel') AS nvarchar(128)),
                   i.cpu_count, {sockets},
                   (SELECT COUNT(*) FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE'),
                   m.total_physical_memory_kb, m.available_physical_memory_kb, m.system_memory_state_desc,
                   (SELECT physical_memory_in_use_kb FROM sys.dm_os_process_memory),
                   (SELECT CONVERT(bigint, value_in_use) FROM sys.configurations WHERE name = N'max server memory (MB)'),
                   (SELECT CONVERT(bigint, value_in_use) FROM sys.configurations WHERE name = N'min server memory (MB)'),
                   (SELECT CONVERT(int, value_in_use) FROM sys.configurations WHERE name = N'max degree of parallelism'),
                   i.sqlserver_start_time, GETDATE()
            FROM sys.dm_os_sys_info AS i CROSS JOIN sys.dm_os_sys_memory AS m;
            """;
    }

    public static async Task<HardwareInfo> ReadAsync(SqlConnection connection, CancellationToken ct)
    {
        var server = await ServerInfo.ReadAsync(connection, ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = Sql(server);
        cmd.CommandTimeout = 20;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        string S(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
        int? N(int i) => r.IsDBNull(i) ? null : Convert.ToInt32(r.GetValue(i));
        double Mb(int i) => r.IsDBNull(i) ? 0 : Math.Round(Convert.ToDouble(r.GetValue(i)) / 1024, 1);
        long L(int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i));
        return new HardwareInfo(
            S(0), S(1), S(2), S(3),
            N(4) ?? 0, N(5), N(6), N(7), N(8) ?? 0,
            Mb(9), Mb(10), S(11), Mb(12),
            L(13), L(14), N(15) ?? 0, r.GetDateTime(16), r.GetDateTime(17));
    }
}
