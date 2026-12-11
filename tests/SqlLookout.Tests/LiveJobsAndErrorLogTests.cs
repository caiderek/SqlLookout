using Microsoft.Data.SqlClient;
using SqlLookout.Core;

namespace SqlLookout.Tests;

/// <summary>Agent job history and error log reads: decoding, grouping, filtering, clamping, and both against a real server.</summary>
public sealed class LiveJobsAndErrorLogTests
{
    private static readonly string ConnectionString =
        Environment.GetEnvironmentVariable("SQLLOOKOUT_TEST_CONNECTION")
        ?? "Server=localhost;Database=master;Integrated Security=true;TrustServerCertificate=true";

    // ---------------------------------------------------------------- job history decoding and grouping

    [Fact]
    public void Run_date_and_time_integers_become_a_date_and_bad_values_become_null()
    {
        Assert.Equal(new DateTime(2026, 12, 11, 7, 5, 9), LiveJobs.DecodeStart(20261211, 70509));
        Assert.Equal(new DateTime(2026, 1, 2, 23, 59, 59), LiveJobs.DecodeStart(20260102, 235959));
        Assert.Equal(new DateTime(2026, 1, 2, 0, 0, 0), LiveJobs.DecodeStart(20260102, 0));
        Assert.Null(LiveJobs.DecodeStart(0, 0));
        Assert.Null(LiveJobs.DecodeStart(20261301, 0));      // month 13
        Assert.Null(LiveJobs.DecodeStart(20260230, 0));      // no 30 February
        Assert.Null(LiveJobs.DecodeStart(20260101, 246100)); // hour 24
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 5)]
    [InlineData(130, 90)]          // 1 min 30 s
    [InlineData(10000, 3600)]
    [InlineData(12345, 5025)]      // 1 h 23 min 45 s
    [InlineData(1000000, 360000)]  // 100 hours: the hour part passes two digits
    public void Duration_integer_is_hhmmss_not_seconds(int encoded, int seconds) =>
        Assert.Equal(seconds, LiveJobs.DecodeDurationSeconds(encoded));

    private static JobHistoryRow Row(Guid job, string name, long instance, int step, int status, string message, string stepName = "", int date = 20261211, int time = 70000) =>
        new(job, name, instance, step, stepName, status, date, time, 130, step > 0 ? 50000 : 0, step > 0 ? 16 : 0, message);

    [Fact]
    public void Step_rows_belong_to_the_next_outcome_row_of_the_same_job()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var runs = LiveJobs.GroupRuns(
        [
            // Job A: first run (ids 1-3, two steps, failed), second run (ids 4-5, one step, succeeded). Job B interleaves (ids 2.5..).
            Row(a, "A", 1, 1, 1, "s1 ok", "first"), Row(a, "A", 3, 2, 0, "boom", "second"), Row(a, "A", 4, 0, 0, "A run 1 failed", date: 20261211, time: 70000),
            Row(b, "B", 5, 1, 0, "b step fails", "only"), Row(b, "B", 6, 0, 0, "B failed", date: 20261211, time: 80000),
            Row(a, "A", 7, 1, 1, "ok again", "first", time: 90000), Row(a, "A", 8, 0, 1, "A run 2 ok", time: 90000),
        ]);

        Assert.Equal(["A", "B", "A"], runs.Select(r => r.Job));                               // newest start first
        Assert.Equal(["A run 2 ok", "B failed", "A run 1 failed"], runs.Select(r => r.Message));
        var failedA = runs[2];
        Assert.Equal(["first", "second"], failedA.Steps.Select(s => s.Name));
        Assert.Equal("failed", failedA.Steps[1].StatusName);
        Assert.Equal("boom", failedA.Steps[1].Message);
        Assert.Equal(50000, failedA.Steps[1].MessageId);
        Assert.Equal(["only"], runs[1].Steps.Select(s => s.Name));                              // B's step is not given to A
        Assert.Equal(["first"], runs[0].Steps.Select(s => s.Name));
        Assert.Equal(new DateTime(2026, 12, 11, 7, 0, 0), failedA.StartServerTime);
        Assert.Equal(90, failedA.DurationSeconds);
        Assert.Equal("failed", failedA.OutcomeName);
    }

    [Fact]
    public void Steps_of_a_run_that_has_not_finished_are_left_out_and_the_count_is_limited()
    {
        var a = Guid.NewGuid();
        var rows = new List<JobHistoryRow> { Row(a, "A", 1, 1, 1, "x"), Row(a, "A", 2, 0, 1, "done"), Row(a, "A", 3, 1, 4, "still running") };
        var runs = LiveJobs.GroupRuns(rows);
        Assert.Single(runs);
        Assert.Single(runs[0].Steps);

        var many = Enumerable.Range(0, 80).Select(i => Row(a, "A", 10 + i, 0, 0, "f", time: 10000 + i * 100)).ToList();
        Assert.Equal(LiveJobs.RunLimit, LiveJobs.GroupRuns(many).Count);
        Assert.Equal(3, LiveJobs.GroupRuns(many, 3).Count);
        Assert.Empty(LiveJobs.GroupRuns([]));
    }

    [Fact]
    public void Long_messages_are_cut_and_made_one_line()
    {
        var a = Guid.NewGuid();
        var step = LiveJobs.GroupRuns([Row(a, "A", 1, 1, 0, "line1\r\nline2 " + new string('x', 5000)), Row(a, "A", 2, 0, 0, "x")])[0].Steps[0];
        Assert.StartsWith("line1 line2 x", step.Message);
        Assert.Equal(LiveJobs.MessageLength + 1, step.Message.Length);
    }

    [Fact]
    public void Job_filter_is_a_contains_pattern_with_wildcards_taken_literally()
    {
        Assert.Null(LiveJobs.LikePattern(null));
        Assert.Null(LiveJobs.LikePattern("  "));
        Assert.Equal("%nightly%", LiveJobs.LikePattern(" nightly "));
        Assert.Equal(@"%a\%b\_c\[d%", LiveJobs.LikePattern("a%b_c[d"));
        Assert.Equal(128 + 2, LiveJobs.LikePattern(new string('x', 500))!.Length);
    }

    [Fact]
    public void Numbers_are_clamped_to_what_the_tools_allow()
    {
        Assert.Equal(24, LiveJobs.ClampHours(null));
        Assert.Equal(1, LiveJobs.ClampHours(0));
        Assert.Equal(1, LiveJobs.ClampHours(-5));
        Assert.Equal(720, LiveJobs.ClampHours(100000));
        Assert.Equal(24, LiveErrorLog.ClampHours(null));
        Assert.Equal(720, LiveErrorLog.ClampHours(int.MaxValue));
        Assert.Equal(1, LiveErrorLog.ClampRows(0));
        Assert.Equal(200, LiveErrorLog.ClampRows(null));
        Assert.Equal(1000, LiveErrorLog.ClampRows(50000));
        Assert.Equal(0, LiveErrorLog.ClampFile(-3));
        Assert.Equal(9, LiveErrorLog.ClampFile(10));
        Assert.Equal(1, LiveErrorLog.TypeOf("SQL"));
        Assert.Equal(2, LiveErrorLog.TypeOf(" agent "));
        Assert.Equal(1, LiveErrorLog.TypeOf(null));
        Assert.Null(LiveErrorLog.TypeOf("security"));
    }

    // ---------------------------------------------------------------- error log filtering

    private static ErrorLogLine L(int second, string text, int? level = null) => new(new DateTime(2026, 12, 11, 7, 0, second), null, level, text);

    [Fact]
    public void Errors_only_keeps_the_error_line_and_the_message_written_right_after_it()
    {
        // Newest first, as the server returns them: the message is listed before its "Error:" header.
        List<ErrorLogLine> lines =
        [
            L(9, "Backup finished"),
            L(8, "the message of the second error"),
            L(8, "Error: 50000, Severity: 16, State: 1."),
            L(7, "Login succeeded"),
            L(5, "A message with a different time"),
            L(4, "Error: 823, Severity: 24, State: 2."),
            L(3, "Starting up"),
        ];

        var kept = LiveErrorLog.OnlyErrors(lines, agentLog: false);

        Assert.Equal(
            ["the message of the second error", "Error: 50000, Severity: 16, State: 1.", "Error: 823, Severity: 24, State: 2."],
            kept.Select(l => l.Text));
    }

    [Fact]
    public void Errors_only_recognises_a_translated_error_header_by_its_shape()
    {
        var kept = LiveErrorLog.OnlyErrors([L(2, "訊息內容"), L(2, "錯誤: 50000,嚴重性: 16,狀態: 1。"), L(1, "其他")], agentLog: false);
        Assert.Equal(["訊息內容", "錯誤: 50000,嚴重性: 16,狀態: 1。"], kept.Select(l => l.Text));
    }

    [Fact]
    public void Agent_log_errors_are_the_rows_with_error_level_one()
    {
        var kept = LiveErrorLog.OnlyErrors([L(3, "info", 3), L(2, "bad", 1), L(1, "warn", 2), L(0, "bad too", 1)], agentLog: true);
        Assert.Equal(["bad", "bad too"], kept.Select(l => l.Text));
    }

    // ---------------------------------------------------------------- real server

    private static async Task<SqlConnection> OpenAsync()
    {
        var c = new SqlConnection(ConnectionString);
        await c.OpenAsync();
        return c;
    }

    private static async Task Exec(SqlConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task A_logged_error_is_found_by_search_and_by_errors_only_and_the_agent_log_has_its_own_shape()
    {
        var probe = Guid.NewGuid().ToString("N");
        await using var c = await OpenAsync();
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "RAISERROR('sqllookout errorlog probe %s', 16, 1, @p) WITH LOG;";
            cmd.Parameters.AddWithValue("@p", probe);
            await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteNonQueryAsync());
        }

        var found = await LiveErrorLog.ReadAsync(c, "sql", 0, probe, 1, false, null, CancellationToken.None);
        Assert.Null(found.Error);
        Assert.Contains(found.Lines, l => l.Text.Contains(probe));
        Assert.All(found.Lines, l => Assert.NotNull(l.Process));
        Assert.All(found.Lines, l => Assert.Null(l.Level));
        Assert.True(found.Lines.Zip(found.Lines.Skip(1)).All(p => p.First.Time >= p.Second.Time));   // newest first

        // The message line has the probe; the "Error: 50000, Severity: 16" header before it is kept by errors-only.
        var errors = await LiveErrorLog.ReadAsync(c, "sql", 0, null, 1, true, 1000, CancellationToken.None);
        Assert.Contains(errors.Lines, l => l.Text.Contains(probe));
        Assert.True(errors.Lines.Count <= (await LiveErrorLog.ReadAsync(c, "sql", 0, null, 1, false, 1000, CancellationToken.None)).Lines.Count);

        var none = await LiveErrorLog.ReadAsync(c, "sql", 0, "no-such-text-" + Guid.NewGuid().ToString("N"), 1, false, null, CancellationToken.None);
        Assert.Empty(none.Lines);

        var limited = await LiveErrorLog.ReadAsync(c, "sql", 0, null, 720, false, 3, CancellationToken.None);
        Assert.True(limited.Lines.Count <= 3);

        var agent = await LiveErrorLog.ReadAsync(c, "agent", 0, null, 720, false, 50, CancellationToken.None);
        var agentNone = await LiveErrorLog.ReadAsync(c, "agent", 0, "no-such-text-" + probe, 720, false, 50, CancellationToken.None);   // the server sends no result set at all
        Assert.Null(agentNone.Error);
        Assert.Empty(agentNone.Lines);
        if (agent.Error is null)
        {
            Assert.All(agent.Lines, l => Assert.NotNull(l.Level));
            Assert.All(agent.Lines, l => Assert.Null(l.Process));
            var agentErrors = await LiveErrorLog.ReadAsync(c, "agent", 0, null, 720, true, 1000, CancellationToken.None);
            Assert.All(agentErrors.Lines, l => Assert.Equal(1, l.Level));
        }
    }

    [Fact]
    public async Task An_older_log_file_is_read_whole_and_a_missing_one_gets_a_plain_answer()
    {
        await using var c = await OpenAsync();
        // File 1 ended when the current log started, so a one-hour window would hide every line of it.
        var older = await LiveErrorLog.ReadAsync(c, "sql", 1, null, 1, false, 50, CancellationToken.None);
        if (older.Error == LiveErrorLog.NoSuchFileMessage) return;   // a server that has never cycled its log
        Assert.Null(older.Error);
        Assert.NotEmpty(older.Lines);

        // Find a file number past the last one that exists (at most 9 is read).
        var counts = new List<int>();
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "EXEC sp_enumerrorlogs;";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) counts.Add(Convert.ToInt32(r.GetValue(0)));
        }
        if (counts.Max() >= 9) return;
        var missing = await LiveErrorLog.ReadAsync(c, "sql", 9, null, 24, false, 50, CancellationToken.None);
        Assert.Equal(LiveErrorLog.NoSuchFileMessage, missing.Error);
    }

    [Fact]
    public async Task Without_the_right_to_run_xp_readerrorlog_the_answer_says_what_is_needed()
    {
        var user = "slk_noright_" + Guid.NewGuid().ToString("N")[..8];
        await using var c = await OpenAsync();
        await Exec(c, $"CREATE USER [{user}] WITHOUT LOGIN;");
        try
        {
            await Exec(c, $"EXECUTE AS USER = N'{user}';");   // this connection now has no right on the procedure
            var result = await LiveErrorLog.ReadAsync(c, "sql", 0, null, 1, false, null, CancellationToken.None);
            await Exec(c, "REVERT;");
            Assert.Equal(LiveErrorLog.NoRightMessage, result.Error);
            Assert.Empty(result.Lines);
            Assert.Contains("xp_readerrorlog", result.Error);
        }
        finally
        {
            try { await Exec(c, "REVERT;"); } catch (SqlException) { }
            await Exec(c, $"DROP USER IF EXISTS [{user}];");
        }
    }

    private static async Task<bool> AgentIsRunningAsync(SqlConnection c)
    {
        try
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sys.dm_server_services WHERE servicename LIKE N'SQL Server Agent%' AND status_desc = N'Running';";
            return Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0;
        }
        catch (SqlException) { return false; }
    }

    [Fact]
    public async Task A_failed_agent_job_shows_its_failing_step_and_error_message_in_the_history()
    {
        await using var c = await OpenAsync();
        // No Agent (Express, or the service stopped): there is nothing to run, so this check has nothing to prove here.
        if ((await ServerInfo.ReadAsync(c)).IsExpress || !await AgentIsRunningAsync(c)) return;

        var name = "SqlLookoutTest_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await Exec(c, $"""
                EXEC msdb.dbo.sp_add_job @job_name = N'{name}';
                EXEC msdb.dbo.sp_add_jobstep @job_name = N'{name}', @step_name = N'ok step', @subsystem = N'TSQL', @command = N'SELECT 1;', @on_success_action = 3;
                EXEC msdb.dbo.sp_add_jobstep @job_name = N'{name}', @step_name = N'failing step', @subsystem = N'TSQL',
                     @command = N'RAISERROR(''sqllookout test failure'', 16, 1);', @on_fail_action = 2;
                EXEC msdb.dbo.sp_add_jobserver @job_name = N'{name}';
                EXEC msdb.dbo.sp_start_job @job_name = N'{name}';
                """);

            JobRunResult? run = null;
            for (var i = 0; i < 40 && run is null; i++)
            {
                await Task.Delay(1000);
                var result = await LiveJobs.ReadAsync(c, 1, name, true, CancellationToken.None);
                Assert.Null(result.Error);
                run = result.Runs.FirstOrDefault();
            }

            Assert.NotNull(run);
            Assert.Equal(name, run!.Job);
            Assert.Equal("failed", run.OutcomeName);
            Assert.NotNull(run.StartServerTime);
            Assert.True(Math.Abs((DateTime.Now - run.StartServerTime!.Value).TotalMinutes) < 5);
            var failing = Assert.Single(run.Steps, s => s.Name == "failing step");
            Assert.Equal("failed", failing.StatusName);
            Assert.Contains("sqllookout test failure", failing.Message);
            Assert.Equal(50000, failing.MessageId);
            Assert.Equal(16, failing.Severity);
            Assert.Equal(["ok step", "failing step"], run.Steps.Select(s => s.Name));
            Assert.Equal("succeeded", run.Steps[0].StatusName);

            // A name filter that matches nothing, and failedOnly=false still listing this run.
            Assert.Empty((await LiveJobs.ReadAsync(c, 1, name + "_nope", true, CancellationToken.None)).Runs);
            Assert.Single((await LiveJobs.ReadAsync(c, 1, name, false, CancellationToken.None)).Runs);
        }
        finally
        {
            try { await Exec(c, $"IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobs WHERE name = N'{name}') EXEC msdb.dbo.sp_delete_job @job_name = N'{name}', @delete_history = 1;"); }
            catch (SqlException) { }
        }
    }
}
