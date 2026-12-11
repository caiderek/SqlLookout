using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace SqlLookout.Core;

/// <summary>One line of an error log. The SQL Server log has a ProcessInfo column, the Agent log an ErrorLevel (1 error, 2 warning, 3 information).</summary>
public sealed record ErrorLogLine(DateTime Time, string? Process, int? Level, string Text);

/// <summary>The lines newest first, or the plain sentence that says why they could not be read.</summary>
public sealed record ErrorLogResult(string? Error, IReadOnlyList<ErrorLogLine> Lines, bool Cut = false);

/// <summary>
/// The SQL Server or SQL Server Agent error log, read on demand with xp_readerrorlog and never stored. Text comes from the
/// server and can contain data. Needs sysadmin, or EXECUTE on master.dbo.xp_readerrorlog (optional block in sql/create-readonly-login.sql).
/// </summary>
public static partial class LiveErrorLog
{
    public const int DefaultHours = 24;
    public const int MaxHours = 720;
    public const int DefaultRows = 200;
    public const int MaxRows = 1000;
    public const int TextLength = 1000;
    public const int MaxSearchLength = 200;
    /// <summary>Lines read from the server before filtering; a busy log can hold far more than anyone should send to an AI.</summary>
    public const int ReadLimit = 20000;

    public const string ExpressAgentMessage = "SQL Server Express has no SQL Server Agent, so there is no Agent error log.";
    public const string NoRightMessage =
        "The login cannot read the error log. It needs sysadmin or EXECUTE on master.dbo.xp_readerrorlog (with a user in master); see the optional block in sql/create-readonly-login.sql.";
    public const string NoSuchFileMessage = "That log file number does not exist on this server.";

    // Arguments: file number, log type (1 SQL Server, 2 Agent), search text, second search text, from, to (NULL = now), order.
    private const string Sql = """
        -- The hour window only makes sense for the current file; an older file is read whole (it ended before the window anyway).
        DECLARE @from datetime = CASE WHEN @file = 0 THEN DATEADD(HOUR, -@hours, GETDATE()) END;
        EXEC master.dbo.xp_readerrorlog @file, @type, @search, NULL, @from, NULL, N'desc';
        """;

    // "Error: 50000, Severity: 16, State: 1." in any language: three "label: number" pairs. The labels are translated, the shape is not.
    [GeneratedRegex(@"^\S+\s*[:：]\s*\d+\s*[,，]\s*\S+\s*[:：]\s*\d+\s*[,，]\s*\S+\s*[:：]\s*\d+")]
    private static partial Regex ErrorHeader();

    public static int ClampHours(int? hours) => Math.Clamp(hours ?? DefaultHours, 1, MaxHours);
    public static int ClampRows(int? rows) => Math.Clamp(rows ?? DefaultRows, 1, MaxRows);
    public static int ClampFile(int? file) => Math.Clamp(file ?? 0, 0, 9);

    /// <summary>1 for the SQL Server log, 2 for the Agent log; null for anything else.</summary>
    public static int? TypeOf(string? log) => (log ?? "sql").Trim().ToLowerInvariant() switch { "sql" => 1, "agent" => 2, _ => null };

    public static bool LooksLikeErrorHeader(string text) =>
        text.Contains("Error:", StringComparison.OrdinalIgnoreCase) || text.Contains("Severity:", StringComparison.OrdinalIgnoreCase) || ErrorHeader().IsMatch(text.Trim());

    /// <summary>
    /// Keeps only the lines that report an error, newest first as given. Agent log: ErrorLevel 1. SQL Server log: the header line
    /// ("Error: n, Severity: n, State: n.") and the line written right after it with the same time, which carries the message.
    /// </summary>
    public static List<ErrorLogLine> OnlyErrors(IReadOnlyList<ErrorLogLine> newestFirst, bool agentLog)
    {
        if (agentLog) return newestFirst.Where(l => l.Level == 1).ToList();
        var keep = new bool[newestFirst.Count];
        for (var i = 0; i < newestFirst.Count; i++)
        {
            if (!LooksLikeErrorHeader(newestFirst[i].Text)) continue;
            keep[i] = true;
            // Newest first: the line written after the header is the one before it in the list.
            if (i > 0 && newestFirst[i - 1].Time == newestFirst[i].Time && !LooksLikeErrorHeader(newestFirst[i - 1].Text)) keep[i - 1] = true;
        }
        return newestFirst.Where((_, i) => keep[i]).ToList();
    }

    public static async Task<ErrorLogResult> ReadAsync(
        SqlConnection connection, string? log, int? fileNumber, string? search, int? hours, bool errorsOnly, int? maxRows, CancellationToken ct)
    {
        var type = TypeOf(log) ?? throw new ArgumentException("log must be \"sql\" or \"agent\".", nameof(log));
        var info = await ServerInfo.ReadAsync(connection, ct);
        if (type == 2 && info.IsExpress) return new ErrorLogResult(ExpressAgentMessage, []);

        var text = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        if (text is { Length: > MaxSearchLength }) text = text[..MaxSearchLength];
        var lines = new List<ErrorLogLine>();
        var cut = false;
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = Sql;
            cmd.CommandTimeout = 25;
            cmd.Parameters.AddWithValue("@hours", ClampHours(hours));
            cmd.Parameters.AddWithValue("@file", ClampFile(fileNumber));
            cmd.Parameters.AddWithValue("@type", type);
            cmd.Parameters.AddWithValue("@search", (object?)text ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            // A search that matches nothing in the Agent log returns no result set at all, not an empty one.
            if (r.FieldCount == 0) return new ErrorLogResult(null, []);
            var textColumn = r.GetOrdinal("Text");
            var timeColumn = r.GetOrdinal("LogDate");
            var levelColumn = Find(r, "ErrorLevel");
            var processColumn = Find(r, "ProcessInfo");
            while (await r.ReadAsync(ct))
            {
                if (lines.Count >= ReadLimit) { cut = true; break; }
                lines.Add(new ErrorLogLine(
                    r.IsDBNull(timeColumn) ? DateTime.MinValue : r.GetDateTime(timeColumn),
                    processColumn >= 0 && !r.IsDBNull(processColumn) ? r.GetString(processColumn) : null,
                    levelColumn >= 0 && !r.IsDBNull(levelColumn) ? Convert.ToInt32(r.GetValue(levelColumn)) : null,
                    r.IsDBNull(textColumn) ? "" : r.GetString(textColumn)));
            }
        }
        catch (SqlException ex) when (ex.Number is 229 or 262 or 297 or 300 or 15003 || ex.Message.Contains("permission", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorLogResult(NoRightMessage, []);
        }
        catch (SqlException ex) when (ex.Number is 22004 or 22003)
        {
            return new ErrorLogResult(NoSuchFileMessage, []);
        }

        var shown = errorsOnly ? OnlyErrors(lines, type == 2) : lines;
        var limit = ClampRows(maxRows);
        var tooMany = cut || shown.Count > limit;
        return new ErrorLogResult(null,
            shown.Take(limit).Select(l => l with { Text = LiveQueries.Clean(l.Text, TextLength) }).ToList(), tooMany);
    }

    private static int Find(SqlDataReader r, string name)
    {
        for (var i = 0; i < r.FieldCount; i++)
            if (string.Equals(r.GetName(i), name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
