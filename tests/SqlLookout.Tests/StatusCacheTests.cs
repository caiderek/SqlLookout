using Microsoft.Data.Sqlite;
using SqlLookout.Core;
using SqlLookout.Service;
using SqlLookout.Storage;
using Xunit;

namespace SqlLookout.Tests;

public sealed class StatusCacheTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"sqllookout-statuscache-{Guid.NewGuid():N}.db");
    private SqliteHistoryStore _store = null!;

    private static SqlLookoutConfig Config() => new()
    {
        Instances = [new InstanceConfig { Name = "prod", ConnectionString = "Server=x;Integrated Security=true" }],
    };

    public async Task InitializeAsync()
    {
        _store = new SqliteHistoryStore(_file);
        await _store.InitializeAsync();
        await AppendAsync(Now, "SUSPECT", 4);
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(_file)!, Path.GetFileName(_file) + "*")) File.Delete(f);
    }

    private async Task AppendAsync(DateTime at, string state, double code)
    {
        await _store.AppendAsync("prod", CollectorCatalog.Connectivity, at, TimeSpan.Zero, CollectionResult.Ok([]));
        await _store.AppendAsync("prod", "database_state", at, TimeSpan.Zero, CollectionResult.Ok([new Sample("db_state", "Sales", code, state)]));
    }

    [Fact]
    public async Task A_page_within_the_max_age_gets_the_kept_status_and_a_later_one_sees_new_data()
    {
        var cache = new StatusCache(_store, TimeSpan.FromMinutes(2));
        var config = Config();

        var first = await cache.GetAsync(config, "prod", Now);
        Assert.Contains(first.Findings, f => f.Title.Contains("Sales"));

        await AppendAsync(Now.AddMinutes(1), "ONLINE", 0);       // the database came back

        var kept = await cache.GetAsync(config, "PROD", Now.AddSeconds(90));     // names are case-insensitive
        Assert.Same(first, kept);

        var later = await cache.GetAsync(config, "prod", Now.AddMinutes(3));
        Assert.NotSame(first, later);
        Assert.Equal(Now.AddMinutes(1), later.LastDataUtc);
        Assert.DoesNotContain(later.Findings, f => f.Title.Contains("Sales"));
    }

    [Fact]
    public async Task A_settings_change_is_seen_at_once()
    {
        var cache = new StatusCache(_store, TimeSpan.FromMinutes(2));
        var first = await cache.GetAsync(Config(), "prod", Now);
        Assert.NotEmpty(first.Findings);

        await AppendAsync(Now.AddSeconds(5), "ONLINE", 0);

        // Saving settings makes a new configuration object; the kept status must not survive it.
        var after = await cache.GetAsync(Config(), "prod", Now.AddSeconds(10));
        Assert.Empty(after.Findings);
    }

    [Fact]
    public async Task The_background_pass_fills_the_cache_so_a_page_does_not_build_one()
    {
        var cache = new StatusCache(_store, TimeSpan.FromMinutes(2));
        var config = Config();
        var before = await cache.GetAsync(config, "prod", Now);

        await AppendAsync(Now.AddMinutes(1), "ONLINE", 0);
        await cache.RefreshAllAsync(config, Now.AddMinutes(1), CancellationToken.None);

        var page = await cache.GetAsync(config, "prod", Now.AddMinutes(1).AddSeconds(5));
        Assert.NotSame(before, page);
        Assert.Equal(Now.AddMinutes(1), page.LastDataUtc);
        Assert.Same(page, await cache.GetAsync(config, "prod", Now.AddMinutes(1).AddSeconds(30)));
    }

    [Fact]
    public async Task A_closed_browser_tab_does_not_leave_a_broken_status_behind()
    {
        var cache = new StatusCache(_store, TimeSpan.FromMinutes(2));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await cache.GetAsync(Config(), "prod", Now, cancelled.Token); }
        catch (OperationCanceledException) { }       // a fast store may already have finished; either way is fine

        var next = await cache.GetAsync(Config(), "prod", Now.AddSeconds(1));
        Assert.NotEmpty(next.Findings);
    }

    [Fact]
    public async Task Max_age_zero_keeps_nothing()
    {
        var cache = new StatusCache(_store, TimeSpan.Zero);
        var config = Config();
        var first = await cache.GetAsync(config, "prod", Now);
        Assert.NotSame(first, await cache.GetAsync(config, "prod", Now));
    }
}
