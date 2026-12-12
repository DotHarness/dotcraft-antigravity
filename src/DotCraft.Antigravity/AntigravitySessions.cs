using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DotCraft.Antigravity;

internal sealed record AntigravityCheckpoint(
    string ConversationId,
    string Fingerprint,
    int HistoryCount,
    string HistoryHash,
    int? SubmittedMessageCount = null,
    string[]? DiscoveredTools = null)
{
    public static AntigravityCheckpoint Capture(
        string conversationId, string fingerprint, JsonArray history, string[]? discoveredTools, int? submittedMessageCount = null) =>
        new(conversationId, fingerprint, history.Count, AntigravityRequest.HistoryHash(history), submittedMessageCount, discoveredTools);
}

internal sealed class AntigravitySessions(string root, TimeProvider clock)
{
    internal const string CheckpointFile = "checkpoint-v3.json";
    private const int MaxShelvedSessions = 64;
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    internal static string WorkspaceRoot(string dataRoot, string workspace)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        return Path.Combine(dataRoot, "workspaces", AntigravityRequest.Hash(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path));
    }

    public Task WriteCheckpointAsync(string key, PrivateDirectory directory, AntigravityCheckpoint checkpoint)
    {
        var saved = new SavedAntigravitySession(key, clock.GetUtcNow(), checkpoint);
        var json = JsonSerializer.Serialize(saved, AntigravitySessionJson.Default.SavedAntigravitySession);
        return directory.WriteAtomicAsync(CheckpointFile, json, CancellationToken.None);
    }

    public async Task SaveAsync(string key, PrivateDirectory directory, AntigravityCheckpoint checkpoint)
    {
        try
        {
            await WriteCheckpointAsync(key, directory, checkpoint);
            directory.ReleaseRun();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await directory.DisposeAsync();
        }
    }

    public async Task<(PrivateDirectory Directory, AntigravityCheckpoint Checkpoint)?> TakeAsync(string key)
    {
        foreach (var path in Candidates())
        {
            var directory = PrivateDirectory.TryOpenRun(path);
            if (directory is null) continue;

            var saved = Read(path);
            if (saved?.Key != key)
            {
                directory.ReleaseRun();
                continue;
            }

            try
            {
                File.Delete(Path.Combine(path, CheckpointFile));
                if (!Expired(saved))
                {
                    ReapRecordedProcess(path);
                    return (directory, saved.Checkpoint);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            await directory.DisposeAsync();
        }

        return null;
    }

    public async Task PruneAsync(bool clear = false, bool sweepOrphans = false)
    {
        var kept = 0;
        foreach (var path in Candidates(sweepOrphans))
        {
            var directory = PrivateDirectory.TryOpenRun(path);
            if (directory is null) continue;

            if (!clear && Read(path) is { } saved && !Expired(saved) && ++kept <= MaxShelvedSessions)
            {
                directory.ReleaseRun();
                continue;
            }

            if (sweepOrphans)
                ReapRecordedProcess(path);
            try { File.Delete(Path.Combine(path, CheckpointFile)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            await directory.DisposeAsync();
        }
    }

    private static void ReapRecordedProcess(string path)
    {
        if (!PrivateDirectory.IsLink(new FileInfo(Path.Combine(path, AntigravityProcess.PidFileName))))
            AntigravityProcess.TryReapRecordedProcess(path);
    }

    private IEnumerable<string> Candidates(bool includeOrphans = false)
    {
        var parent = new DirectoryInfo(root);
        if (!parent.Exists || PrivateDirectory.IsLink(parent)) return [];

        return parent.EnumerateDirectories("run-*")
            .Where(directory => PrivateDirectory.HasGeneratedName(directory.Name, "run-") && !PrivateDirectory.IsLink(directory))
            .Select(directory => (Path: directory.FullName, Checkpoint: FindCheckpoint(directory.FullName)))
            .Where(entry => includeOrphans || entry.Checkpoint is not null)
            .OrderByDescending(entry => entry.Checkpoint?.LastWriteTimeUtc)
            .Select(entry => entry.Path);
    }

    private static FileInfo? FindCheckpoint(string path)
    {
        var file = new FileInfo(Path.Combine(path, CheckpointFile));
        return file.Exists && !PrivateDirectory.IsLink(file) ? file : null;
    }

    private bool Expired(SavedAntigravitySession saved) => clock.GetUtcNow() - saved.SavedAt >= Lifetime;

    private static SavedAntigravitySession? Read(string path)
    {
        try
        {
            if (FindCheckpoint(path) is not { } checkpointFile) return null;
            var saved = JsonSerializer.Deserialize(File.ReadAllText(checkpointFile.FullName),
                AntigravitySessionJson.Default.SavedAntigravitySession);
            if (saved is not { Key.Length: > 0, Checkpoint: { ConversationId.Length: > 0, HistoryCount: > 0,
                    Fingerprint.Length: 64, HistoryHash.Length: 64 } })
                return null;
            return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}

internal sealed record SavedAntigravitySession(string Key, DateTimeOffset SavedAt, AntigravityCheckpoint Checkpoint);

[JsonSerializable(typeof(SavedAntigravitySession))]
internal sealed partial class AntigravitySessionJson : JsonSerializerContext;
