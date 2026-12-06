using System.Text.Json.Nodes;
using DotCraft.Agents;

namespace DotCraft.Antigravity;

internal sealed class AntigravityProfile(AntigravitySettings settings, string root) : IDisposable
{
    public const string UnsupportedCode = "Antigravity.ProfileIsolationUnsupported";
    private const string UnsupportedHint =
        "Isolated sign-in requires Antigravity CLI 1.5.18 or newer in the 1.x series.";
    private static readonly Version MinimumCliVersion = new(1, 5, 18);

    private readonly string _home = Path.Combine(root, "cli-profile");
    private const string AppDataDirectory = "antigravity-cli";
    private (string Path, long Bytes, DateTime Modified)? _versionFingerprint;
    private FileStream? _profileLease;

    private string GeminiDirectory => Path.Combine(_home, ".gemini");
    public string CliDirectory => Path.Combine(GeminiDirectory, AppDataDirectory);
    public SemaphoreSlim AccountGate { get; } = new(1, 1);
    public Version? CliVersion { get; private set; }

    public string[] AcpArguments(params string[] args) =>
        ["acp", "--gemini-dir", GeminiDirectory, "--app-data-dir", AppDataDirectory, .. args];

    public async Task<string> RequireExecutableAsync(CancellationToken ct)
    {
        var (executable, found) = AntigravityEnvironment.ResolveExecutable(settings.ExecutablePath);
        if (!found)
        {
            _versionFingerprint = null;
            CliVersion = null;
            throw new ProviderAuthenticationException("Antigravity.CliNotFound", AntigravityAccount.InstallHint);
        }

        try
        {
            _profileLease ??= File.Open(Path.Combine(root, "cli-profile.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new ProviderAuthenticationException("Antigravity.ProfileInUse", "Another DotCraft host is using this Antigravity profile.");
        }

        var info = new FileInfo(executable);
        var fingerprint = (info.FullName, info.Length, info.LastWriteTimeUtc);
        if (_versionFingerprint != fingerprint)
        {
            _versionFingerprint = null;
            CliVersion = null;
            await using var directory = new PrivateDirectory(root, "account-version-");
            await using var process = new AntigravityProcess(
                info.FullName, directory.EnsureSubdirectory("work"), ["--version"], BuildEnvironment());
            var (exitCode, stdout, _) = await process.ReadToExitAsync(ct);
            if (exitCode == 0 && Version.TryParse(stdout.Trim(), out var version)
                && version >= MinimumCliVersion && version.Major == MinimumCliVersion.Major)
            {
                CliVersion = version;
            }

            _versionFingerprint = fingerprint;
        }

        if (CliVersion is null)
            throw new ProviderAuthenticationException(UnsupportedCode, UnsupportedHint);

        return info.FullName;
    }

    public async Task PrepareAsync(CancellationToken ct)
    {
        EnsurePrivateDirectory(_home);
        EnsurePrivateDirectory(GeminiDirectory);
        EnsurePrivateDirectory(CliDirectory);

        var path = Path.Combine(CliDirectory, "settings.json");
        var json = new JsonObject
        {
            ["auth"] = new JsonObject { ["type"] = "oauth-personal" },
            ["agentMode"] = "",
            ["toolPermission"] = "request-review",
            ["enableTerminalSandbox"] = false,
            ["disableSlashCommands"] = true,
            ["enableJsonHooks"] = false,
            ["useG1Credits"] = settings.AllowAiCredits,
            ["permissions"] = new JsonObject
            {
                ["allow"] = new JsonArray("mcp(dotcraft/*)"),
                ["deny"] = new JsonArray("command(*)", "read_file(*)", "write_file(*)", "read_url(*)", "execute_url(*)")
            }
        }.ToJsonString(AntigravityJson.Pretty);
        if (File.Exists(path))
        {
            if (new FileInfo(path).LinkTarget is not null)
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

    public void Dispose() => _profileLease?.Dispose();

    private static void EnsurePrivateDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (directory.LinkTarget is not null)
            throw new IOException("The Antigravity profile directory cannot be a link.");
        PrivateDirectory.Create(path);
    }
}
