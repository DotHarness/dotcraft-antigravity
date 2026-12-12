using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using DotCraft.Agents;
using DotCraft.Configuration;
using DotCraft.Contributions;
using DotCraft.Sessions;
using Microsoft.Extensions.AI;

namespace DotCraft.Antigravity;

internal sealed class AntigravityBackend : IAsyncDisposable
{
    private const int MaxIdleRuns = 6;
    private static readonly TimeSpan StopConfirmationTimeout = TimeSpan.FromSeconds(3);

    private readonly AntigravitySettings _settings;
    private readonly string _root;
    private readonly AntigravityProfile _profile;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _toolBatchWindow;
    private readonly AntigravityModels _models = new();
    private readonly AntigravityAuthStatusCache _authCache = new();
    private readonly AntigravityLimits _limits;
    private readonly AntigravityUsage _usage;
    private readonly CancellationTokenSource _stopping;
    private readonly EventHandler _processExitHandler;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, AntigravityRun> _runs = new(StringComparer.Ordinal);
    private readonly HashSet<CancellationTokenSource> _images = [];
    private readonly AntigravitySessions _sessions;
    private DateTimeOffset _nextSessionSweep;
    private int _disposed;

    public CancellationToken Stopping => _stopping.Token;

    public ModelBackendDescriptor Descriptor => ModelDescriptor;

    internal static ModelBackendDescriptor ModelDescriptor { get; } = new(
        "antigravity",
        "Antigravity",
        "antigravity",
        new[] { "antigravity" },
        new[] { new ProviderAuthenticationMethod("cli", "Antigravity account", "cli") },
        new ModelProviderCapabilities
        {
            CachedInputUsageReporting = true,
            ExtendedThinking = true,
            ImageGeneration = true,
            MaxImageGenerationReferences = AntigravityImageRun.MaxReferences
        });

    public AntigravityBackend(
        AntigravitySettings settings,
        string root,
        CancellationToken stopping = default,
        TimeProvider? clock = null,
        TimeSpan? toolBatchWindow = null,
        string? profileRoot = null)
    {
        _settings = settings;
        _root = root;
        _profile = new(settings, profileRoot ?? root, root);
        _clock = clock ?? TimeProvider.System;
        _toolBatchWindow = toolBatchWindow ?? AntigravityRun.DefaultToolBatchWindow;
        _limits = new AntigravityLimits(_clock);
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _usage = new AntigravityUsage(root, _profile, _limits, _clock);
        _processExitHandler = static (_, _) => AntigravityProcess.TerminateTrackedProcesses();
        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;

        Directory.CreateDirectory(root);
        _sessions = new AntigravitySessions(root, _clock);
        PrivateDirectory.RetireLegacyTransientDirectories(root, _clock.GetUtcNow());
    }

    public IModelProvider CreateProvider(ModelBackendContext context) => new Provider(this, context.Stopping);

    private async Task CheckReadyAsync(AntigravityAccount account, AntigravityRequest request, CancellationToken ct)
    {
        await account.SyncAccountEpochUnderGateAsync();
        _limits.ThrowIfBlocked();

        var identity = ProviderRequestContextScope.Current?.CurrentIdentity;
        if (identity is not null)
        {
            var key = BuildRunKey(request.Runtime, identity);
            await _gate.WaitAsync(ct);
            try
            {
                if (_runs.TryGetValue(key, out var existing) && existing.IsWaiting && existing.AwaitingTools)
                    return;
            }
            finally
            {
                _gate.Release();
            }
        }

        await RequireSignedInAsync(account, ct);
    }

