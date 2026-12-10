using System.Collections.Concurrent;
using SqlLookout.Core;
using SqlLookout.Storage;

namespace SqlLookout.Service;

/// <summary>
/// Keeps each instance's <see cref="InstanceStatus"/> for a short while, so opening a page does not re-run every alert
/// rule for every server (with dozens of servers that took several seconds per page). A background pass refreshes all
/// of them about once a minute; a page only builds a status itself when none is fresh enough.
/// An entry is thrown away as soon as the configuration changes (settings, thresholds, ignore rules, language),
/// because the problems found depend on it.
/// </summary>
public sealed class StatusCache(IHistoryStore store, TimeSpan maxAge)
{
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromMinutes(2);

    private sealed record Entry(SqlLookoutConfig Config, string Language, DateTime BuiltUtc, Task<InstanceStatus> Status);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public StatusCache(IHistoryStore store) : this(store, DefaultMaxAge)
    {
    }

    public TimeSpan MaxAge => maxAge;

    public Task<InstanceStatus> GetAsync(SqlLookoutConfig config, string instance, DateTime nowUtc, CancellationToken ct = default)
    {
        if (_entries.TryGetValue(instance, out var entry) && Usable(entry, config, nowUtc))
            return entry.Status.WaitAsync(ct);

        // Not tied to the request: a closed browser tab must not leave a cancelled status behind for the next visitor.
        var task = StatusReport.BuildAsync(store, config, instance, nowUtc, CancellationToken.None);
        if (maxAge > TimeSpan.Zero) _entries[instance] = new Entry(config, Loc.Language, nowUtc, task);
        return task.WaitAsync(ct);
    }

    /// <summary>Builds every configured instance's status again; the old one keeps being served until the new one is ready.</summary>
    public async Task RefreshAllAsync(SqlLookoutConfig config, DateTime nowUtc, CancellationToken ct)
    {
        using var language = Loc.Use(config.Language);       // the problem titles are written in the page language
        foreach (var instance in config.Instances)
        {
            ct.ThrowIfCancellationRequested();
            var status = await StatusReport.BuildAsync(store, config, instance.Name, nowUtc, ct);
            _entries[instance.Name] = new Entry(config, Loc.Language, nowUtc, Task.FromResult(status));
        }
        foreach (var gone in _entries.Keys.Where(k => !config.Instances.Any(i => string.Equals(i.Name, k, StringComparison.OrdinalIgnoreCase))))
            _entries.TryRemove(gone, out _);
    }

    private bool Usable(Entry entry, SqlLookoutConfig config, DateTime nowUtc) =>
        ReferenceEquals(entry.Config, config)
        && entry.Language == Loc.Language
        && nowUtc - entry.BuiltUtc < maxAge
        && !entry.Status.IsFaulted && !entry.Status.IsCanceled;
}
