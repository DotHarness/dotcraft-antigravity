using System.Diagnostics;
using System.Text.Json.Nodes;
using DotCraft.Agents;

namespace DotCraft.Antigravity;

internal sealed class AntigravityProfile
{
    public const string UnsupportedCode = "Antigravity.ProfileIsolationUnsupported";
    public const string AccountBusyCode = "Antigravity.AccountBusy";
    private const string UnsupportedHint =
        "Isolated sign-in requires Antigravity CLI 1.5.18 or newer in the 1.x series.";
    private const string AccountBusyHint =
        "Another DotCraft host is currently signing in or out of this Antigravity profile.";
    private static readonly Version MinimumCliVersion = new(1, 5, 18);
    private static readonly TimeSpan AccountLockTimeout = TimeSpan.FromSeconds(5);

    private readonly AntigravitySettings _settings;
    private readonly string _profileRoot;
    private readonly string _workRoot;
    private readonly string _home;
    private readonly string _accountLockPath;
    private readonly string _settingsLockPath;
    private readonly string _epochPath;
    private readonly string _usageCachePath;
    private readonly AsyncReaderWriterGate _accountGate = new();
    private readonly SemaphoreSlim _versionGate = new(1, 1);
    private const string AppDataDirectory = "antigravity-cli";
    private (string Path, long Bytes, DateTime Modified)? _versionFingerprint;
    private Version? _cliVersion;
    private string _observedEpoch;

    public AntigravityProfile(AntigravitySettings settings, string profileRoot, string workRoot)
    {
        _settings = settings;
        _profileRoot = profileRoot;
        _workRoot = workRoot;
        _home = Path.Combine(profileRoot, "cli-profile");
        _accountLockPath = Path.Combine(profileRoot, "account.lock");
        _settingsLockPath = Path.Combine(profileRoot, "settings.lock");
        _epochPath = Path.Combine(profileRoot, "account-epoch");
        _usageCachePath = Path.Combine(profileRoot, "usage-cache.json");
        _observedEpoch = ReadEpoch(_epochPath, fallback: string.Empty);
    }

    private string GeminiDirectory => Path.Combine(_home, ".gemini");
    public string CliDirectory => Path.Combine(GeminiDirectory, AppDataDirectory);
    public Version? CliVersion => Volatile.Read(ref _cliVersion);
    public string CurrentEpoch => Volatile.Read(ref _observedEpoch);

    public Task<IDisposable> EnterAccountReadAsync(CancellationToken ct = default) => _accountGate.EnterReadAsync(ct);
    public Task<IDisposable> EnterAccountWriteAsync(CancellationToken ct = default) => _accountGate.EnterWriteAsync(ct);

    public string[] AcpArguments(params string[] args) =>
        ["acp", "--gemini-dir", GeminiDirectory, "--app-data-dir", AppDataDirectory, .. args];

    public async Task<string> RequireExecutableAsync(CancellationToken ct)
    {
        var (executable, found) = AntigravityEnvironment.ResolveExecutable(_settings.ExecutablePath);
        if (!found)
        {
            await _versionGate.WaitAsync(ct);
            try
            {
                _versionFingerprint = null;
                Volatile.Write(ref _cliVersion, null);
            }
            finally { _versionGate.Release(); }
            throw new ProviderAuthenticationException("Antigravity.CliNotFound", AntigravityAccount.InstallHint);
        }

        var info = new FileInfo(executable);
        var fingerprint = (info.FullName, info.Length, info.LastWriteTimeUtc);
        await _versionGate.WaitAsync(ct);
        try
        {
            if (_versionFingerprint != fingerprint)
            {
                _versionFingerprint = null;
                Volatile.Write(ref _cliVersion, null);
                await using var directory = new PrivateDirectory(_workRoot, "account-version-");
                await using var process = new AntigravityProcess(
                    info.FullName, directory.EnsureSubdirectory("work"), ["--version"], BuildEnvironment());
                var (exitCode, stdout, _) = await process.ReadToExitAsync(ct);
                if (exitCode != 0 || !Version.TryParse(stdout.Trim(), out var version))
                    throw new IOException($"Could not determine Antigravity CLI version (exit code {exitCode}).");

                if (version >= MinimumCliVersion && version.Major == MinimumCliVersion.Major)
                    Volatile.Write(ref _cliVersion, version);

                _versionFingerprint = fingerprint;
            }

            if (CliVersion is null)
                throw new ProviderAuthenticationException(UnsupportedCode, UnsupportedHint);
        }
        finally
        {
            _versionGate.Release();
        }

        return info.FullName;
    }

    public Task<IAsyncDisposable> AcquireAccountLockAsync(CancellationToken ct) =>
        AcquireFileLockAsync(_accountLockPath, AccountLockTimeout, ct);

    public bool HasAccountEpochChanged()
    {
        var observed = CurrentEpoch;
        return !string.Equals(ReadEpoch(_epochPath, observed), observed, StringComparison.Ordinal);
    }