    private async Task RequireSignedInAsync(AntigravityAccount account, CancellationToken ct)
    {
        var status = await account.GetStatusUnderGateAsync(ct);
        if (!status.IsAuthenticated)
        {
            var code = status.FailureCode;
            var message = status.FailureMessage;
            int? statusCode = code switch
            {
                AntigravityAccount.LoginRequiredCode => 401,
                AntigravityLimits.SuspendedCode => 403,
                _ => null
            };
            throw new ProviderFailureException(
                new ProviderFailure(statusCode is not null ? ProviderFailureKind.Unauthorized : ProviderFailureKind.Other,
                    HttpStatus: statusCode, ProviderErrorCode: code) { Message = message },
                new InvalidOperationException($"{code}: {message}"));
        }
    }

    private static string BuildRunKey(EffectiveModelRuntime runtime, ProviderConversationIdentity identity) =>
        string.Join('\0', runtime.ProviderId, identity.CurrentThreadId, identity.ContextWindowId, identity.RequestKind.ToString());

    private string BuildSessionKey(string runKey) =>
        AntigravityRequest.Hash(string.Join('\0', runKey, _settings.ExecutablePath));

    private async IAsyncEnumerable<ChatResponseUpdate> SampleAsync(
        AntigravityAccount account,
        AntigravityRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var identity = ProviderRequestContextScope.Current?.CurrentIdentity;
        var key = identity is null ? Guid.NewGuid().ToString("N") : BuildRunKey(request.Runtime, identity);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, Stopping);
        var token = linked.Token;

        AntigravityRun run;
        await _profile.AccountGate.WaitAsync(token);
        var runGateHeld = false;
        try
        {
            await CheckReadyAsync(account, request, token);
            await _gate.WaitAsync(token);
            runGateHeld = true;
            _runs.TryGetValue(key, out var prior);
            if (prior?.IsBusy == true)
                throw new InvalidOperationException("Antigravity.ConcurrentSampling: This conversation already has an active sampling request.");

            if (prior?.Failure is { } failure)
            {
                _runs.Remove(key);
                InvalidateAuthenticationIfNeeded(failure);
                await RetireAsync(key, prior, prior.GetCheckpoint());
                if (prior.Identity?.TurnId == identity?.TurnId)
                    ExceptionDispatchInfo.Throw(failure);
                prior = null;
            }
            else if (prior is { IsOpen: false } && prior.GetCheckpoint() is { } checkpoint)
            {
                _runs.Remove(key);
                await RetireAsync(key, prior, checkpoint);
                prior = null;
            }

            var resumed = false;
            if (prior is { AwaitingTools: true } && prior.Identity?.TurnId != identity?.TurnId
                && !await StopOrRetireAsync(key, prior))
                prior = null;
            if (prior is not null)
            {
                AntigravityRun.ResumeOutcome outcome;
                try
                {
                    outcome = await prior.TryResumeAsync(request, identity, token);
                }
                catch (UnsupportedAttachmentException)
                {
                    prior.Release(_clock.GetUtcNow());
                    throw;
                }
                catch (Exception ex)
                {
                    InvalidateAuthenticationIfNeeded(ex);
                    if (token.IsCancellationRequested && identity?.RequestKind == ProviderRequestKind.Turn)
                        await StopOrRetireAsync(key, prior);
                    else
                    {
                        _runs.Remove(key);
                        await RetireAsync(key, prior, prior.GetFailureCheckpoint(ex));
                    }
                    throw;
                }

                if (outcome == AntigravityRun.ResumeOutcome.Resumed)
                {
                    resumed = true;
                }
                else
                {
                    _runs.Remove(key);
                    await RetireAsync(key, prior);
                }
            }

            if (resumed)
                run = prior!;
            else
                run = await StartAsync(key, request, identity, token);
        }
        finally
        {
            if (runGateHeld) _gate.Release();
            _profile.AccountGate.Release();
        }

