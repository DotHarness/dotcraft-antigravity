using System.Globalization;
using System.Text;
using System.Text.Json;
using DotCraft.Agents;

namespace DotCraft.Antigravity;

internal sealed class AntigravityUsage(
    AntigravitySettings settings,
    string root,
    AntigravityProfile profile,
    AntigravityLimits limits,
    TimeProvider? clock = null)
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(25);
    private static readonly Version MinimumCliVersion = new(1, 5, 22);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private CachedUsage _cache = new(null, DateTimeOffset.MinValue);

    public void Clear() => Interlocked.Exchange(ref _cache, new CachedUsage(null, DateTimeOffset.MinValue));

    public async Task<ProviderUsageSnapshot?> ReadAsync(
        CancellationToken ct,
        Func<CancellationToken, Task<ProviderAuthenticationStatus>> getStatusUnderGate)
    {
        ct.ThrowIfCancellationRequested();
        if (!settings.ShowQuota)
            return WithPassiveStatus(null);

        await profile.AccountGate.WaitAsync(ct);
        try
        {
            var cache = Volatile.Read(ref _cache);
            if (_clock.GetUtcNow() >= cache.RefreshAfter)
            {
                var snapshot = await QueryAsync(getStatusUnderGate, ct);
                ct.ThrowIfCancellationRequested();
                var updated = new CachedUsage(snapshot, _clock.GetUtcNow() + CacheTtl);
                cache = ReferenceEquals(Interlocked.CompareExchange(ref _cache, updated, cache), cache)
                    ? updated
                    : Volatile.Read(ref _cache);
            }

            return WithPassiveStatus(cache.Snapshot);
        }
        finally
        {
            profile.AccountGate.Release();
        }
    }

    private async Task<ProviderUsageSnapshot?> QueryAsync(
        Func<CancellationToken, Task<ProviderAuthenticationStatus>> getStatusUnderGate,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(QueryTimeout);
        var token = timeout.Token;
        try
        {
            var executable = await profile.RequireExecutableAsync(token);
            if (profile.CliVersion is not { } version || version < MinimumCliVersion
                || !(await getStatusUnderGate(token)).IsAuthenticated)
                return null;

            await profile.PrepareAsync(token);
            await using var directory = new PrivateDirectory(root, "usage-");
            await using var process = new AntigravityProcess(
                executable, directory.EnsureSubdirectory("work"), ["usage", "--json"], profile.BuildEnvironment());
            process.Input.Close();
            var (exitCode, stdout, _) = await process.ReadToExitAsync(token);
            if (exitCode != 0)
                return null;
            using var document = JsonDocument.Parse(stdout);
            return ParseUsage(document.RootElement, _clock.GetUtcNow());
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is ProviderAuthenticationException or IOException or UnauthorizedAccessException or JsonException
            || ex is InvalidOperationException && ex.Message.StartsWith("Antigravity.CliNotFound:", StringComparison.Ordinal))
        {
            return null;
        }
    }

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

    private sealed record CachedUsage(ProviderUsageSnapshot? Snapshot, DateTimeOffset RefreshAfter);
}
