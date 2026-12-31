using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using DotCraft.Agents;
using DotCraft.Configuration;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.V1;

namespace DotCraft.Antigravity;

internal sealed class AntigravityAuthStatusCache
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private ProviderAuthenticationStatus? _cached;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private long _generation;

    public void Clear()
    {
        lock (_gate)
        {
            _generation++;
            _cached = null;
            _cachedAt = DateTimeOffset.MinValue;
        }
    }

    public async Task<ProviderAuthenticationStatus> GetOrProbeAsync(
        bool forceRefresh,
        TimeProvider clock,
        Func<CancellationToken, Task<ProviderAuthenticationStatus>> probe,
        CancellationToken ct)
    {
        if (!forceRefresh && TryReadCached(clock, out var cached))
            return cached;

        await _probeGate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && TryReadCached(clock, out cached))
                return cached;

            long generation;
            lock (_gate) generation = _generation;

            var result = await probe(ct);
            lock (_gate)
            {
                if (_generation == generation)
                {
                    _cached = result.IsAuthenticated ? result : null;
                    _cachedAt = result.IsAuthenticated ? clock.GetUtcNow() : DateTimeOffset.MinValue;
                }
            }
            return result;
        }
        finally
        {
            _probeGate.Release();
        }
    }

    private bool TryReadCached(TimeProvider clock, out ProviderAuthenticationStatus status)
    {
        lock (_gate)
        {
            if (_cached is not null && clock.GetUtcNow() - _cachedAt < CacheTtl)
            {
                status = _cached;
                return true;
            }
        }
        status = default!;
        return false;
    }
}