        var completed = false;
        var toolBoundary = false;
        try
        {
            await foreach (var update in run.Output.ReadAllAsync(token))
            {
                toolBoundary |= update.FinishReason == ChatFinishReason.ToolCalls;
                yield return update;
            }

            token.ThrowIfCancellationRequested();
            completed = true;
            _limits.ClearOnSuccess();
        }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                InvalidateAuthenticationIfNeeded(run.Failure);
                if (token.IsCancellationRequested && identity?.RequestKind == ProviderRequestKind.Turn)
                    await StopOrRetireAsync(key, run);
                else if (completed && identity is not null &&
                    (run.IsWaiting && (run.AwaitingTools || identity.RequestKind == ProviderRequestKind.Turn)
                        || toolBoundary && run.Failure is not null))
                {
                    run.Release(_clock.GetUtcNow());
                    var idle = _runs.Where(pair => !pair.Value.IsBusy && !pair.Value.AwaitingTools)
                        .OrderBy(pair => pair.Value.LastUsed).ToArray();
                    foreach (var (idleKey, idleRun) in idle.Take(Math.Max(0, idle.Length - MaxIdleRuns)))
                    {
                        _runs.Remove(idleKey);
                        await RetireAsync(idleKey, idleRun, idleRun.GetCheckpoint());
                    }
                }
                else
                {
                    if (_runs.TryGetValue(key, out var current) && ReferenceEquals(current, run))
                        _runs.Remove(key);
                    await RetireAsync(key, run, run.Failure is not null && identity?.RequestKind == ProviderRequestKind.Turn
                        ? run.GetCheckpoint() : null);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private async Task<ProviderImageResult> GenerateImageAsync(
        AntigravityAccount account,
        ProviderImageRequest request,
        CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Stopping);
        lock (_images) _images.Add(stop);
        try
        {
            await _profile.AccountGate.WaitAsync(stop.Token);
            try
            {
                await account.SyncAccountEpochUnderGateAsync();
                _limits.ThrowIfBlocked();
                await RequireSignedInAsync(account, stop.Token);
            }
            finally { _profile.AccountGate.Release(); }

            var image = await new AntigravityImageRun(_settings, _root, _profile, _limits, _clock).RunAsync(request, stop.Token);
            _limits.ClearOnSuccess();
            return new ProviderImageResult(image);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderImageException("Antigravity stopped the image request because the account or host changed.", null);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ProviderImageException))
        {
            InvalidateAuthenticationIfNeeded(ex);
            throw new ProviderImageException(ex.Message, null);
        }
        finally
        {
            lock (_images) _images.Remove(stop);
        }
    }

    private void InvalidateAuthenticationIfNeeded(Exception? error)
    {
        if (error is ProviderFailureException { Failure.Kind: ProviderFailureKind.Unauthorized })
        {
            _authCache.Clear();
            _usage.Clear();
        }
    }

    private async Task<AntigravityRun> StartAsync(
        string key,
        AntigravityRequest request,
        ProviderConversationIdentity? identity,
        CancellationToken ct)
    {
        if (identity?.RequestKind == ProviderRequestKind.Turn && await _sessions.TakeAsync(BuildSessionKey(key)) is { } saved)
        {
            var (directory, checkpoint) = saved;
            var attached = false;
            try
            {
                var declared = request.Tools.Without(checkpoint.DiscoveredTools);
                if (request.FingerprintFor(declared) == checkpoint.Fingerprint &&
                    request.BuildResumeInput(checkpoint) is { } input)
                {
                    var resumedRun = new AntigravityRun(
                        _settings,
                        _root,
                        _limits,
                        request,
                        declared,
                        Stopping,
                        identity,
                        _clock,
                        _profile,
                        existingDirectory: directory,
                        checkpoint: checkpoint,
                        toolBatchWindow: _toolBatchWindow);

                    attached = true;
                    return await LaunchAsync(key, resumedRun, input, ct, checkpoint);
                }
            }
            catch (AntigravityResumeUnavailableException) { }
            finally
            {
                if (!attached)
                    await directory.DisposeAsync();
            }
        }

        var coldRun = new AntigravityRun(
            _settings,
            _root,
            _limits,
            request,
            request.Tools,
            Stopping,
            identity,
            _clock,
            _profile,
            toolBatchWindow: _toolBatchWindow);

        return await LaunchAsync(key, coldRun, input: null, ct);
    }

    private async Task<AntigravityRun> LaunchAsync(
        string key,
        AntigravityRun run,
        AIContent[]? input,
        CancellationToken ct,
        AntigravityCheckpoint? priorCheckpoint = null)
    {
        _runs.Add(key, run);
        try
        {
            await run.StartAsync(input, ct);
            return run;
        }
        catch (Exception ex)
        {
            _runs.Remove(key);
            InvalidateAuthenticationIfNeeded(ex);
            var checkpoint = run.HasDispatchedPrompt ? run.GetFailureCheckpoint(ex)
                : AntigravityRun.CanResumeAfter(ex) ? priorCheckpoint : null;
            await RetireAsync(key, run, checkpoint);
            throw;
        }
    }

    public async Task OnTurnEndedAsync(TurnLifecycleContext context, CancellationToken cancellationToken = default)
    {
        if (context.Status is null || Stopping.IsCancellationRequested) return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var (key, run) in _runs.ToArray())
            {
                if (run.Identity is not { } identity ||
                    identity.CurrentThreadId != context.ThreadId || identity.TurnId != context.TurnId)
                    continue;

                if (run.AwaitingTools)
                    await StopOrRetireAsync(key, run);
                else if (context.Status == TurnStatus.Completed && identity.RequestKind == ProviderRequestKind.Turn && !run.IsBusy)
                    await run.WriteCompletedCheckpointAsync(_sessions, BuildSessionKey(key));
            }
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> StopOrRetireAsync(string key, AntigravityRun run)
    {
        if (!Stopping.IsCancellationRequested && await run.CancelTurnAsync(StopConfirmationTimeout))
        {
            run.Release(_clock.GetUtcNow());
            return true;
        }

        if (_runs.TryGetValue(key, out var current) && ReferenceEquals(current, run))
        {
            _runs.Remove(key);
            await RetireAsync(key, run, run.GetInterruptedCheckpoint());
        }
        return false;
    }

    private async Task RetireAsync(string key, AntigravityRun run, AntigravityCheckpoint? checkpoint = null)
    {
        if (checkpoint is not null
            && await run.DetachDirectoryForShelfAsync() is { } directory)
        {
            await _sessions.SaveAsync(BuildSessionKey(key), directory, checkpoint);
            await _sessions.PruneAsync();
        }
        else
        {
            await run.DisposeAsync();
        }
    }

    private async Task RetireIdleAsync(TimeSpan idleFor)
    {
        var now = _clock.GetUtcNow();
        foreach (var (key, run) in _runs.ToArray())
        {
            if (run.IsBusy || run.AwaitingTools || now - run.LastUsed < idleFor) continue;
            _runs.Remove(key);
            await RetireAsync(key, run, run.GetCheckpoint());
        }

        if (now >= _nextSessionSweep)
        {
            await _sessions.PruneAsync();
            _nextSessionSweep = now.AddHours(1);
        }
    }

    internal async Task RetireIdleNowAsync()
    {
        await _gate.WaitAsync(CancellationToken.None);
        try { await RetireIdleAsync(TimeSpan.Zero); }
        finally { _gate.Release(); }
    }

    public async Task SuperviseAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, Stopping);
        try
        {
            await _gate.WaitAsync(linked.Token);
            try
            {
                await _sessions.PruneAsync(sweepOrphans: true);
                _nextSessionSweep = _clock.GetUtcNow().AddHours(1);
            }
            finally { _gate.Release(); }

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(linked.Token))
            {
                await _gate.WaitAsync(linked.Token);
                try { await RetireIdleAsync(TimeSpan.FromSeconds(_settings.IdleTimeoutSeconds)); }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        finally
        {
            await StopRunsAsync(preserveSessions: true);
        }
    }

    private Task StopRunsAsync() => StopRunsAsync(preserveSessions: false);

    private async Task StopRunsAsync(bool preserveSessions)
    {
        CancellationTokenSource[] images;
        lock (_images) images = [.. _images];
        foreach (var image in images)
        {
            try { await image.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }

        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            foreach (var (key, run) in _runs.ToArray())
                await RetireAsync(key, run, preserveSessions ? run.GetCheckpoint() : null);
            _runs.Clear();

            if (!preserveSessions)
                await _sessions.PruneAsync(clear: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
        await _stopping.CancelAsync();
        await _profile.AccountGate.WaitAsync();
        try
        {
            await StopRunsAsync(preserveSessions: true);
        }
        finally { _profile.AccountGate.Release(); }
        _stopping.Dispose();
        _gate.Dispose();
    }

    private sealed class Provider(AntigravityBackend backend, CancellationToken stopping)
        : IModelProvider, IProviderModelRuntimeResolver, IModelCatalogProvider, IProviderAuthenticator, IProviderUsageReader,
            IProviderImageGeneration
    {
        private readonly AntigravityAccount _account = new(
            backend._profile,
            backend._root,
            backend._models,
            backend._usage,
            backend._limits,
            backend.Stopping,
            stopping,
            backend.StopRunsAsync,
            backend._clock,
            backend._authCache);

        public IReadOnlyCollection<string> Protocols => new[] { "antigravity" };

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public EffectiveModelRuntime ResolveRuntime(EffectiveModelRuntime runtime)
        {
            if (string.IsNullOrWhiteSpace(runtime.Model))
                return runtime;

            var metadata = backend._models.FindModel(runtime.Model);
            var maxOutput = runtime.ConfiguredMaxOutputTokens is > 0
                ? Math.Min(runtime.ConfiguredMaxOutputTokens.Value, metadata?.MaxOutputTokens ?? 65_536)
                : metadata?.MaxOutputTokens;

            return runtime with
            {
                ModelMetadata = metadata,
                MaxOutputTokens = maxOutput
            };
        }

        public IChatClient CreateChatClient(EffectiveModelRuntime runtime) => new Client(backend, runtime, stopping, _account);
        public Task<ProviderAuthenticationStatus> GetStatusAsync(CancellationToken ct) => _account.GetStatusAsync(ct);
        public Task<ProviderAuthenticationStatus> LoginAsync(string method, IProviderLoginInteraction interaction, CancellationToken ct) =>
            _account.LoginAsync(method, interaction, ct);
        public Task LogoutAsync(CancellationToken ct) => _account.LogoutAsync(ct);
        public Task<ModelCatalogResult> FetchModelsAsync(EffectiveModelRuntime runtime, CancellationToken ct) =>
            _account.FetchModelsAsync(runtime, ct);
        public Task<ProviderUsageSnapshot?> ReadAsync(CancellationToken ct) => _account.ReadUsageAsync(ct);

        public async Task<ProviderImageResult> GenerateImageAsync(
            EffectiveModelRuntime runtime,
            ProviderImageRequest request,
            CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
            return await backend.GenerateImageAsync(_account, request, linked.Token);
        }
    }

    private sealed class Client(
        AntigravityBackend backend,
        EffectiveModelRuntime runtime,
        CancellationToken stopping,
        AntigravityAccount account) : IChatClient
    {
        private static readonly ModelSteeringPolicy SteeringPolicy = new(ModelSteeringMode.AtNextBoundary);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
            var request = new AntigravityRequest(runtime, messages, options, backend._settings);
            await foreach (var update in backend.SampleAsync(account, request, linked.Token))
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            if (serviceKey is not null)
                return null;

            if (serviceType == typeof(ModelSteeringPolicy))
                return SteeringPolicy;

            return serviceType.IsInstanceOfType(this) ? this : null;
        }

        public void Dispose() { }
    }
}
