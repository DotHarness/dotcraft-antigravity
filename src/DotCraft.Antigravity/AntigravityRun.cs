using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using DotCraft.Agents;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.V1;
using Microsoft.Extensions.AI;
using TextContent = Microsoft.Extensions.AI.TextContent;

namespace DotCraft.Antigravity;

internal sealed class AntigravityRun : IAsyncDisposable, IAcpClientHandler
{
    public static readonly TimeSpan DefaultToolBatchWindow = TimeSpan.FromMilliseconds(35);

    private readonly AntigravitySettings _settings;
    private readonly AntigravityLimits _limits;
    private readonly AntigravityProfile _profile;
    private readonly string _logPath;
    private readonly string? _resumeId;
    private readonly TimeSpan _toolBatchWindow;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stopping;
    private readonly string _sessionFingerprint;
    private readonly AntigravityTools _declaredTools;
    private readonly object _state = new();

    private PrivateDirectory? _directory;
    private AntigravityMcpServer? _mcp;
    private AntigravityProcess? _process;
    private AcpV1Client? _client;
    private AntigravityAcpSession? _session;
    private AntigravityRequest _request;
    private ProviderConversationIdentity? _identity;
    private Channel<ChatResponseUpdate> _output = NewChannel();
    private string _messageId = NewMessageId();
    private readonly List<AIContent> _turnContents = [];
    private readonly List<FunctionCallContent> _stagedCalls = [];
    private FunctionCallContent[] _awaitingCalls = [];
    private JsonArray? _expected;
    private AntigravityCheckpoint? _interrupted;
    private AntigravityCheckpoint? _lastFinishedInput;
    private Exception? _failure;
    private PromptTurn? _turn;
    private Timer? _toolTimer;
    private CancellationTokenSource? _watchdog;
    private int _busy = 1;
    private int _disposed;

    public DateTimeOffset LastUsed { get; private set; }
    public bool IsBusy => Volatile.Read(ref _busy) != 0;
    public Exception? Failure => Volatile.Read(ref _failure);
    public bool HasDispatchedPrompt { get; private set; }
    public bool IsOpen => _session?.IsOpen == true;
    public bool IsWaiting => Failure is null && IsOpen && (_expected is not null || _interrupted is not null);
    public bool AwaitingTools => _awaitingCalls.Length > 0;
    public ChannelReader<ChatResponseUpdate> Output => _output.Reader;
    public ProviderConversationIdentity? Identity => _identity;

    public AntigravityRun(
        AntigravitySettings settings, string root, AntigravityLimits limits, AntigravityRequest request, AntigravityTools declaredTools,
        CancellationToken stopping, ProviderConversationIdentity? identity, TimeProvider clock, AntigravityProfile profile,
        PrivateDirectory? existingDirectory = null, AntigravityCheckpoint? checkpoint = null, TimeSpan? toolBatchWindow = null)
    {
        _settings = settings;
        _limits = limits;
        _request = request;
        _declaredTools = declaredTools;
        _sessionFingerprint = checkpoint?.Fingerprint ?? request.FingerprintFor(declaredTools);
        _identity = identity;
        _clock = clock;
        _resumeId = checkpoint?.ConversationId;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _directory = existingDirectory ?? PrivateDirectory.CreateRun(root);
        _profile = profile;
        _logPath = Path.Combine(_directory.Path, $"cli-{Guid.NewGuid():N}.log");
        _toolBatchWindow = toolBatchWindow ?? DefaultToolBatchWindow;
    }

