using System.Globalization;
using System.Text;
using System.Text.Json;
using DotCraft.Agents;

namespace DotCraft.Antigravity;

internal sealed class AntigravityUsage(
    string root,
    AntigravityProfile profile,
    AntigravityLimits limits,
    TimeProvider? clock = null)
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FailureRetryCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClockSkewAllowance = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(25);
    private static readonly Version MinimumCliVersion = new(1, 5, 22);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _queryGate = new(1, 1);
    private readonly object _stateLock = new();
    private CachedUsage _cache = new(null, DateTimeOffset.MinValue);
    private long _generation;

    public void Clear(bool clearSharedCache)
    {
        lock (_stateLock)
        {
            _generation++;
            _cache = new CachedUsage(null, DateTimeOffset.MinValue);
        }

        if (clearSharedCache)
            profile.TryDeleteUsageCache();
    }

    public async Task<ProviderUsageSnapshot?> ReadUnderAccountReadAsync(
        CancellationToken ct,
        Func<CancellationToken, Task<ProviderAuthenticationStatus>> getStatusAsync)
    {
        var now = _clock.GetUtcNow();
        lock (_stateLock)
        {
            if (now < _cache.RefreshAfter)
                return WithPassiveStatus(_cache.Snapshot);
        }

        await _queryGate.WaitAsync(ct);
        try
        {
            CachedUsage cache;
            long generation;
            now = _clock.GetUtcNow();
            lock (_stateLock)
            {
                if (now < _cache.RefreshAfter)
                    return WithPassiveStatus(_cache.Snapshot);
                cache = _cache;
                generation = _generation;
            }

            var epoch = profile.CurrentEpoch;
            if (TryReadSharedCache(now, epoch) is { } shared)
            {
                return WithPassiveStatus(Commit(generation, shared));
            }

            var outcome = await QueryAsync(getStatusAsync, ct);
            ct.ThrowIfCancellationRequested();
            now = _clock.GetUtcNow();

            CachedUsage updated;
            switch (outcome.Kind)
            {
                case QueryOutcomeKind.Success:
                    updated = new CachedUsage(outcome.Snapshot, now + CacheTtl);
                    if (CommitIfCurrent(generation, updated, out var committed))
                        TryWriteSharedCache(epoch, outcome.Snapshot!, updated.RefreshAfter);
                    return WithPassiveStatus(committed);

                case QueryOutcomeKind.DefinitiveUnavailable:
                    updated = new CachedUsage(null, DateTimeOffset.MinValue);
                    if (CommitIfCurrent(generation, updated, out var cleared) && outcome.ClearSharedCache)
                        profile.TryDeleteUsageCache();
                    return WithPassiveStatus(cleared);

                default:
                    updated = new CachedUsage(cache.Snapshot, now + FailureRetryCooldown);
                    return WithPassiveStatus(Commit(generation, updated));
            }
        }
        finally
        {
            _queryGate.Release();
        }
    }

    private ProviderUsageSnapshot? Commit(long generation, CachedUsage updated)
    {
        CommitIfCurrent(generation, updated, out var snapshot);
        return snapshot;
    }

    private bool CommitIfCurrent(long generation, CachedUsage updated, out ProviderUsageSnapshot? snapshot)
    {
        lock (_stateLock)
        {
            if (_generation == generation)
            {
                _cache = updated;
                snapshot = updated.Snapshot;
                return true;
            }
            snapshot = _cache.Snapshot;
            return false;
        }
    }

    private async Task<QueryOutcome> QueryAsync(
        Func<CancellationToken, Task<ProviderAuthenticationStatus>> getStatusAsync,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(QueryTimeout);
        var token = timeout.Token;
        try
        {
            var executable = await profile.RequireExecutableAsync(token);
            if (profile.CliVersion is not { } version || version < MinimumCliVersion)
                return QueryOutcome.Definitive(clearSharedCache: false);

            var status = await getStatusAsync(token);
            if (!status.IsAuthenticated)
            {
                return status.FailureCode is AntigravityAccount.LoginRequiredCode or AntigravityLimits.SuspendedCode
                    ? QueryOutcome.Definitive(clearSharedCache: true)
                    : QueryOutcome.Transient();
            }

            await profile.PrepareAsync(token);
            await using var directory = new PrivateDirectory(root, "usage-");
            await using var process = new AntigravityProcess(
                executable, directory.EnsureSubdirectory("work"), ["usage", "--json"], profile.BuildEnvironment());
            process.Input.Close();
            var (exitCode, stdout, _) = await process.ReadToExitAsync(token);
            if (exitCode != 0)
                return QueryOutcome.Transient();
            using var document = JsonDocument.Parse(stdout);
            return ParseUsage(document.RootElement, _clock.GetUtcNow()) is { } snapshot
                ? QueryOutcome.Success(snapshot)
                : QueryOutcome.Transient();
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return QueryOutcome.Transient();
        }
        catch (ProviderAuthenticationException ex) when (ex.Code is "Antigravity.CliNotFound" or AntigravityProfile.UnsupportedCode)
        {
            return QueryOutcome.Definitive(clearSharedCache: false);
        }
        catch (Exception ex) when (ex is ProviderAuthenticationException or IOException or UnauthorizedAccessException or JsonException
            || ex is InvalidOperationException && ex.Message.StartsWith("Antigravity.CliNotFound:", StringComparison.Ordinal))
        {
            return QueryOutcome.Transient();
        }
    }

    private CachedUsage? TryReadSharedCache(DateTimeOffset now, string currentEpoch)
    {
        var raw = profile.TryReadUsageCache();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try
        {
            var entry = JsonSerializer.Deserialize<SharedUsageCacheEntry>(raw, AntigravityJson.Compact);
            if (entry is null
                || !string.Equals(entry.Epoch ?? string.Empty, currentEpoch, StringComparison.Ordinal)
                || entry.Values is not { Count: > 0 }
                || now >= entry.RefreshAfter
                || entry.ObservedAt > now + ClockSkewAllowance
                || entry.RefreshAfter > now + CacheTtl + ClockSkewAllowance)
            {
                return null;
            }

            var snapshot = new ProviderUsageSnapshot(
                ObservedAt: entry.ObservedAt,
                Values: entry.Values,
                Labels: entry.Labels,
                Primary: ToRateLimitWindow(entry.Primary),
                Secondary: ToRateLimitWindow(entry.Secondary),
                PluginId: "antigravity");
            return new CachedUsage(snapshot, entry.RefreshAfter);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void TryWriteSharedCache(string epoch, ProviderUsageSnapshot snapshot, DateTimeOffset refreshAfter)
    {
        var entry = new SharedUsageCacheEntry(
            Epoch: epoch,
            ObservedAt: snapshot.ObservedAt,
            RefreshAfter: refreshAfter,
            Values: snapshot.Values,
            Labels: snapshot.Labels,
            Primary: ToSharedWindow(snapshot.Primary),
            Secondary: ToSharedWindow(snapshot.Secondary));
        profile.TryWriteUsageCache(JsonSerializer.Serialize(entry, AntigravityJson.Compact));
    }

    private static ProviderRateLimitWindow? ToRateLimitWindow(SharedWindow? window) =>
        window is null || window.WindowSeconds <= 0
            ? null
            : new ProviderRateLimitWindow(window.UsedPercent, TimeSpan.FromSeconds(window.WindowSeconds), window.ResetAt);

    private static SharedWindow? ToSharedWindow(ProviderRateLimitWindow? window) =>
        window is null
            ? null
            : new SharedWindow(window.UsedPercent, (long)Math.Round(window.WindowDuration.TotalSeconds), window.ResetAt);

    private ProviderUsageSnapshot? WithPassiveStatus(ProviderUsageSnapshot? snapshot)
    {
        var (kind, validationUrl, resetAt) = limits.Snapshot();
        if (kind is null)
            return snapshot;

        var values = snapshot is null ? new Dictionary<string, double>() : new Dictionary<string, double>(snapshot.Values);
        if (resetAt is { } observedReset)
            values["reset_epoch_ms"] = observedReset.ToUnixTimeMilliseconds();
        var labels = snapshot?.Labels;
        if (validationUrl is { } url)
        {
            labels = labels is null
                ? new Dictionary<string, string> { ["validation_url"] = url }
                : new Dictionary<string, string>(labels) { ["validation_url"] = url };
        }

        return (snapshot ?? new ProviderUsageSnapshot(_clock.GetUtcNow(), values, PluginId: "antigravity")) with
        {
            Values = values,
            Labels = labels,
            LimitReachedKind = kind
        };
    }

    private static ProviderUsageSnapshot? ParseUsage(JsonElement root, DateTimeOffset observedAt)
    {
        if (ReadString(root, "status") != "SUCCESS"
            || !TryRead(root, "command", JsonValueKind.Object, out var command)
            || ReadString(command, "name") != "usage"
            || !TryRead(command, "data", JsonValueKind.Object, out var data)
            || !TryRead(data, "groups", JsonValueKind.Array, out var groups))
            return null;

        var values = new Dictionary<string, double>();
        var labels = new Dictionary<string, string>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var order = new List<string>();
        ProviderRateLimitWindow? fiveHour = null;
        ProviderRateLimitWindow? weekly = null;
        foreach (var group in groups.EnumerateArray())
        {
            if (!TryRead(group, "buckets", JsonValueKind.Array, out var buckets))
                continue;

            var groupName = ReadString(group, "name") ?? "Antigravity";
            foreach (var bucket in buckets.EnumerateArray())
            {
                if (ReadString(bucket, "id") is not { } id
                    || !TryRead(bucket, "remaining_fraction", JsonValueKind.Number, out var fraction)
                    || !fraction.TryGetDouble(out var remaining) || !double.IsFinite(remaining))
                    continue;

                var key = PoolKey(id);
                var uniqueKey = key;
                for (var suffix = 2; !keys.Add(uniqueKey); suffix++)
                    uniqueKey = $"{key}_{suffix.ToString(CultureInfo.InvariantCulture)}";

                var window = ReadString(bucket, "window");
                var windowLabel = window switch
                {
                    "5h" => "5-hour",
                    "weekly" => "Weekly",
                    _ => ReadString(bucket, "name") ?? "Quota"
                };
                order.Add(uniqueKey);
                labels[$"pool.{uniqueKey}.name"] = $"{groupName} · {windowLabel}";
                var remainingPercent = Math.Clamp(remaining, 0, 1) * 100;
                values[$"pool.{uniqueKey}.remaining"] = remainingPercent;
                if (!TryRead(bucket, "reset_time", JsonValueKind.String, out var reset)
                    || !reset.TryGetDateTimeOffset(out var resetAt) || resetAt <= DateTimeOffset.UnixEpoch)
                    continue;

                values[$"pool.{uniqueKey}.reset_epoch_ms"] = resetAt.ToUnixTimeMilliseconds();
                var usedPercent = (int)Math.Round(100 - remainingPercent);
                if (window == "5h" && (fiveHour is null || usedPercent > fiveHour.UsedPercent))
                    fiveHour = new(usedPercent, TimeSpan.FromHours(5), resetAt);
                else if (window == "weekly" && (weekly is null || usedPercent > weekly.UsedPercent))
                    weekly = new(usedPercent, TimeSpan.FromDays(7), resetAt);
            }
        }

        if (order.Count == 0)
            return null;

        labels["pool_order"] = string.Join(',', order);
        return new(ObservedAt: observedAt, Values: values, Labels: labels,
            Primary: fiveHour ?? weekly, Secondary: fiveHour is null ? null : weekly, PluginId: "antigravity");
    }

    private static bool TryRead(JsonElement parent, string name, JsonValueKind kind, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(name, out value)
            && value.ValueKind == kind;
    }

    private static string? ReadString(JsonElement parent, string name) =>
        TryRead(parent, name, JsonValueKind.String, out var value) && value.GetString()?.Trim() is { Length: > 0 } text
            ? text
            : null;

    private static string PoolKey(string id)
    {
        var key = new StringBuilder();
        foreach (var ch in id.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) key.Append(ch);
            else if (key.Length > 0 && key[^1] != '_') key.Append('_');
        }

        return key.ToString().TrimEnd('_') is { Length: > 0 } value ? value : "quota";
    }

    private enum QueryOutcomeKind { Success, DefinitiveUnavailable, TransientFailure }

    private readonly record struct QueryOutcome(QueryOutcomeKind Kind, ProviderUsageSnapshot? Snapshot = null, bool ClearSharedCache = false)
    {
        public static QueryOutcome Success(ProviderUsageSnapshot snapshot) => new(QueryOutcomeKind.Success, snapshot);
        public static QueryOutcome Definitive(bool clearSharedCache) => new(QueryOutcomeKind.DefinitiveUnavailable, ClearSharedCache: clearSharedCache);
        public static QueryOutcome Transient() => new(QueryOutcomeKind.TransientFailure);
    }

    private sealed record CachedUsage(ProviderUsageSnapshot? Snapshot, DateTimeOffset RefreshAfter);

    private sealed record SharedWindow(int UsedPercent, long WindowSeconds, DateTimeOffset ResetAt);

    private sealed record SharedUsageCacheEntry(
        string? Epoch,
        DateTimeOffset ObservedAt,
        DateTimeOffset RefreshAfter,
        IReadOnlyDictionary<string, double>? Values,
        IReadOnlyDictionary<string, string>? Labels,
        SharedWindow? Primary,
        SharedWindow? Secondary);
}