    public bool ConsumeAccountEpochChange()
    {
        var observed = CurrentEpoch;
        var current = ReadEpoch(_epochPath, observed);
        if (string.Equals(current, observed, StringComparison.Ordinal))
            return false;

        Volatile.Write(ref _observedEpoch, current);
        return true;
    }

    public void AdvanceAccountEpoch()
    {
        EnsurePrivateDirectory(_profileRoot);
        if (IsPathLink(new FileInfo(_epochPath)))
            throw new IOException("The Antigravity account epoch file cannot be a link.");

        var next = Guid.NewGuid().ToString("N");
        var temporary = _epochPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, next);
            File.Move(temporary, _epochPath, overwrite: true);
            Volatile.Write(ref _observedEpoch, next);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public string? TryReadUsageCache()
    {
        try
        {
            var info = new FileInfo(_usageCachePath);
            if (!info.Exists || IsPathLink(info) || IsPathLink(new DirectoryInfo(_profileRoot)))
                return null;

            using var stream = new FileStream(_usageCachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void TryWriteUsageCache(string json)
    {
        try
        {
            EnsurePrivateDirectory(_profileRoot);
            if (IsPathLink(new FileInfo(_usageCachePath)))
                return;

            var temporary = _usageCachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, json);
                File.Move(temporary, _usageCachePath, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void TryDeleteUsageCache()
    {
        try
        {
            var info = new FileInfo(_usageCachePath);
            if (info.Exists && !IsPathLink(info))
                File.Delete(_usageCachePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async Task PrepareAsync(CancellationToken ct)
    {
        var path = Path.Combine(CliDirectory, "settings.json");
        var json = new JsonObject
        {
            ["auth"] = new JsonObject { ["type"] = "oauth-personal" },
            ["agentMode"] = "",
            ["toolPermission"] = "request-review",
            ["enableTerminalSandbox"] = false,
            ["disableSlashCommands"] = true,
            ["enableJsonHooks"] = false,
            ["useG1Credits"] = _settings.AllowAiCredits,
            ["permissions"] = new JsonObject
            {
                ["allow"] = new JsonArray("mcp(dotcraft/*)"),
                ["deny"] = new JsonArray("command(*)", "read_file(*)", "write_file(*)", "read_url(*)", "execute_url(*)")
            }
        }.ToJsonString(AntigravityJson.Pretty);

        if (await TryMatchesSettingsAsync(path, json, ct))
            return;

        await using var _ = await AcquireFileLockAsync(_settingsLockPath, timeout: null, ct);
        EnsurePrivateDirectory(_profileRoot);
        EnsurePrivateDirectory(_home);
        EnsurePrivateDirectory(GeminiDirectory);
        EnsurePrivateDirectory(CliDirectory);

        if (File.Exists(path))
        {
            if (IsPathLink(new FileInfo(path)))
                throw new IOException("The Antigravity profile settings cannot be a link.");
            if (await File.ReadAllTextAsync(path, ct) == json)
                return;
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, json, ct);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public Dictionary<string, string> BuildEnvironment(IReadOnlyDictionary<string, string>? overrides = null) =>
        AntigravityEnvironment.BuildChildEnvironment(_home, overrides);

    private async Task<bool> TryMatchesSettingsAsync(string path, string expected, CancellationToken ct)
    {
        if (!Directory.Exists(CliDirectory) || !File.Exists(path))
            return false;

        EnsureNotLink(_profileRoot);
        EnsureNotLink(_home);
        EnsureNotLink(GeminiDirectory);
        EnsureNotLink(CliDirectory);
        if (IsPathLink(new FileInfo(path)))
            throw new IOException("The Antigravity profile settings cannot be a link.");

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync(ct) == expected;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private async Task<IAsyncDisposable> AcquireFileLockAsync(
        string lockPath,
        TimeSpan? timeout,
        CancellationToken ct)
    {
        EnsurePrivateDirectory(_profileRoot);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (IsPathLink(new FileInfo(lockPath)))
                throw new IOException("The Antigravity profile lock cannot be a link.");

            try
            {
                var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return new FileLockLease(stream);
            }
            catch (IOException)
            {
                if (timeout is { } limit && Stopwatch.GetElapsedTime(started) >= limit)
                    throw new ProviderAuthenticationException(AccountBusyCode, AccountBusyHint);
                await Task.Delay(25, ct);
            }
        }
    }

    private static string ReadEpoch(string path, string fallback)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || IsPathLink(info))
                    return string.Empty;

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Trim();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return string.Empty;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(10);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return fallback;
            }
        }

        return fallback;
    }

    private static bool IsPathLink(FileSystemInfo entry) =>
        entry.Exists && (entry.LinkTarget is not null || PrivateDirectory.IsLink(entry));

    private static void EnsureNotLink(string path)
    {
        if (IsPathLink(new DirectoryInfo(path)))
            throw new IOException("The Antigravity profile directory cannot be a link.");
    }

    private static void EnsurePrivateDirectory(string path)
    {
        EnsureNotLink(path);
        PrivateDirectory.Create(path);
    }

    private sealed class FileLockLease(FileStream stream) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }
}