    public async Task StartAsync(AIContent[]? input, CancellationToken ct)
    {
        var directory = _directory!;
        var exe = await _profile.RequireExecutableAsync(ct);

        input ??= _request.BuildColdInput();
        await _profile.PrepareAsync(ct);
        var work = directory.EnsureSubdirectory("work");
        var relayPath = Path.Combine("work", ".agents", "agents", AntigravityRequest.RelayAgentName, "agent.md");
        await directory.WriteAsync(relayPath, _request.BuildRelayMarkdown(_declaredTools), ct);

        if (_declaredTools.Count > 0)
        {
            _mcp = new(_declaredTools, OnToolCall, _stopping.Token);
            _mcp.SetActiveTools(_request.Tools);
            await _mcp.StartAsync(ct);
        }

        var args = _profile.AcpArguments("--process-per-session", "--log-file", _logPath, "--agent", AntigravityRequest.RelayAgentName);
        _process = new(exe, work, args, _profile.BuildEnvironment(), pidFileDirectory: directory.Path);
        _client = new AcpV1Client(
            new AntigravityAcpTransport(_process.Output, _process.Input.BaseStream),
            this,
            options: new AcpConnectionOptions
            {
                OrderHandlerAdmission = true,
                NotificationError = OnNotificationError
            });
        _session = new(_client);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(_settings.RequestTimeoutSeconds));
        try
        {
            await _session.OpenAsync(work, AntigravityAcpSession.McpServers(_mcp), _resumeId, deadline.Token)
                .WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Antigravity.Timeout: The CLI did not open the ACP session.");
        }
        catch (Exception ex) when (ex is (IOException or AcpRpcException or JsonException) and not AntigravityResumeUnavailableException)
        {
            throw Classify(ex);
        }

