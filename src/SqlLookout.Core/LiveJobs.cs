using Microsoft.Data.SqlClient;

namespace SqlLookout.Core;

/// <summary>One row of msdb.dbo.sysjobhistory as read. step_id 0 is the outcome of a whole run, higher ids are its steps.</summary>
public sealed record JobHistoryRow(
    Guid JobId, string JobName, long InstanceId, int StepId, string StepName, int Status,
    int RunDate, int RunTime, int RunDuration, int MessageId, int Severity, string Message);

public sealed record JobStepResult(
    int StepId, string Name, int Status, string StatusName, int DurationSeconds, int MessageId, int Severity, string Message);

public sealed record JobRunResult(
    string Job, DateTime? StartServerTime, int DurationSeconds, int Outcome, string OutcomeName, string Message, IReadOnlyList<JobStepResult> Steps);

/// <summary>The runs, or the plain sentence that says why they could not be read (Express, missing right).</summary>
public sealed record JobHistoryResult(string? Error, IReadOnlyList<JobRunResult> Runs, bool Cut = false);

/// <summary>
/// Why an Agent job failed, read on demand from msdb and never stored: each run with the steps that belong to it and the
/// message of every step. Messages come from the monitored server and can contain data. Needs SELECT on msdb.dbo.sysjobs
/// and msdb.dbo.sysjobhistory (the read-only login from sql/create-readonly-login.sql has it).
/// </summary>
public static class LiveJobs
{
    public const int DefaultHours = 24;
    public const int MaxHours = 720;
    public const int RunLimit = 50;
    public const int MessageLength = 2000;
    public const string ExpressMessage = "SQL Server Express has no SQL Server Agent, so there is no job history.";
    public const string NoRightMessage = "The login cannot read the job history. It needs SELECT on msdb.dbo.sysjobs and msdb.dbo.sysjobhistory; see sql/create-readonly-login.sql.";

    // Per run: the outcome row (step_id 0) and every row of that job after the previous outcome row. Grouping is done in
    // GroupRuns. run_date and run_time are server-local integers (yyyymmdd, hhmmss), so the window is compared in the same form.
    private const string Sql = """
        DECLARE @since datetime = DATEADD(HOUR, -@hours, GETDATE());
        DECLARE @sinceDate int = CONVERT(int, CONVERT(char(8), @since, 112));
        DECLARE @sinceTime int = DATEPART(HOUR, @since) * 10000 + DATEPART(MINUTE, @since) * 100 + DATEPART(SECOND, @since);
        WITH runs AS (
            SELECT TOP (@max) h.job_id, h.instance_id,
                   ISNULL((SELECT MAX(p.instance_id) FROM msdb.dbo.sysjobhistory AS p
                           WHERE p.job_id = h.job_id AND p.step_id = 0 AND p.instance_id < h.instance_id), 0) AS prev_id
            FROM msdb.dbo.sysjobhistory AS h
            JOIN msdb.dbo.sysjobs AS j ON j.job_id = h.job_id
            WHERE h.step_id = 0
              AND (h.run_date > @sinceDate OR (h.run_date = @sinceDate AND h.run_time >= @sinceTime))
              AND (@failedOnly = 0 OR h.run_status <> 1)
              AND (@job IS NULL OR j.name LIKE @job ESCAPE N'\')
            ORDER BY h.instance_id DESC
        )
        SELECT h.job_id, j.name, h.instance_id, h.step_id, ISNULL(h.step_name, N''), h.run_status, h.run_date, h.run_time, h.run_duration,
               h.sql_message_id, h.sql_severity, ISNULL(h.message, N'')
        FROM runs AS r
        JOIN msdb.dbo.sysjobhistory AS h ON h.job_id = r.job_id AND h.instance_id > r.prev_id AND h.instance_id <= r.instance_id
        JOIN msdb.dbo.sysjobs AS j ON j.job_id = h.job_id
        ORDER BY h.instance_id;
        """;

    public static int ClampHours(int? hours) => Math.Clamp(hours ?? DefaultHours, 1, MaxHours);

