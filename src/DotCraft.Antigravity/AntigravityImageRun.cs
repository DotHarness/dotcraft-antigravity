using System.Text;
using System.Text.Json;
using DotCraft.Agents;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.V1;

namespace DotCraft.Antigravity;

internal sealed class AntigravityImageRun(
    AntigravitySettings settings,
    string root,
    AntigravityProfile profile,
    AntigravityLimits limits,
    TimeProvider clock) : IAcpClientHandler
{
    public const string AgentName = "dotcraft-imagegen";
    public const int MaxReferences = 3;
    private const string ToolName = "generate_image";
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly HashSet<string> ImageExtensions = new([".jpg", ".jpeg", ".png", ".webp"], StringComparer.OrdinalIgnoreCase);

    private readonly object _state = new();
    private readonly Dictionary<ToolCallId, AntigravityAcpToolPolicy.ToolDetails> _tools = [];
    private readonly StringBuilder _reply = new();
    private readonly CancellationTokenSource _violated = new();
    private HashSet<string> _references = new(PathComparer);
    private string _work = "";
    private string? _sessionId;
    private string? _violation;
    private bool _started;
    private bool _generated;

    private static string AgentMarkdown => $"""
        ---
        name: {AgentName}
        description: DotCraft image generation
        mainAgent: true
        subagent: false
        excludeDefaultComponents: true
        inheritCustomizations: false
        tools: [{ToolName}]
        ---

        # DotCraft image generation

        The user's message is an image request. Call `{ToolName}` exactly once with the request as `Prompt`. When the message lists reference images, pass exactly those paths as `ImagePaths`. Do not call other tools, ask questions, or describe the result.
        """;

    public async Task<byte[]> RunAsync(ProviderImageRequest request, CancellationToken ct)
    {
        var exe = await profile.RequireExecutableAsync(ct);
        await profile.PrepareAsync(ct);
        await using var directory = PrivateDirectory.CreateRun(root);
        _work = directory.EnsureSubdirectory("work");
        await directory.WriteAsync(Path.Combine("work", ".agents", "agents", AgentName, "agent.md"), AgentMarkdown, ct);
        var references = await WriteReferencesAsync(directory, request.ReferenceImageUrls, ct);
        _references = new HashSet<string>(references, PathComparer);

        var log = Path.Combine(directory.Path, "cli.log");
        await using var process = new AntigravityProcess(exe, _work,
            profile.AcpArguments("--process-per-session", "--log-file", log, "--agent", AgentName),
            profile.BuildEnvironment(), pidFileDirectory: directory.Path);
        await using var client = new AcpV1Client(
            new AntigravityAcpTransport(process.Output, process.Input.BaseStream),
            this,
            options: new AcpConnectionOptions { OrderHandlerAdmission = true });
        var session = new AntigravityAcpSession(client);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _violated.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.RequestTimeoutSeconds));
        PromptResponse reply;
        try
        {
            await session.OpenAsync(_work, [], null, deadline.Token).WaitAsync(deadline.Token);
            lock (_state) _sessionId = session.Id;
            reply = await WaitForReplyAsync(
                session.PromptAsync([ContentBlock.FromText(BuildPrompt(request.Prompt, references))], deadline.Token),
                log, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Violation() ?? new TimeoutException(
                $"Antigravity.Timeout: The CLI did not create an image in {settings.RequestTimeoutSeconds}s.");
        }
        catch (Exception ex) when (ex is IOException or AcpRpcException or JsonException or InvalidDataException)
        {
            throw Violation() ?? (Started
                ? new ProviderImageException($"Antigravity could not create the image: {ex.Message}", null)
                : limits.ClassifyAndRecordError(ex.Message, process.StderrTail));
        }
        finally
        {
            await CloseAsync(process);
        }

        if (Violation() is { } violation)
            throw violation;
        if (reply.StopReason != StopReason.EndTurn)
            throw new ProviderImageException($"Antigravity stopped before creating an image ({reply.StopReason.Value}).", null);

        string text;
        bool generated;
        lock (_state) (text, generated) = (_reply.ToString().Trim(), _generated);
        var image = generated ? FindImage(session.Id) : null;
        if (image is null)
            throw new ProviderImageException(text.Length > 0 ? $"Antigravity did not create an image: {text}" : "Antigravity did not create an image.", null);
        return await File.ReadAllBytesAsync(image.FullName, ct);
    }

    private async Task<PromptResponse> WaitForReplyAsync(Task<PromptResponse> reply, string log, CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        while (!reply.IsCompleted)
        {
            try { await reply.WaitAsync(TimeSpan.FromMilliseconds(300), clock, ct); }
            catch (TimeoutException) { }
            if (!reply.IsCompleted && !Started && clock.GetElapsedTime(started) >= TimeSpan.FromSeconds(1)
                && AntigravityLimits.CheckEarlyQuotaLog(log, 0) is { } quota)
                throw limits.ClassifyAndRecordError(quota);
        }
        return await reply;
    }

    private static async Task CloseAsync(AntigravityProcess process)
    {
        if (process.HasExited) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            process.Input.Close();
            await process.ExitAsync(deadline.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { }
    }

    private FileInfo? FindImage(string sessionId)
    {
        var brain = new DirectoryInfo(Path.Combine(profile.CliDirectory, "brain", sessionId));
        if (!brain.Exists || brain.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return null;
        return brain.EnumerateFiles()
            .Where(file => ImageExtensions.Contains(file.Extension) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .MaxBy(file => file.LastWriteTimeUtc);
    }

    private static string BuildPrompt(string prompt, IReadOnlyList<string> references) => references.Count == 0
        ? prompt
        : $"{prompt}\n\nReference images:\n{string.Join('\n', references.Select(path => "- " + path))}";

    private static async Task<string[]> WriteReferencesAsync(PrivateDirectory directory, IReadOnlyList<string> urls, CancellationToken ct)
    {
        var folder = directory.EnsureSubdirectory("work", "references");
        var paths = new string[urls.Count];
        for (var i = 0; i < urls.Count; i++)
        {
            var (extension, data) = DecodeDataUrl(urls[i]) ?? throw new ProviderImageException(
                "Antigravity accepts reference images only as PNG, JPEG or WebP data URLs.", null);
            paths[i] = Path.Combine(folder, $"reference-{i + 1}{extension}");
            await File.WriteAllBytesAsync(paths[i], data, ct);
        }
        return paths;
    }

    private static (string Extension, byte[] Data)? DecodeDataUrl(string url)
    {
        const string marker = ";base64,";
        var separator = url.IndexOf(marker, StringComparison.Ordinal);
        if (!url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || separator < 0)
            return null;
        var extension = url[5..separator].ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            _ => null
        };
        if (extension is null)
            return null;
        try { return (extension, Convert.FromBase64String(url[(separator + marker.Length)..])); }
        catch (FormatException) { return null; }
    }

    private bool Started
    {
        get { lock (_state) return _started; }
    }

    private Exception? Violation()
    {
        lock (_state) return _violation is null ? null : new ProviderImageException(_violation, null);
    }

    private void Violate(string message)
    {
        _violation ??= message;
        _violated.Cancel();
    }

    ValueTask<RequestPermissionResponse> IAcpClientHandler.SessionRequestPermissionAsync(
        RequestPermissionRequest parameters, CancellationToken ct)
    {
        var allowed = false;
        lock (_state)
        {
            if (_violation is null && parameters.SessionId.Value == _sessionId)
                allowed = Track(parameters.ToolCall.ToolCallId, AntigravityAcpToolPolicy.ToolDetails.From(parameters.ToolCall), false)
                    && _violation is null;
        }
        var selected = parameters.Options.FirstOrDefault(option =>
            option.Kind == (allowed ? PermissionOptionKind.AllowOnce : PermissionOptionKind.RejectOnce));
        return ValueTask.FromResult(new RequestPermissionResponse
        {
            Outcome = selected is not null
                ? RequestPermissionOutcome.FromSelected(selected.OptionId)
                : RequestPermissionOutcome.FromCancelled()
        });
    }

    ValueTask IAcpClientHandler.SessionUpdateAsync(SessionNotification parameters, CancellationToken ct)
    {
        lock (_state)
        {
            if (_violation is not null || _sessionId is not null && parameters.SessionId.Value != _sessionId)
                return ValueTask.CompletedTask;
            switch (parameters.Update)
            {
                case SessionUpdate.ToolCall { Value: var tool }:
                    Track(tool.ToolCallId, AntigravityAcpToolPolicy.ToolDetails.From(tool),
                        tool.Status.GetValueOrDefault() == ToolCallStatus.Completed);
                    break;
                case SessionUpdate.ToolCallUpdate { Value: var tool }:
                    Track(tool.ToolCallId, AntigravityAcpToolPolicy.ToolDetails.From(tool),
                        tool.Status.GetValueOrDefault() == ToolCallStatus.Completed);
                    break;
                case SessionUpdate.AgentMessageChunk { Value.Content: ContentBlock.Text { Value.Text: { Length: > 0 } text } }:
                    _reply.Append(text);
                    break;
            }
        }
        return ValueTask.CompletedTask;
    }

    private bool Track(ToolCallId id, AntigravityAcpToolPolicy.ToolDetails update, bool completed)
    {
        var details = _tools.GetValueOrDefault(id).Merge(update);
        _tools[id] = details;
        if (details.EffectiveName is not { } name)
            return false;
        if (name != ToolName)
        {
            Violate($"Antigravity tried to use the {name} tool while creating an image.");
            return false;
        }
        if (!ImagePaths(details).All(path => path.Length > 0 && _references.Contains(Path.GetFullPath(path, _work))))
        {
            Violate("Antigravity tried to read a file that is not one of the reference images.");
            return false;
        }
        _started = true;
        _generated |= completed;
        return true;
    }

    private static IEnumerable<string> ImagePaths(AntigravityAcpToolPolicy.ToolDetails details)
    {
        foreach (var input in new[] { details.RawInput, details.Args })
        {
            if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("ImagePaths", out var paths))
                continue;
            if (paths.ValueKind != JsonValueKind.Array)
            {
                if (paths.ValueKind != JsonValueKind.Null)
                    yield return "";
                continue;
            }
            foreach (var path in paths.EnumerateArray())
                yield return path.ValueKind == JsonValueKind.String ? path.GetString()! : "";
        }
    }
}