        var blocks = _session.EncodePrompt(input);
        await SelectModelAsync(_request, ct);
        lock (_state) StartPromptLocked(blocks);
    }

    public async Task<ResumeOutcome> TryResumeAsync(AntigravityRequest request, ProviderConversationIdentity? identity, CancellationToken ct)
    {
        JsonNode?[]? added;
        AntigravityCheckpoint? interrupted;
        PromptTurn? pending;
        AntigravityRequest previous;
        FunctionCallContent[] calls;
        lock (_state)
        {
            ThrowIfFailedLocked();
            if (!IsWaiting)
                return ResumeOutcome.Incompatible;
            pending = AwaitingTools ? _turn : null;
            previous = _request;
            if (previous.RelayFingerprint != request.RelayFingerprint)
                return ResumeOutcome.Incompatible;
            interrupted = _interrupted;
            added = _expected is null ? null : request.After(_expected);
            calls = _awaitingCalls;
        }

        if (pending is not null)
        {
            var callIds = calls.Select(call => call.CallId).ToArray();
            if (_identity?.TurnId != identity?.TurnId || added is null
                || added.Length < callIds.Length
                || !added.Take(callIds.Length).All(n => n?["role"]?.GetValue<string>() == "tool" && n["content"]?["CallId"] is not null))
                return ResumeOutcome.Incompatible;

            ContentBlock[]? guidance = null;
            if (added.Length > callIds.Length)
            {
                if (request.BuildIncrementalUserInput(added.AsSpan(callIds.Length)) is not { } steer)
                    return ResumeOutcome.Incompatible;
                guidance = _session!.EncodePrompt(steer);
            }

            var results = request.Messages.Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents)
                .OfType<FunctionResultContent>().TakeLast(callIds.Length).ToArray();
            if (results.Length != callIds.Length || !callIds.ToHashSet(StringComparer.Ordinal).SetEquals(results.Select(r => r.CallId)))
                return ResumeOutcome.Incompatible;

            FunctionResultContent? completedSearch = null;
            var discoveries = request.Tools.AdditionsTo(previous.Tools);
            if (discoveries is null) return ResumeOutcome.Incompatible;
            if (discoveries.Length > 0)
            {
                completedSearch = results.FirstOrDefault(result => result.Exception is null && calls.Any(call =>
                    call.CallId == result.CallId && call.Name == AntigravityDeferredTools.SearchName));
                if (completedSearch is null) return ResumeOutcome.Incompatible;
            }

            Task<PromptResponse>? superseded = null;
            lock (_state)
            {
                ThrowIfFailedLocked();
                if (!IsWaiting || _turn != pending) return ResumeOutcome.Incompatible;
                BeginSampleLocked(request, identity);
                StartWatchdogLocked();
                if (guidance is not null)
                {
                    superseded = pending.Reply;
                    SendPromptLocked(pending, guidance);
                }
            }

            if (superseded is not null)
            {
                var reply = await superseded.WaitAsync(TimeSpan.FromSeconds(_settings.RequestTimeoutSeconds), ct);
                if (reply.StopReason != StopReason.EndTurn)
                    throw new InvalidDataException("Antigravity.SteerNotDelivered: The CLI did not hand over the active prompt.");
                lock (_state) WriteUsageLocked(pending, reply);
            }
            foreach (var result in results)
                _mcp!.Complete(result.CallId, result.Result, result.Exception is not null,
                    ReferenceEquals(result, completedSearch) ? discoveries : null);
            return ResumeOutcome.Resumed;
        }

        var active = request.Tools.AdditionsTo(_declaredTools);
        if (active is null || active.Any(tool => _mcp?.DiscoveredTools.Contains(tool.Name) != true))
            return ResumeOutcome.Incompatible;

        var next = interrupted is not null
            ? request.BuildResumeInput(interrupted)
            : added is not null ? request.BuildIncrementalUserInput(added) : null;
        if (next is null) return ResumeOutcome.Incompatible;

        var blocks = _session!.EncodePrompt(next);
        await SelectModelAsync(request, ct);
        lock (_state)
        {
            ThrowIfFailedLocked();
            if (!IsWaiting) return ResumeOutcome.Incompatible;
            File.Delete(Path.Combine(_directory!.Path, AntigravitySessions.CheckpointFile));
            BeginSampleLocked(request, identity);
            StartPromptLocked(blocks);
        }
        return ResumeOutcome.Resumed;
    }

    private async Task SelectModelAsync(AntigravityRequest request, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(_settings.RequestTimeoutSeconds));
        try
        {
            await _session!.SelectModelAsync(request, deadline.Token).WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Antigravity.Timeout: The CLI did not confirm the model configuration.");
        }
    }

    public async Task<bool> CancelTurnAsync(TimeSpan timeout)
    {
        PromptTurn? turn;
        Task<PromptResponse>? reply;
        lock (_state)
        {
            if (_failure is not null) return false;
            turn = _turn;
            if (turn is null)
            {
                if (IsBusy && _lastFinishedInput is not null)
                {
                    _interrupted = _lastFinishedInput;
                    _expected = null;
                }
                return _session?.IsOpen == true;
            }
            turn.Stopping = true;
            reply = turn.Reply;
            StopTimersLocked();
        }

        if (reply is not null)
        {
            using var deadline = new CancellationTokenSource(timeout);
            try
            {
                if (!reply.IsCompleted)
                    await _session!.CancelAsync(deadline.Token).WaitAsync(deadline.Token);
                var result = await reply.WaitAsync(deadline.Token);
                if (result.StopReason != StopReason.Cancelled
                    && result.StopReason != StopReason.EndTurn
                    && result.StopReason != StopReason.MaxTokens
                    && result.StopReason != StopReason.Refusal)
                    return false;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or InvalidOperationException or AcpRpcException or JsonException)
            {
                return false;
            }
        }

        lock (_state)
        {
            if (_failure is not null) return false;
            _interrupted = CaptureInterruptedLocked(turn) ?? _interrupted;
            _turn = null;
            _expected = null;
            _awaitingCalls = [];
            _stagedCalls.Clear();
            _output.Writer.TryComplete();
        }
        _mcp?.CancelPending();
        return _session?.IsOpen == true;
    }

    public void Release(DateTimeOffset now)
    {
        LastUsed = now;
        Volatile.Write(ref _busy, 0);
    }

    public AntigravityCheckpoint? GetCheckpoint()
    {
        lock (_state)
        {
            if (_turn is not null) return null;
            if (_interrupted is not null) return _interrupted;
            return _expected is { } history && _session?.Id is { Length: > 0 } id
                ? AntigravityCheckpoint.Capture(id, _sessionFingerprint, history, _mcp?.DiscoveredTools)
                : null;
        }
    }

    public Task WriteCompletedCheckpointAsync(AntigravitySessions sessions, string key) =>
        GetCheckpoint() is { SubmittedMessageCount: null } checkpoint
            ? sessions.WriteCheckpointAsync(key, _directory!, checkpoint)
            : Task.CompletedTask;

    public AntigravityCheckpoint? GetInterruptedCheckpoint()
    {
        lock (_state)
        {
            if (_failure is not null) return _interrupted;
            return _turn is { } turn ? CaptureInterruptedLocked(turn) ?? _interrupted
                : IsBusy ? _lastFinishedInput ?? GetCheckpoint() : GetCheckpoint();
        }
    }

    public AntigravityCheckpoint? GetFailureCheckpoint(Exception error)
    {
        lock (_state)
        {
            if (!CanResumeAfter(error)) return null;
            FailLocked(error);
            return GetCheckpoint();
        }
    }

    public static bool CanResumeAfter(Exception error) => error is not (UnauthorizedToolCompletedException or AntigravityResumeUnavailableException)
        and not ProviderFailureException { Failure.Kind: ProviderFailureKind.Unauthorized };

    private AntigravityCheckpoint? CaptureInterruptedLocked(PromptTurn turn) =>
        turn.Accepted && _session?.Id is { Length: > 0 } id
            ? AntigravityCheckpoint.Capture(id, _sessionFingerprint, turn.Submitted.History, _mcp?.DiscoveredTools,
                submittedMessageCount: turn.Submitted.Messages.Length)
            : null;

    public async Task<PrivateDirectory?> DetachDirectoryForShelfAsync()
    {
        var directory = Interlocked.Exchange(ref _directory, null);
        await DisposeAsync();
        return directory;
    }

    private void BeginSampleLocked(AntigravityRequest request, ProviderConversationIdentity? identity)
    {
        Volatile.Write(ref _busy, 1);
        _mcp?.SetActiveTools(request.Tools);
        _request = request;
        _identity = identity;
        _expected = null;
        _awaitingCalls = [];
        _stagedCalls.Clear();
        _turnContents.Clear();
        _messageId = NewMessageId();
        _output = NewChannel();
    }

    private void StartPromptLocked(ContentBlock[] blocks)
    {
        _turn = new(_request, new(_profile.CliDirectory, _session!.Id));
        StartWatchdogLocked();
        SendPromptLocked(_turn, blocks);
    }

    private void SendPromptLocked(PromptTurn turn, ContentBlock[] blocks)
    {
        HasDispatchedPrompt = true;
        var reply = _session!.PromptAsync(blocks, _stopping.Token);
        turn.Reply = reply;
        _ = ObservePromptAsync(turn, reply);
    }

    private async Task ObservePromptAsync(PromptTurn turn, Task<PromptResponse> reply)
    {
        try
        {
            var result = await reply;
            lock (_state)
            {
                if (turn != _turn || reply != turn.Reply || turn.Stopping) return;
                StopTimersLocked();
                WriteUsageLocked(turn, result);
                var reason = result.StopReason;
                if (reason == StopReason.EndTurn && turn.BlockedNativeTools.Count > 0)
                {
                    var blocked = turn.BlockedNativeTools;
                    var summary = blocked.Count == 1
                        ? $"The built-in tool '{blocked[0]}' is disabled"
                        : $"The built-in tools {string.Join(", ", blocked.Select(name => $"'{name}'"))} are disabled";
                    blocked.Clear();
                    StartWatchdogLocked();
                    SendPromptLocked(turn, [ContentBlock.FromText(
                        $"{summary} by the DotCraft relay (this is not a user denial of the task or target). " +
                        "Continue using only the declared dotcraft MCP tools, or answer directly if no tool is needed.")]);
                    return;
                }
                var finish = reason == StopReason.EndTurn || reason == StopReason.Refusal
                    ? ChatFinishReason.Stop
                    : reason == StopReason.MaxTokens || reason == StopReason.MaxTurnRequests
                        ? ChatFinishReason.Length
                        : throw new InvalidDataException($"Antigravity.AcpPromptFailed: Unexpected stop reason '{reason.Value}'.");
                if (!turn.SawText && !turn.SawTools && reason == StopReason.EndTurn)
                    throw new InvalidDataException("Antigravity.EmptyResponse: The CLI finished without a response.");
                _expected = SnapshotWithAssistant(_turnContents);
                turn.Accepted = true;
                _lastFinishedInput = CaptureInterruptedLocked(turn);
                _interrupted = null;
                _turn = null;
                _output.Writer.TryWrite(Update([], finish));
                _output.Writer.TryComplete();
            }
        }
        catch (Exception ex)
        {
            lock (_state)
                if (turn == _turn && reply == turn.Reply && !turn.Stopping)
                    FailLocked(Classify(ex));
        }
    }

    private void WriteUsageLocked(PromptTurn turn, PromptResponse result)
    {
        if (turn.Usage.ReadResult(result) is { } usage)
            _output.Writer.TryWrite(Update([usage]));
    }

    ValueTask<RequestPermissionResponse> IAcpClientHandler.SessionRequestPermissionAsync(
        RequestPermissionRequest parameters, CancellationToken ct)
    {
        var selected = parameters.Options.FirstOrDefault(option => option.Kind == PermissionOptionKind.RejectOnce);
        lock (_state)
        {
            if (_turn is { Stopping: false } turn && parameters.SessionId.Value == _session?.Id)
            {
                var id = parameters.ToolCall.ToolCallId;
                var previous = turn.ToolCalls.GetValueOrDefault(id);
                var details = previous.Details.Merge(AntigravityAcpToolPolicy.ToolDetails.From(parameters.ToolCall));
                if (!previous.PermissionDenied && CheckTool(details) == AntigravityAcpToolPolicy.Decision.Allowed)
                    selected = parameters.Options.FirstOrDefault(option => option.Kind == PermissionOptionKind.AllowOnce) ?? selected;

                bool rejected = selected?.Kind != PermissionOptionKind.AllowOnce;
                turn.ToolCalls[id] = (details, rejected);
                if (rejected)
                    turn.RecordBlockedNativeTool(details.EffectiveName ?? "unknown");
            }
        }

        return ValueTask.FromResult(new RequestPermissionResponse
        {
            Outcome = selected is not null
                ? RequestPermissionOutcome.FromSelected(selected.OptionId)
                : RequestPermissionOutcome.FromCancelled()
        });
    }

    ValueTask IAcpClientHandler.SessionUpdateAsync(SessionNotification parameters, CancellationToken ct)
    {
        if (parameters.SessionId.Value != _session?.Id)
            return ValueTask.CompletedTask;
        lock (_state)
        {
            if (_turn is not { } turn) return ValueTask.CompletedTask;
            var update = parameters.Update;
            if (update is SessionUpdate.UserMessageChunk or SessionUpdate.AgentMessageChunk
                or SessionUpdate.AgentThoughtChunk or SessionUpdate.ToolCall)
                turn.Accepted = true;
            if (turn.Stopping) return ValueTask.CompletedTask;

            switch (update)
            {
                case SessionUpdate.UsageUpdate usageUpdate:
                    if (usageUpdate.Value.Used is > 0 and <= long.MaxValue)
                    {
                        var usage = new UsageContent(new UsageDetails());
                        ProviderContextUsage.Attach(usage, new((long)usageUpdate.Value.Used));
                        _output.Writer.TryWrite(Update([usage]));
                    }
                    return ValueTask.CompletedTask;

                case SessionUpdate.ToolCall { Value: var tool }:
                    HandleToolUpdateLocked(turn, tool.ToolCallId, AntigravityAcpToolPolicy.ToolDetails.From(tool),
                        tool.Status.GetValueOrDefault() == ToolCallStatus.Completed);
                    return ValueTask.CompletedTask;

                case SessionUpdate.ToolCallUpdate { Value: var tool }:
                    HandleToolUpdateLocked(turn, tool.ToolCallId, AntigravityAcpToolPolicy.ToolDetails.From(tool),
                        tool.Status.GetValueOrDefault() == ToolCallStatus.Completed);
                    return ValueTask.CompletedTask;

                case SessionUpdate.AgentMessageChunk { Value.Content: ContentBlock.Text { Value.Text: { Length: > 0 } text } }:
                    StopWatchdogLocked();
                    turn.BlockedNativeTools.Clear();
                    var message = new TextContent(text);
                    turn.SawText = true;
                    _turnContents.Add(message);
                    _output.Writer.TryWrite(Update([message]));
                    return ValueTask.CompletedTask;

                case SessionUpdate.AgentThoughtChunk { Value.Content: ContentBlock.Text { Value.Text: { Length: > 0 } thought } }:
                    StopWatchdogLocked();
                    _output.Writer.TryWrite(Update([new TextReasoningContent(thought)]));
                    return ValueTask.CompletedTask;
            }
        }
        return ValueTask.CompletedTask;
    }

    private AntigravityAcpToolPolicy.Decision CheckTool(AntigravityAcpToolPolicy.ToolDetails details) =>
        AntigravityAcpToolPolicy.Check(details, IsDeclaredTool);

    private bool IsDeclaredTool(string name) => _mcp?.IsDeclaredTool(name) == true;

    private void HandleToolUpdateLocked(PromptTurn turn, ToolCallId id, AntigravityAcpToolPolicy.ToolDetails update, bool completed)
    {
        var previous = turn.ToolCalls.GetValueOrDefault(id);
        var details = previous.Details.Merge(update);
        turn.ToolCalls[id] = (details, previous.PermissionDenied);
        var name = details.EffectiveName;

        var decision = CheckTool(details);
        if (!previous.PermissionDenied)
        {
            if (decision == AntigravityAcpToolPolicy.Decision.Allowed)
                StopWatchdogLocked();
            if (decision != AntigravityAcpToolPolicy.Decision.Forbidden)
                return;
        }

        if (completed)
            FailLocked(new UnauthorizedToolCompletedException(
                $"Antigravity.UnauthorizedToolCompleted: The CLI reported completion of an unauthorized tool ({name ?? "unknown"})."));
        else
            turn.RecordBlockedNativeTool(name ?? "unknown");
    }

    private void OnNotificationError(Exception error)
    {
        lock (_state)
            if (_turn is { Stopping: false })
                FailLocked(Classify(error));
    }

    private void OnToolCall(FunctionCallContent call)
    {
        lock (_state)
        {
            if (_turn is not { Stopping: false } turn || _stopping.IsCancellationRequested) return;
            turn.Accepted = true;
            turn.SawTools = true;
            turn.BlockedNativeTools.Clear();
            StopWatchdogLocked();
            _stagedCalls.Add(call);
            _toolTimer?.Dispose();
            _toolTimer = new Timer(_ => FlushTools(), null, _toolBatchWindow, Timeout.InfiniteTimeSpan);
        }
    }

    private void FlushTools()
    {
        lock (_state)
        {
            _toolTimer?.Dispose();
            _toolTimer = null;
            if (_turn is not { Stopping: false } turn || _stagedCalls.Count == 0 || _expected is not null) return;
            var calls = _stagedCalls.ToArray();
            _stagedCalls.Clear();
            _awaitingCalls = calls;
            _expected = SnapshotWithAssistant(_turnContents.Concat(calls));
            if (turn.Usage.ReadToolBoundary() is { } usage)
                _output.Writer.TryWrite(Update([usage]));
            _output.Writer.TryWrite(Update(calls.Cast<AIContent>().ToList(), ChatFinishReason.ToolCalls));
            _output.Writer.TryComplete();
        }
    }

    private JsonArray SnapshotWithAssistant(IEnumerable<AIContent> content) =>
        AntigravityRequest.Snapshot(_request.Messages.Append(new ChatMessage(ChatRole.Assistant, content.ToList())));

    private ChatResponseUpdate Update(IList<AIContent> contents, ChatFinishReason? finish = null) =>
        new(ChatRole.Assistant, contents)
        {
            ResponseId = _session?.Id,
            MessageId = _messageId,
            ModelId = _session?.ModelId,
            FinishReason = finish
        };

    private static string NewMessageId() => $"agy_msg_{Guid.NewGuid():N}";

    private void StartWatchdogLocked()
    {
        StopWatchdogLocked();
        _watchdog = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        var logStart = 0L;
        try
        {
            var log = new FileInfo(_logPath);
            if (log.Exists) logStart = log.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _ = WatchAsync(logStart, _watchdog.Token);
    }

    private async Task WatchAsync(long logStart, CancellationToken ct)
    {
        var started = _clock.GetTimestamp();
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300), _clock);
            while (await timer.WaitForNextTickAsync(ct))
            {
                var elapsed = _clock.GetElapsedTime(started);
                var quota = elapsed >= TimeSpan.FromSeconds(1) ? AntigravityLimits.CheckEarlyQuotaLog(_logPath, logStart) : null;
                if (quota is null && elapsed < TimeSpan.FromSeconds(_settings.RequestTimeoutSeconds)) continue;
                lock (_state)
                    if (!ct.IsCancellationRequested)
                        FailLocked(quota is not null ? _limits.ClassifyAndRecordError(quota)
                            : new TimeoutException($"Antigravity.Timeout: The CLI produced no model output or tool activity in {_settings.RequestTimeoutSeconds}s."));
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void StopWatchdogLocked()
    {
        var watchdog = _watchdog;
        _watchdog = null;
        watchdog?.Cancel();
        watchdog?.Dispose();
    }

    private void StopTimersLocked()
    {
        StopWatchdogLocked();
        _toolTimer?.Dispose();
        _toolTimer = null;
    }

    private void FailLocked(Exception error)
    {
        if (_turn is not { } turn) return;
        StopTimersLocked();
        _interrupted = CanResumeAfter(error) ? CaptureInterruptedLocked(turn) : null;
        _expected = null;
        _turn = null;
        _awaitingCalls = [];
        _stagedCalls.Clear();
        Volatile.Write(ref _failure, error);
        _output.Writer.TryComplete(error);
    }

    private void ThrowIfFailedLocked()
    {
        if (_failure is null && _turn is { Stopping: false } && !IsOpen)
            FailLocked(Classify(new IOException("The Antigravity ACP connection closed.")));
        if (_failure is { } error)
            ExceptionDispatchInfo.Throw(error);
    }

    private Exception Classify(Exception error) => error is UnauthorizedToolCompletedException or OperationCanceledException or ProviderFailureException
        ? error : _limits.ClassifyAndRecordError(error.Message, _process?.StderrTail);

    private static Channel<ChatResponseUpdate> NewChannel() => Channel.CreateUnbounded<ChatResponseUpdate>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        bool idle;
        lock (_state)
        {
            StopTimersLocked();
            idle = _turn is null;
        }
        if (idle && _process is { HasExited: false } process)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                process.Input.Close();
                await process.ExitAsync(deadline.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { }
        }

        if (_process is not null) await _process.DisposeAsync();
        if (_client is not null) await _client.DisposeAsync();
        try { File.Delete(_logPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        await _stopping.CancelAsync();
        if (_mcp is not null) await _mcp.DisposeAsync();
        var directory = Interlocked.Exchange(ref _directory, null);
        if (directory is not null) await directory.DisposeAsync();
        _stopping.Dispose();
    }

    private sealed class PromptTurn(AntigravityRequest submitted, AntigravityAcpUsage usage)
    {
        public AntigravityRequest Submitted { get; } = submitted;
        public AntigravityAcpUsage Usage { get; } = usage;
        public Task<PromptResponse>? Reply { get; set; }
        public List<string> BlockedNativeTools { get; } = [];
        public Dictionary<ToolCallId, (AntigravityAcpToolPolicy.ToolDetails Details, bool PermissionDenied)> ToolCalls { get; } = [];
        public bool Accepted { get; set; }
        public bool SawText { get; set; }
        public bool SawTools { get; set; }
        public bool Stopping { get; set; }

        public void RecordBlockedNativeTool(string name)
        {
            if (!BlockedNativeTools.Contains(name, StringComparer.Ordinal))
                BlockedNativeTools.Add(name);
        }
    }

    internal enum ResumeOutcome { Incompatible, Resumed }
}
