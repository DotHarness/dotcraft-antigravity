using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DotCraft.Antigravity;

internal static partial class AntigravityEnvironment
{
    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "::1"];
    private static readonly string[] ProxyEnvVars = ["HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "ALL_PROXY", "all_proxy"];

    private static readonly HashSet<string> AllowedSecretLikeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SSH_AUTH_SOCK",
        "GPG_AGENT_INFO"
    };

    public static (string Executable, bool Found) ResolveExecutable(string configured)
    {
        var trimmed = configured.Trim();
        if (!string.Equals(trimmed, "agy", StringComparison.OrdinalIgnoreCase))
        {
            if (IsPathLike(trimmed))
                return (trimmed, File.Exists(trimmed));
            var fromPath = FindOnPath(trimmed);
            return fromPath is not null ? (fromPath, true) : (trimmed, false);
        }

        foreach (var envVar in new[] { "ANTIGRAVITY_COMMAND", "AGY_CLI_PATH", "ANTIGRAVITY_CLI_PATH" })
        {
            var value = Environment.GetEnvironmentVariable(envVar)?.Trim();
            if (!string.IsNullOrWhiteSpace(value) && File.Exists(value))
                return (value, true);
        }

        if (FindOnPath("agy") is { } resolved)
            return (resolved, true);

        var binary = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(home))
        {
            candidates.Add(Path.Combine(home, ".gemini", "antigravity-cli", "bin", binary));
            candidates.Add(Path.Combine(home, ".local", "bin", binary));
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "agy", "bin", binary));
                candidates.Add(Path.Combine(localAppData, "Programs", "agy", binary));
                candidates.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links", binary));
            }
        }
        else
        {
            candidates.Add(Path.Combine("/usr/local/bin", binary));
            candidates.Add(Path.Combine("/usr/bin", binary));
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return (candidate, true);
        }

        return (trimmed, false);
    }

    public static Dictionary<string, string> BuildChildEnvironment(
        string home,
        IReadOnlyDictionary<string, string>? overrides = null)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var env = new Dictionary<string, string>(comparer);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string name || entry.Value is not string value || ShouldStripEnvironmentVariable(name))
                continue;
            env[name] = value;
        }

        env["HOME"] = home;
        env["USERPROFILE"] = home;
        env["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";
        env["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        ApplyProxyEnvironment(env);

        if (overrides is not null)
            foreach (var (key, value) in overrides)
                env[key] = value;

        return env;
    }

    private static void ApplyProxyEnvironment(Dictionary<string, string> env)
    {
        var explicitProxy = Environment.GetEnvironmentVariable("ANTIGRAVITY_PROXY")?.Trim();
        if (!string.IsNullOrEmpty(explicitProxy))
        {
            foreach (var key in ProxyEnvVars)
                env[key] = explicitProxy;
        }

        var hasProxy = ProxyEnvVars.Any(key => env.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val));
        if (!hasProxy)
            return;

        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "NO_PROXY", "no_proxy" })
        {
            if (!env.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
                continue;
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (seen.Add(part))
                    merged.Add(part);
            }
        }

        foreach (var host in LoopbackHosts)
        {
            if (seen.Add(host))
                merged.Add(host);
        }

        var noProxyValue = string.Join(',', merged);
        env["NO_PROXY"] = noProxyValue;
        if (!OperatingSystem.IsWindows())
            env["no_proxy"] = noProxyValue;
    }


    private static bool ShouldStripEnvironmentVariable(string name)
    {
        if (AllowedSecretLikeNames.Contains(name)) return false;
        var key = name.ToUpperInvariant();
        return key.StartsWith("AGY_", StringComparison.Ordinal)
            || key.StartsWith("ANTIGRAVITY_", StringComparison.Ordinal)
            || key.StartsWith("GEMINI_", StringComparison.Ordinal)
            || key.StartsWith("GOOGLE_", StringComparison.Ordinal)
            || key.StartsWith("CLOUDSDK_", StringComparison.Ordinal)
            || key is "HOME" or "USERPROFILE" or "HOMEDRIVE" or "HOMEPATH" or "XDG_CONFIG_HOME"
                or "XDG_DATA_HOME" or "XDG_STATE_HOME" or "XDG_CACHE_HOME"
            || SecretEnvRegex().IsMatch(name);
    }

    private static bool IsPathLike(string value) =>
        Path.IsPathRooted(value) || value.Contains(Path.DirectorySeparatorChar) || value.Contains(Path.AltDirectorySeparatorChar);

    private static string? FindOnPath(string command)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT")?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                ?? [".EXE", ".CMD", ".BAT", ".COM"])
            : [string.Empty];

        var hasExt = Path.HasExtension(command);
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (string.IsNullOrWhiteSpace(dir)) continue;

            if (hasExt || !OperatingSystem.IsWindows())
            {
                var full = Path.Combine(dir, command);
                if (IsExistingFile(full)) return full;
            }
            else
            {
                foreach (var ext in extensions)
                {
                    var full = Path.Combine(dir, command + ext.ToLowerInvariant());
                    if (IsExistingFile(full)) return full;
                }
            }
        }
        return null;
    }

    private static bool IsExistingFile(string path)
    {
        try { return File.Exists(path); }
        catch { return false; }
    }

    [GeneratedRegex(@"(^|_)(TOKENS?|SECRETS?|PASSWORD|PASSWD|PASSPHRASE|API_?KEY|ACCESS_?KEY|PRIVATE_?KEY|CREDENTIALS?|AUTH|WEBHOOKS?|DSN|COOKIES?)($|_)|(^|_)(DATABASE|DB|REDIS|MONGO\w*|POSTGRES\w*|MYSQL|AMQP|BROKER|CACHE)_(URL|URI)($|_)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretEnvRegex();
}