    /// <summary>The name filter as a LIKE pattern that matches anywhere in the job name, with the wildcards of the caller's text taken literally.</summary>
    public static string? LikePattern(string? job)
    {
        if (string.IsNullOrWhiteSpace(job)) return null;
        var text = job.Trim();
        if (text.Length > 128) text = text[..128];
        return "%" + text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[") + "%";
    }

    /// <summary>run_date (yyyymmdd) and run_time (hhmmss) as integers to a date; null when they are not a real date (0 for a job that never ran).</summary>
    public static DateTime? DecodeStart(int runDate, int runTime)
    {
        if (runDate <= 0) return null;
        int year = runDate / 10000, month = runDate / 100 % 100, day = runDate % 100;
        int hour = runTime / 10000, minute = runTime / 100 % 100, second = runTime % 100;
        if (year < 1 || year > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        if (hour > 23 || minute > 59 || second > 59) return null;
        return new DateTime(year, month, day, hour, minute, second);
    }

    /// <summary>run_duration is hhmmss as an integer (the hours can pass 99), not a number of seconds.</summary>
    public static int DecodeDurationSeconds(int runDuration) =>
        runDuration <= 0 ? 0 : runDuration / 10000 * 3600 + runDuration / 100 % 100 * 60 + runDuration % 100;

    public static string StatusName(int status) => status switch
    {
        0 => "failed", 1 => "succeeded", 2 => "retry", 3 => "canceled", 4 => "in progress", _ => "unknown",
    };

    /// <summary>
    /// Puts the rows into runs. Rows of one job are read in instance_id order; the step rows (step_id &gt; 0) since the last
    /// outcome row (step_id 0) belong to the next outcome row. Steps still waiting at the end belong to a run that has not
    /// finished and are left out. Newest run first, at most <paramref name="max"/>.
    /// </summary>
    public static List<JobRunResult> GroupRuns(IEnumerable<JobHistoryRow> rows, int max = RunLimit)
    {
        var done = new List<(long Instance, JobRunResult Run)>();
        foreach (var job in rows.GroupBy(r => r.JobId))
        {
            var steps = new List<JobHistoryRow>();
            foreach (var row in job.OrderBy(r => r.InstanceId))
            {
                if (row.StepId > 0) { steps.Add(row); continue; }
                done.Add((row.InstanceId, new JobRunResult(
                    row.JobName, DecodeStart(row.RunDate, row.RunTime), DecodeDurationSeconds(row.RunDuration), row.Status, StatusName(row.Status),
                    LiveQueries.Clean(row.Message, MessageLength),
                    steps.Select(s => new JobStepResult(s.StepId, s.StepName, s.Status, StatusName(s.Status), DecodeDurationSeconds(s.RunDuration),
                        s.MessageId, s.Severity, LiveQueries.Clean(s.Message, MessageLength))).ToList())));
                steps = [];
            }
        }
        return done.OrderByDescending(d => d.Run.StartServerTime ?? DateTime.MinValue).ThenByDescending(d => d.Instance).Take(max).Select(d => d.Run).ToList();
    }

    public static async Task<JobHistoryResult> ReadAsync(SqlConnection connection, int hours, string? jobName, bool failedOnly, CancellationToken ct)
    {
        var info = await ServerInfo.ReadAsync(connection, ct);
        if (info.IsExpress) return new JobHistoryResult(ExpressMessage, []);

        var rows = new List<JobHistoryRow>();
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = Sql;
            cmd.CommandTimeout = 25;
            cmd.Parameters.AddWithValue("@hours", ClampHours(hours));
            cmd.Parameters.AddWithValue("@max", RunLimit);
            cmd.Parameters.AddWithValue("@failedOnly", failedOnly ? 1 : 0);
            cmd.Parameters.AddWithValue("@job", (object?)LikePattern(jobName) ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                rows.Add(new JobHistoryRow(
                    r.GetGuid(0), r.GetString(1), Convert.ToInt64(r.GetValue(2)), r.GetInt32(3), r.GetString(4), Convert.ToInt32(r.GetValue(5)),
                    r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), Convert.ToInt32(r.GetValue(10)), r.GetString(11)));
        }
        catch (SqlException ex) when (ex.Number is 229 or 262 or 297 or 300)
        {
            return new JobHistoryResult(NoRightMessage, []);
        }
        var runs = GroupRuns(rows);
        return new JobHistoryResult(null, runs, runs.Count >= RunLimit);
    }
}