internal sealed partial class AntigravityAccount(
    AntigravityProfile profile,
    string root,
    AntigravityModels models,
    AntigravityUsage usage,
    AntigravityLimits limits,
    CancellationToken backendStopping,
    CancellationToken providerStopping,
    Func<Task> stopRuns,
    TimeProvider? clock = null,
    AntigravityAuthStatusCache? authCache = null)
{
    public const string LoginRequiredCode = "Antigravity.LoginRequired";
    private const string ProbeFailedCode = "Antigravity.AuthProbeFailed";
    private const string ProbeTimeoutCode = "Antigravity.AuthProbeTimeout";

    public const string LoginHint =
        "Sign in to the DotCraft Antigravity profile from provider settings, then try again.";

    public const string InstallHint =
        "Antigravity CLI (`agy`) was not found. Install it from https://antigravity.google/download or set executablePath in plugin settings.";

    private static readonly ProviderAuthenticationStatus Authenticated =
        new(IsAuthenticated: true, AccountId: "agy-cli", DisplayName: "Google Antigravity");

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly AntigravityAuthStatusCache _authCache = authCache ?? new AntigravityAuthStatusCache();

    public async Task<ProviderAuthenticationStatus> GetStatusAsync(CancellationToken ct, bool forceRefresh = false)
    {
        using var _ = await EnterSyncedReadAsync(ct);
        return await GetStatusUnderGateAsync(ct, forceRefresh);
    }

    internal async Task<IDisposable> EnterSyncedReadAsync(CancellationToken ct)
    {
        while (true)
        {
            if (profile.HasAccountEpochChanged())
            {
                using var writeLease = await profile.EnterAccountWriteAsync(ct);
                await SyncAccountEpochUnderWriteAsync();
            }

            var readLease = await profile.EnterAccountReadAsync(ct);
            if (!profile.HasAccountEpochChanged())
                return readLease;

            readLease.Dispose();
        }
    }

    private async Task SyncAccountEpochUnderWriteAsync()
    {
        if (profile.ConsumeAccountEpochChange())
            await ResetAccountStateAsync(clearSharedUsageCache: false);
    }

    internal Task<ProviderAuthenticationStatus> GetStatusUnderGateAsync(CancellationToken ct, bool forceRefresh = false) =>
        _authCache.GetOrProbeAsync(forceRefresh, _clock, ProbeStatusAsync, ct);

    internal Task<ProviderAuthenticationStatus> GetSamplingStatusUnderGateAsync(CancellationToken ct) =>
        _authCache.GetOrProbeAsync(false, _clock, ProbeSamplingStatusAsync, ct);

    private async Task<ProviderAuthenticationStatus> ProbeSamplingStatusAsync(CancellationToken ct)
    {
        var status = await ProbeStatusAsync(ct);
        if (status.FailureCode is not (ProbeFailedCode or ProbeTimeoutCode))
            return status;

        await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        return await ProbeStatusAsync(ct);
    }

    private async Task<ProviderAuthenticationStatus> ProbeStatusAsync(CancellationToken ct)
    {
        using var timeout = Budget(ct, TimeSpan.FromSeconds(15));
        try
        {
            var executable = await profile.RequireExecutableAsync(timeout.Token);
            await profile.PrepareAsync(timeout.Token);
            await using var dir = new PrivateDirectory(root, "account-probe-");
            await using var process = new AntigravityProcess(executable, dir.EnsureSubdirectory("work"),
                ["models"], profile.BuildEnvironment());
            var (exitCode, stdout, stderr) = await process.ReadToExitAsync(timeout.Token);

            if (exitCode == 0 && models.TryUpdateFromCliOutput(stdout, _clock.GetUtcNow()))
                return Authenticated;

            var output = $"{stderr}\n{stdout}";
            if (AntigravityLimits.IsSuspension(output))
                return new(IsAuthenticated: false, FailureCode: AntigravityLimits.SuspendedCode,
                    FailureMessage: AntigravityLimits.SuspendedMessage);

            if (AuthPromptRegex().IsMatch(output))
                return new(IsAuthenticated: false, FailureCode: LoginRequiredCode, FailureMessage: LoginHint);

            var detail = exitCode == 0 ? "no models returned" : $"CLI exit code {exitCode}";
            return new(IsAuthenticated: false, FailureCode: ProbeFailedCode,
                FailureMessage: $"Could not check Antigravity sign-in status ({detail}).");
        }
        catch (ProviderAuthenticationException ex)
        {
            return new(IsAuthenticated: false, FailureCode: ex.Code, FailureMessage: ex.Message);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Antigravity.CliNotFound", StringComparison.Ordinal))
        {
            return new(IsAuthenticated: false, FailureCode: "Antigravity.CliNotFound", FailureMessage: InstallHint);
        }
        catch (OperationCanceledException) when (
            timeout.IsCancellationRequested && !ct.IsCancellationRequested
            && !backendStopping.IsCancellationRequested && !providerStopping.IsCancellationRequested)
        {
            return new(IsAuthenticated: false, FailureCode: ProbeTimeoutCode,
                FailureMessage: "Timed out while checking Antigravity sign-in status.");
        }
        catch (IOException)
        {
            return new(IsAuthenticated: false, FailureCode: ProbeFailedCode,
                FailureMessage: "Could not read Antigravity CLI status.");
        }
    }

    public async Task<ProviderAuthenticationStatus> LoginAsync(
        string method,
        IProviderLoginInteraction interaction,
        CancellationToken ct)
    {
        if (!string.Equals(method, "cli", StringComparison.Ordinal))
            throw new ProviderAuthenticationException("Antigravity.AuthMethod", "Unknown authentication method.");

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, backendStopping, providerStopping);
        var token = stopping.Token;
        using var _ = await profile.EnterAccountWriteAsync(token);
        await using var accountLock = await profile.AcquireAccountLockAsync(token);
        await SyncAccountEpochUnderWriteAsync();
        var status = await GetStatusUnderGateAsync(token, forceRefresh: true);
        if (status.IsAuthenticated)
            return status;
        if (status.FailureCode != LoginRequiredCode)
            throw new ProviderAuthenticationException(status.FailureCode!, status.FailureMessage!);

        await ResetAccountStateAsync(clearSharedUsageCache: true);
        try
        {
            await SignInAsync(interaction, token);
        }
        finally
        {
            profile.AdvanceAccountEpoch();
        }
        return await _authCache.GetOrProbeAsync(true, _clock, VerifySignInAsync, token);
    }

    private async Task SignInAsync(IProviderLoginInteraction interaction, CancellationToken ct)
    {
        using var deadline = Budget(ct, TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        var executable = await profile.RequireExecutableAsync(token);
        await profile.PrepareAsync(token);
        await using var dir = new PrivateDirectory(root, "account-login-");
        var work = dir.EnsureSubdirectory("work");
        var env = profile.BuildEnvironment(new Dictionary<string, string> { ["BROWSER"] = "dotcraft-no-browser" });

        var urlFound = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void TryCaptureUrl(string rawLine)
        {
            var clean = AnsiRegex().Replace(rawLine, string.Empty);
            foreach (Match match in LinkRegex().Matches(clean))
            {
                if (Uri.TryCreate(match.Value, UriKind.Absolute, out var url)
                    && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0
                    && url.Host == "accounts.google.com" && url.AbsolutePath is "/o/oauth2/auth" or "/o/oauth2/v2/auth")
                    urlFound.TrySetResult(url.AbsoluteUri);
            }
        }

        AntigravityProcess process;
        try
        {
            process = new AntigravityProcess(executable, work, profile.AcpArguments("--login"), env, onStderrLine: TryCaptureUrl);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Antigravity.CliNotFound", StringComparison.Ordinal))
        {
            throw new ProviderAuthenticationException("Antigravity.CliNotFound", InstallHint);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ProviderAuthenticationException(
                "Antigravity.LoginFailed",
                "Could not start Antigravity CLI for sign-in.");
        }

        await using (process)
        {
            var stdoutLines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
            var last = string.Empty;
            var stdoutPump = Task.Run(async () =>
            {
                try
                {
                    while (await process.Output.ReadLineAsync(token) is { } line)
                    {
                        var clean = AnsiRegex().Replace(line, string.Empty).Trim();
                        if (clean.Length > 0)
                        {
                            last = clean;
                            TryCaptureUrl(clean);
                        }
                        await stdoutLines.Writer.WriteAsync(clean, token);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException)
                {
                }
                finally
                {
                    stdoutLines.Writer.TryComplete();
                }
            }, CancellationToken.None);

            var exitTask = process.ExitAsync(token);

            string? url = null;
            using (var linkWait = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                linkWait.CancelAfter(TimeSpan.FromSeconds(30));
                var timeoutTask = Task.Delay(Timeout.InfiniteTimeSpan, linkWait.Token);
                var winner = await Task.WhenAny(urlFound.Task, exitTask, timeoutTask);
                if (winner == urlFound.Task)
                    url = await urlFound.Task;
                else if (winner == exitTask)
                {
                    var earlyExitCode = await exitTask;
                    await stdoutPump;
                    if (earlyExitCode == 0)
                        return;
                    throw LoginFailure(last, process.StderrTail);
                }
                else
                {
                    token.ThrowIfCancellationRequested();
                }
            }

            if (url is null)
            {
                TryCaptureUrl(process.StderrTail);
                if (urlFound.Task.IsCompletedSuccessfully) url = await urlFound.Task;
            }

            if (url is null)
            {
                throw new ProviderAuthenticationException(
                    "Antigravity.LoginFailed",
                    "Antigravity CLI did not emit a Google sign-in URL. Retry from provider settings.");
            }

            await interaction.NotifyAsync(new(
                "auth_url",
                "Sign in to Google Antigravity in your browser, then paste the authorization code below.",
                url), token);

            while (stdoutLines.Reader.TryRead(out _)) { }

            while (!exitTask.IsCompleted)
            {
                string code;
                var promptExited = false;
                using (var promptCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    var promptGate = new object();
                    var promptDisposed = false;
                    _ = exitTask.ContinueWith(_ =>
                    {
                        lock (promptGate)
                        {
                            if (!promptDisposed)
                                promptCts.Cancel();
                        }
                    }, TaskScheduler.Default);

                    try
                    {
                        code = await interaction.PromptAsync(new(
                            "manual_code",
                            "Paste the authorization code shown after signing in to Antigravity."), promptCts.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && exitTask.IsCompleted)
                    {
                        promptExited = true;
                        code = string.Empty;
                    }
                    finally
                    {
                        lock (promptGate) promptDisposed = true;
                    }
                }

                if (promptExited || exitTask.IsCompleted) break;

                code = code.Trim();
                if (code.Length is 0 or > 16_384 || code.Any(char.IsWhiteSpace))
                    throw new ProviderAuthenticationException("Antigravity.LoginFailed", "Paste one complete authorization code or redirect URL.");

                try
                {
                    await process.Input.WriteLineAsync(code.AsMemory(), token);
                    await process.Input.FlushAsync(token);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    break;
                }

                var reply = await ReadNextNonEmptyLineOrExitAsync(stdoutLines.Reader, exitTask, token);
                if (reply is null) break;
                last = reply;
                if (!last.Contains("Invalid code", StringComparison.OrdinalIgnoreCase)
                    && !last.Contains("Try again", StringComparison.OrdinalIgnoreCase))
                    break;

                await interaction.NotifyAsync(new(
                    "info",
                    "That authorization code was not accepted. Copy the complete code and paste it again."), token);
            }

            var exitCode = await exitTask;
            await stdoutPump;
            if (exitCode != 0)
            {
                throw LoginFailure(last, process.StderrTail);
            }
        }
    }

    private static ProviderAuthenticationException LoginFailure(string stdout, string stderr) =>
        AntigravityLimits.IsSuspension($"{stderr}\n{stdout}")
            ? new(AntigravityLimits.SuspendedCode, AntigravityLimits.SuspendedMessage)
            : new("Antigravity.LoginFailed", "Antigravity CLI could not complete sign-in.");

    private static async Task<string?> ReadNextNonEmptyLineOrExitAsync(
        ChannelReader<string> reader,
        Task<int> exitTask,
        CancellationToken ct)
    {
        while (true)
        {
            while (reader.TryRead(out var immediate))
            {
                if (immediate.Length > 0) return immediate;
            }

            var waitTask = reader.WaitToReadAsync(ct).AsTask();
            var completed = await Task.WhenAny(waitTask, exitTask);
            if (completed == waitTask)
            {
                if (!await waitTask) return null;
                continue;
            }

            while (reader.TryRead(out var drained))
            {
                if (drained.Length > 0) return drained;
            }
            return null;
        }
    }

    private async Task<ProviderAuthenticationStatus> VerifySignInAsync(CancellationToken ct)
    {
        using var timeout = Budget(ct, TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        try
        {
            var executable = await profile.RequireExecutableAsync(token);
            await profile.PrepareAsync(token);
            await using var dir = new PrivateDirectory(root, "account-health-");
            await RunAccountAcpAsync(executable, dir.EnsureSubdirectory("work"), signOut: false, token);
            return Authenticated;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new ProviderAuthenticationException(ProbeTimeoutCode, "Timed out while verifying Antigravity sign-in.");
        }
    }

    private async Task RunAccountAcpAsync(string executable, string work, bool signOut, CancellationToken ct)
    {
        await using var process = new AntigravityProcess(executable, work, profile.AcpArguments(), profile.BuildEnvironment());
        await using var client = new AcpV1Client(
            new AntigravityAcpTransport(process.Output, process.Input.BaseStream), new AccountAcpHandler());
        var session = new AntigravityAcpSession(client);
        try
        {
            if (!signOut)
                await session.OpenAsync(work, [], resumeId: null, ct);
            else if (!await session.TryLogoutAsync(ct))
                throw new ProviderAuthenticationException(
                    "Antigravity.LogoutUnsupported", "This Antigravity CLI does not support ACP sign-out.");
        }
        catch (Exception ex) when (ex is AcpRpcException or IOException or InvalidDataException or JsonException)
        {
            var data = (ex as AcpRpcException)?.ErrorData?.GetRawText();
            var output = $"{process.StderrTail}\n{ex.Message}\n{data}";
            if (AntigravityLimits.IsSuspension(output))
                throw new ProviderAuthenticationException(AntigravityLimits.SuspendedCode, AntigravityLimits.SuspendedMessage);
            if (!signOut && (ex is AcpRpcException { Code: -32000 } || AuthPromptRegex().IsMatch(output)))
                throw new ProviderAuthenticationException(LoginRequiredCode, LoginHint);
            throw signOut
                ? new ProviderAuthenticationException("Antigravity.LogoutFailed", "Antigravity CLI could not sign out.")
                : new ProviderAuthenticationException(ProbeFailedCode, "Could not verify Antigravity sign-in.");
        }
        finally
        {
            await process.DisposeAsync();
        }
    }

    public async Task LogoutAsync(CancellationToken ct)
    {
        using var timeout = Budget(ct, TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var _ = await profile.EnterAccountWriteAsync(token);
        await using var accountLock = await profile.AcquireAccountLockAsync(token);
        await SyncAccountEpochUnderWriteAsync();
        var executable = await profile.RequireExecutableAsync(token);
        await profile.PrepareAsync(token);
        await ResetAccountStateAsync(clearSharedUsageCache: true);
        try
        {
            await using var dir = new PrivateDirectory(root, "account-logout-");
            await RunAccountAcpAsync(executable, dir.EnsureSubdirectory("work"), signOut: true, token);
        }
        finally
        {
            profile.AdvanceAccountEpoch();
        }

        var status = await GetStatusUnderGateAsync(token, forceRefresh: true);
        if (status.FailureCode == AntigravityLimits.SuspendedCode)
            throw new ProviderAuthenticationException(AntigravityLimits.SuspendedCode, AntigravityLimits.SuspendedMessage);
        if (status.FailureCode != LoginRequiredCode)
            throw new ProviderAuthenticationException("Antigravity.LogoutFailed", "Could not verify that the private Antigravity profile signed out.");
    }

    private async Task ResetAccountStateAsync(bool clearSharedUsageCache)
    {
        _authCache.Clear();
        usage.Clear(clearSharedUsageCache);
        await stopRuns();
        limits.Clear();
        models.Reset();
    }

    public async Task<ModelCatalogResult> FetchModelsAsync(EffectiveModelRuntime runtime, CancellationToken ct)
    {
        var status = await GetStatusAsync(ct, forceRefresh: true);
        if (!status.IsAuthenticated)
        {
            return new ModelCatalogResult
            {
                Success = false,
                ErrorCode = status.FailureCode switch
                {
                    LoginRequiredCode => ModelCatalogErrorCode.Unauthorized,
                    ProbeTimeoutCode => ModelCatalogErrorCode.Timeout,
                    _ => ModelCatalogErrorCode.Unknown
                },
                ErrorMessage = status.FailureMessage,
                ProviderId = runtime.ProviderId,
                Protocol = runtime.Protocol,
                Models = models.Current.Entries.ToList(),
                Source = models.Current.Source
            };
        }

        var snapshot = models.Current;
        return new ModelCatalogResult
        {
            Success = true,
            ProviderId = runtime.ProviderId,
            Protocol = runtime.Protocol,
            Models = snapshot.Entries.ToList(),
            Source = snapshot.Source,
            RefreshedAt = snapshot.RefreshedAt
        };
    }

    public async Task<ProviderUsageSnapshot?> ReadUsageAsync(CancellationToken ct)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, backendStopping, providerStopping);
        using var _ = await EnterSyncedReadAsync(stopping.Token);
        return await usage.ReadUnderAccountReadAsync(stopping.Token, token => GetStatusUnderGateAsync(token));
    }

    private sealed class AccountAcpHandler : IAcpClientHandler;

    private CancellationTokenSource Budget(CancellationToken ct, TimeSpan timeout)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, backendStopping, providerStopping);
        linked.CancelAfter(timeout);
        return linked;
    }

    [GeneratedRegex(@"https://\S+")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"authentication required|not authenticated|not logged in|please sign in|sign in required|login required", RegexOptions.IgnoreCase)]
    private static partial Regex AuthPromptRegex();
}
