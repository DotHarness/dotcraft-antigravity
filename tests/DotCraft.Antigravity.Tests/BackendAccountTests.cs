using DotCraft.Agents;
using DotCraft.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class BackendAccountTests
{
    [Fact]
    public async Task SignInReusesSignedInCliAccount()
    {
        await using var fixture = new BackendFixture();
        Assert.Equal("cli", Assert.Single(fixture.Backend.Descriptor.AuthenticationMethods).Kind);
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        var interaction = new Interaction();

        var status = await auth.LoginAsync("cli", interaction, default);

        Assert.True(status.IsAuthenticated);
        Assert.Empty(interaction.Prompts);
        Assert.Empty(fixture.Files("login-*.json"));
    }

    [Fact]
    public async Task SignInRunsAcpLoginThroughInteractionAndLogoutSignsOut()
    {
        await using var fixture = new BackendFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-account.json"), "{\"authenticated\":false}");
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        var interaction = new Interaction("wrong-code", "good-code");

        var status = await auth.LoginAsync("cli", interaction, default);

        Assert.True(status.IsAuthenticated);
        Assert.Equal("https://accounts.google.com/o/oauth2/auth?client=agy", Assert.Single(interaction.Events, e => e.Kind == "auth_url").Url);
        Assert.Single(interaction.Events, e => e.Kind == "info");
        Assert.Equal(["manual_code", "manual_code"], interaction.Prompts.Select(p => p.Kind));
        Assert.Equal("dotcraft-no-browser", Assert.Single(fixture.Files("login-*.json")).GetProperty("browser").GetString());
        Assert.Single(fixture.Files("session-*.json"));
        Assert.Empty(fixture.ChatPids);

        await fixture.RestartAsync();
        auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        Assert.True((await auth.GetStatusAsync(default)).IsAuthenticated);
        await fixture.Client.GetResponseAsync([new(ChatRole.User, "hello")]);
        await auth.LogoutAsync(default);
        Assert.Single(fixture.Files("logout-*.json"));
        Assert.False((await auth.GetStatusAsync(default)).IsAuthenticated);

        var home = Path.Combine(fixture.Root, "cli-profile");
        Assert.All(fixture.Files("started-*.json"), call =>
        {
            Assert.Equal(home, call.GetProperty("home").GetString());
            Assert.Equal(home, call.GetProperty("userProfile").GetString());
            Assert.Equal("1", call.GetProperty("forceFile").GetString());
            var args = call.GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray();
            if (args[0] == "acp")
                Assert.Equal(["--gemini-dir", Path.Combine(home, ".gemini"), "--app-data-dir", "antigravity-cli"], args[1..5]);
        });
    }

    [Fact]
    public async Task LoginRequiresAnAuthenticatedAcpSession()
    {
        await using var fixture = new BackendFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-account.json"), "{\"authenticated\":false}");
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-acp-auth-rejected"), "");
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);

        await Assert.ThrowsAsync<ProviderAuthenticationException>(() =>
            auth.LoginAsync("cli", new Interaction("good-code"), default));
        Assert.Empty(fixture.ChatPids);
    }

    [Fact]
    public async Task LogoutDoesNotSendAPromptWhenTheCliHasNoLogoutCapability()
    {
        await using var fixture = new BackendFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-no-logout"), "");
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);

        await Assert.ThrowsAsync<ProviderAuthenticationException>(() => auth.LogoutAsync(default));
        Assert.True((await auth.GetStatusAsync(default)).IsAuthenticated);
        Assert.Empty(fixture.ChatPids);
        Assert.Empty(fixture.Files("logout-*.json"));
    }

    private static int ModelProbeCount(BackendFixture fixture) =>
        fixture.Files("started-*.json").Count(call => call.GetProperty("args")[0].GetString() == "models");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SamplingRetriesATransientModelProbeAndCachesSuccess(bool generateImage)
    {
        await using var fixture = new BackendFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-models-unavailable"), "once");

        if (generateImage)
        {
            var images = Assert.IsAssignableFrom<IProviderImageGeneration>(fixture.Provider.GetService(typeof(IProviderImageGeneration)));
            await images.GenerateImageAsync(fixture.Runtime, new ProviderImageRequest("", "a red boat", false, [], null), default);
        }
        else
        {
            await fixture.Client.GetResponseAsync([new(ChatRole.User, "hello")]);
        }

        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        Assert.True((await auth.GetStatusAsync(default)).IsAuthenticated);
        Assert.Equal(2, ModelProbeCount(fixture));
    }

    [Fact]
    public async Task SignedOutCliCannotListModelsOrStartInference()
    {
        await using var fixture = new BackendFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-account.json"), "{\"authenticated\":false}");
        var catalog = Assert.IsAssignableFrom<IModelCatalogProvider>(fixture.Provider);

        var result = await catalog.FetchModelsAsync(fixture.Runtime, default);
        Assert.Equal(1, ModelProbeCount(fixture));
        var ex = await Assert.ThrowsAsync<ProviderFailureException>(() => fixture.Client.GetResponseAsync([new(ChatRole.User, "hello")]));

        Assert.False(result.Success);
        Assert.Equal(ModelCatalogErrorCode.Unauthorized, result.ErrorCode);
        Assert.Equal("Antigravity.LoginRequired", ex.Failure.ProviderErrorCode);
        Assert.Equal(2, ModelProbeCount(fixture));
        Assert.Empty(fixture.ChatPids);
    }

    [Fact]
    public async Task FailedModelProbePreservesLiveAndSavedConversations()
    {
        await using var fixture = new BackendFixture(idleTimeoutSeconds: 120);
        var catalog = Assert.IsAssignableFrom<IModelCatalogProvider>(fixture.Provider);
        var savedHistory = new List<ChatMessage> { new(ChatRole.User, "saved conversation") };
        string? savedId;
        using (BackendFixture.Conversation(thread: "saved"))
        {
            var saved = await fixture.Client.GetResponseAsync(savedHistory);
            savedId = saved.ResponseId;
            savedHistory.AddRange(saved.Messages);
        }
        await fixture.Backend.RetireIdleNowAsync();

        using var scope = BackendFixture.Conversation();
        var liveHistory = new List<ChatMessage> { new(ChatRole.User, "live conversation") };
        var live = await fixture.Client.GetResponseAsync(liveHistory);
        liveHistory.AddRange(live.Messages);
        liveHistory.Add(new(ChatRole.User, "next message"));

        var unavailable = Path.Combine(fixture.Root, "fake-models-unavailable");
        await File.WriteAllTextAsync(unavailable, "");
        var beforeRefresh = ModelProbeCount(fixture);
        var refresh = await catalog.FetchModelsAsync(fixture.Runtime, default);
        Assert.Equal(ModelCatalogErrorCode.Unknown, refresh.ErrorCode);
        Assert.Equal(beforeRefresh + 1, ModelProbeCount(fixture));

        var failure = await Assert.ThrowsAsync<ProviderFailureException>(() => fixture.Client.GetResponseAsync(liveHistory));
        Assert.Equal(beforeRefresh + 3, ModelProbeCount(fixture));
        Assert.Equal("Antigravity.AuthProbeFailed", failure.Failure.ProviderErrorCode);
        Assert.NotEqual(ProviderFailureKind.Unauthorized, failure.Failure.Kind);

        File.Delete(unavailable);
        var continuation = await fixture.Client.GetResponseAsync(liveHistory);
        Assert.Equal(live.ResponseId, continuation.ResponseId);

        using var savedScope = BackendFixture.Conversation(thread: "saved");
        savedHistory.Add(new(ChatRole.User, "restore saved conversation"));
        Assert.Equal(savedId, (await fixture.Client.GetResponseAsync(savedHistory)).ResponseId);
    }

    [Fact]
    public async Task MissingCliExecutableReportsCliNotFound()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotcraft-agy-missing-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var backend = new AntigravityBackend(new AntigravitySettings(Path.Combine(root, "no-such-agy.exe")), root);
            var provider = backend.CreateProvider(new ModelBackendContext(
                new EffectiveModelRuntime("ag", "gemini-4-neon", "antigravity", "Antigravity", "", "", 30, null, new()),
                new DummyStore(),
                default));
            var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(provider);

            var status = await auth.GetStatusAsync(default);
            Assert.False(status.IsAuthenticated);
            Assert.Equal("Antigravity.CliNotFound", status.FailureCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ModelDiscoveryGroupsEffortsAndProjectsRuntimeMetadata()
    {
        await using var fixture = new BackendFixture();
        var catalog = Assert.IsAssignableFrom<IModelCatalogProvider>(fixture.Provider);
        var resolver = Assert.IsAssignableFrom<IProviderModelRuntimeResolver>(fixture.Provider);

        var result = await catalog.FetchModelsAsync(fixture.Runtime, default);

        Assert.True(result.Success);
        Assert.Equal(["gemini-4-neon", "gemini-3.8-flash", "claude-sonnet-4-6", "gpt-oss-120b"], result.Models.Select(m => m.Id));

        var neon = result.Models[0];
        Assert.Equal("Gemini 4 Neon", neon.DisplayName);
        Assert.Equal("Google", neon.OwnedBy);
        Assert.Equal(
            [ProviderReasoningEffort.Low, ProviderReasoningEffort.Medium, ProviderReasoningEffort.High, ProviderReasoningEffort.ExtraHigh],
            neon.Reasoning!.SupportedEfforts);
        Assert.Equal(AntigravityModels.GeminiContextWindow, neon.ContextWindow);

        var sonnet = result.Models[2];
        Assert.Equal("Anthropic", sonnet.OwnedBy);
        Assert.Null(sonnet.Reasoning);
        Assert.Equal(AntigravityModels.ClaudeContextWindow, sonnet.ContextWindow);

        var gptOss = result.Models[3];
        Assert.Equal(AntigravityModels.GptOssContextWindow, gptOss.ContextWindow);

        var resolved = resolver.ResolveRuntime(fixture.Runtime with { Model = "claude-sonnet-4-6" });
        Assert.Equal(AntigravityModels.ClaudeContextWindow, resolved.ModelMetadata!.ContextWindow);
        Assert.Contains("image", resolved.ModelMetadata.InputModalities!);
    }

    [Fact]
    public async Task SignInCompletesWhenAcpLoginFinishesViaBrowserCallback()
    {
        await using var fixture = new BackendFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-account.json"), "{\"authenticated\":false}");
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-login-callback"), "1");
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        var interaction = new HangingInteraction();

        var status = await auth.LoginAsync("cli", interaction, default);

        Assert.True(status.IsAuthenticated);
        Assert.Equal("https://accounts.google.com/o/oauth2/auth?client=agy&mode=callback", Assert.Single(interaction.Events, e => e.Kind == "auth_url").Url);
    }

    [Fact]
    public async Task AuthenticatedStatusIsCachedAcrossProbesUntilLogout()
    {
        await using var fixture = new BackendFixture();
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);

        var first = await auth.GetStatusAsync(default);
        var second = await auth.GetStatusAsync(default);

        Assert.True(first.IsAuthenticated);
        Assert.True(second.IsAuthenticated);
        Assert.Single(fixture.Files("started-*.json"));

        await auth.LogoutAsync(default);
        Assert.False((await auth.GetStatusAsync(default)).IsAuthenticated);
    }

    [Fact]
    public async Task ReadsOfficialQuotaByDefaultInTheSignedInProfileAndClearsItOnLogout()
    {
        var clock = new ManualClock();
        await using var fixture = new BackendFixture(clock: clock);
        var usage = Assert.IsAssignableFrom<IProviderUsageReader>(fixture.Provider);
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        var home = Path.Combine(fixture.Root, "cli-profile");
        var credential = Path.Combine(home, ".gemini", "antigravity-cli", "antigravity-oauth-token");

        System.Text.Json.JsonElement[] QuotaCalls() => fixture.Files("started-*.json")
            .Where(invocation => invocation.GetProperty("args")[0].GetString() == "usage").ToArray();

        Assert.True((await auth.GetStatusAsync(default)).IsAuthenticated);
        await File.WriteAllTextAsync(credential, "fixture credential");
        var first = Assert.IsType<ProviderUsageSnapshot>(await usage.ReadAsync(default));
        Assert.Equal(80, first.Values["pool.gemini_5h.remaining"]);
        Assert.Equal(40, first.Values["pool.3p_5h.remaining"]);
        Assert.Equal(home, Assert.Single(QuotaCalls()).GetProperty("home").GetString());
        Assert.Equal(credential, Assert.Single(Directory.EnumerateFiles(fixture.Root, "antigravity-oauth-token", SearchOption.AllDirectories)));

        await usage.ReadAsync(default);
        Assert.Single(QuotaCalls());
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.NotNull(await usage.ReadAsync(default));
        Assert.Equal(2, QuotaCalls().Length);

        await auth.LogoutAsync(default);
        Assert.Null(await usage.ReadAsync(default));
        Assert.Equal(2, QuotaCalls().Length);
    }

    [Fact]
    public async Task ReportsObservedLimitsWhenTheCliDoesNotSupportUsage()
    {
        var clock = new ManualClock();
        await using var quotaFixture = new BackendFixture(clock: clock);
        await File.WriteAllTextAsync(Path.Combine(quotaFixture.Root, "fake-version.txt"), "1.5.21");
        var quotaReader = Assert.IsAssignableFrom<IProviderUsageReader>(quotaFixture.Provider);
        Assert.Null(await quotaReader.ReadAsync(default));
        Assert.Empty(quotaFixture.Files("started-*.json"));

        var quotaEx = await Assert.ThrowsAsync<ProviderFailureException>(() =>
            quotaFixture.Client.GetResponseAsync([new(ChatRole.User, "quota-error")]).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal("Antigravity.QuotaReached", quotaEx.Failure.ProviderErrorCode);
        var commandCount = quotaFixture.Files("started-*.json").Length;
        var snapshot = Assert.IsType<ProviderUsageSnapshot>(await quotaReader.ReadAsync(default));
        Assert.Equal("quota_reached", snapshot.LimitReachedKind);
        Assert.Equal((double)clock.GetUtcNow().AddMinutes(150).ToUnixTimeMilliseconds(), snapshot.Values["reset_epoch_ms"]);
        Assert.Null(snapshot.Primary);
        Assert.Null(snapshot.Credits);

        clock.Advance(TimeSpan.FromMinutes(150));
        Assert.Null(await quotaReader.ReadAsync(default));
        Assert.Equal(commandCount, quotaFixture.Files("started-*.json").Length);

        await using var creditsFixture = new BackendFixture();
        var creditsEx = await Assert.ThrowsAsync<ProviderFailureException>(() =>
            creditsFixture.Client.GetResponseAsync([new(ChatRole.User, "credits-error")]).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal("Antigravity.CreditsExhausted", creditsEx.Failure.ProviderErrorCode);
        var creditsReader = Assert.IsAssignableFrom<IProviderUsageReader>(creditsFixture.Provider);
        var credits = Assert.IsType<ProviderUsageSnapshot>(await creditsReader.ReadAsync(default));
        Assert.Equal("credits_exhausted", credits.LimitReachedKind);
        Assert.DoesNotContain("reset_epoch_ms", credits.Values.Keys);

        await using var valFixture = new BackendFixture();
        var valEx = await Assert.ThrowsAsync<ProviderFailureException>(() =>
            valFixture.Client.GetResponseAsync([new(ChatRole.User, "validation-error")]).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal("Antigravity.ValidationRequired", valEx.Failure.ProviderErrorCode);
        var valUsage = await Assert.IsAssignableFrom<IProviderUsageReader>(valFixture.Provider).ReadAsync(default);
        Assert.Equal("validation_required", valUsage?.LimitReachedKind);
        Assert.Equal("https://accounts.google.com/verify?session=xyz", valUsage?.Labels?["validation_url"]);

        await using var logFixture = new BackendFixture();
        var earlyEx = await Assert.ThrowsAsync<ProviderFailureException>(() =>
            logFixture.Client.GetResponseAsync([new(ChatRole.User, "early-log-quota")]).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal("Antigravity.QuotaReached", earlyEx.Failure.ProviderErrorCode);
        Assert.False(BackendFixture.IsAlive(Assert.Single(logFixture.ChatPids)));
    }

    [Fact]
    public async Task ExplicitSuspensionDoesNotRetryTheWorkerOrStartLogin()
    {
        await using var fixture = new BackendFixture();
        var error = await Assert.ThrowsAsync<ProviderFailureException>(() =>
            fixture.Client.GetResponseAsync([new(ChatRole.User, "suspension-error")]));
        Assert.Equal("Antigravity.ServiceSuspended", error.Failure.ProviderErrorCode);
        Assert.Equal(403, error.Failure.HttpStatus);
        Assert.Single(fixture.ChatPids);

        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-suspended"), "");
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        var loginError = await Assert.ThrowsAsync<ProviderAuthenticationException>(() =>
            auth.LoginAsync("cli", new Interaction(), default));
        Assert.Equal(error.Failure.ProviderErrorCode, loginError.Code);
        Assert.Empty(fixture.Files("login-*.json"));
    }

    [Fact]
    public async Task UnsupportedCliNeverStartsAnAccountOperation()
    {
        await using var fixture = new BackendFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-version.txt"), "1.5.17");
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);

        Assert.Equal("Antigravity.ProfileIsolationUnsupported", (await auth.GetStatusAsync(default)).FailureCode);
        var login = await Assert.ThrowsAsync<ProviderAuthenticationException>(
            () => auth.LoginAsync("cli", new Interaction(), default));
        Assert.Equal("Antigravity.ProfileIsolationUnsupported", login.Code);
        await Assert.ThrowsAsync<ProviderAuthenticationException>(() => auth.LogoutAsync(default));
        Assert.Empty(fixture.Files("started-*.json"));
    }

    [Fact]
    public async Task SigningOutOneWorkspaceLeavesTheOtherProfileAndExternalCredentialUntouched()
    {
        await using var first = new BackendFixture();
        await using var other = new BackendFixture();
        var external = Path.Combine(first.Root, "external-cli");
        Directory.CreateDirectory(external);
        var token = Path.Combine(external, "antigravity-oauth-token");
        await File.WriteAllTextAsync(token, "external credential fixture");
        var savedOverride = Environment.GetEnvironmentVariable("ANTIGRAVITY_CONFIG_DIR");
        Environment.SetEnvironmentVariable("ANTIGRAVITY_CONFIG_DIR", external);
        try
        {
            var firstAuth = Assert.IsAssignableFrom<IProviderAuthenticator>(first.Provider);
            var otherAuth = Assert.IsAssignableFrom<IProviderAuthenticator>(other.Provider);
            Assert.True((await otherAuth.GetStatusAsync(default)).IsAuthenticated);
            await first.Client.GetResponseAsync([new(ChatRole.User, "hello")]);
            Assert.DoesNotContain(Directory.EnumerateFiles(Path.Combine(first.Root, "cli-profile"), "*", SearchOption.AllDirectories),
                file => Path.GetFileName(file) == "antigravity-oauth-token");

            await firstAuth.LogoutAsync(default);
            Assert.False((await firstAuth.GetStatusAsync(default)).IsAuthenticated);
            await other.RestartAsync();
            otherAuth = Assert.IsAssignableFrom<IProviderAuthenticator>(other.Provider);
            Assert.True((await otherAuth.GetStatusAsync(default)).IsAuthenticated);

            Assert.Equal("external credential fixture", await File.ReadAllTextAsync(token));
            Assert.All(first.Files("started-*.json").Concat(other.Files("started-*.json")), invocation =>
                Assert.False(invocation.GetProperty("hasExternalConfig").GetBoolean()));
        }
        finally { Environment.SetEnvironmentVariable("ANTIGRAVITY_CONFIG_DIR", savedOverride); }
    }

    [Fact]
    public async Task SignInDoesNotStartOAuthIfTheStatusProbeTimesOut()
    {
        await using var fixture = new BackendFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-model-probe-hangs"), "");
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        var interaction = new Interaction();

        var error = await Assert.ThrowsAsync<ProviderAuthenticationException>(
            () => auth.LoginAsync("cli", interaction, default).WaitAsync(TimeSpan.FromSeconds(25)));

        Assert.Equal("Antigravity.AuthProbeTimeout", error.Code);
        Assert.Empty(interaction.Events);
        Assert.Empty(fixture.Files("login-*.json"));
        var probe = Assert.Single(fixture.Files("started-*.json"));
        Assert.False(BackendFixture.IsAlive(probe.GetProperty("pid").GetInt32(), probe.GetProperty("startTicks").GetInt64()));
    }

    [Fact]
    public async Task CancelledLoginReleasesTheProfileAndAllowsAnotherSignIn()
    {
        await using var fixture = new BackendFixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-account.json"), "{\"authenticated\":false}");
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        var pending = new HangingInteraction();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var login = auth.LoginAsync("cli", pending, cancellation.Token);

        await pending.CodeRequested.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
        Assert.False((await auth.GetStatusAsync(default)).IsAuthenticated);
        Assert.True((await auth.LoginAsync("cli", new Interaction("good-code"), default)).IsAuthenticated);
    }

    [Fact]
    public async Task SharedProviderProfileSharesSignInAcrossWorkspacesAndPropagatesLogout()
    {
        var sharedProfile = Path.Combine(Path.GetTempPath(), "dotcraft-agy-shared-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sharedProfile);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(sharedProfile, "fake-account.json"), "{\"authenticated\":false}");
            await using var workspaceA = new BackendFixture(profileRoot: sharedProfile);
            await using var workspaceB = new BackendFixture(profileRoot: sharedProfile);

            var authA = Assert.IsAssignableFrom<IProviderAuthenticator>(workspaceA.Provider);
            var authB = Assert.IsAssignableFrom<IProviderAuthenticator>(workspaceB.Provider);
            var usageA = Assert.IsAssignableFrom<IProviderUsageReader>(workspaceA.Provider);
            var usageB = Assert.IsAssignableFrom<IProviderUsageReader>(workspaceB.Provider);

            Assert.False((await authA.GetStatusAsync(default)).IsAuthenticated);
            Assert.False((await authB.GetStatusAsync(default)).IsAuthenticated);

            Assert.True((await authA.LoginAsync("cli", new Interaction("good-code"), default)).IsAuthenticated);
            Assert.True((await authB.GetStatusAsync(default)).IsAuthenticated);

            var chatA = workspaceA.Client.GetResponseAsync([new(ChatRole.User, "hello from A")]);
            var chatB = workspaceB.Client.GetResponseAsync([new(ChatRole.User, "hello from B")]);
            await Task.WhenAll(chatA, chatB);
            Assert.NotNull(await usageA.ReadAsync(default));
            Assert.NotNull(await usageB.ReadAsync(default));
            Assert.DoesNotContain(workspaceB.Files("started-*.json"),
                invocation => invocation.GetProperty("args")[0].GetString() == "usage");

            var sharedHome = Path.Combine(sharedProfile, "cli-profile");
            Assert.All(workspaceA.Files("started-*.json").Concat(workspaceB.Files("started-*.json")), invocation =>
                Assert.Equal(sharedHome, invocation.GetProperty("home").GetString()));

            await authB.LogoutAsync(default);
            Assert.False((await authA.GetStatusAsync(default)).IsAuthenticated);
            Assert.Null(await usageA.ReadAsync(default));
            Assert.All(workspaceA.ChatPids, pid => Assert.False(BackendFixture.IsAlive(pid)));
        }
        finally
        {
            if (Directory.Exists(sharedProfile))
                Directory.Delete(sharedProfile, true);
        }
    }

    [Fact]
    public async Task ConcurrentLoginAcrossWorkspacesReportsAccountBusyUntilReleased()
    {
        var sharedProfile = Path.Combine(Path.GetTempPath(), "dotcraft-agy-busy-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sharedProfile);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(sharedProfile, "fake-account.json"), "{\"authenticated\":false}");
            await using var workspaceA = new BackendFixture(profileRoot: sharedProfile);
            await using var workspaceB = new BackendFixture(profileRoot: sharedProfile);

            var authA = Assert.IsAssignableFrom<IProviderAuthenticator>(workspaceA.Provider);
            var authB = Assert.IsAssignableFrom<IProviderAuthenticator>(workspaceB.Provider);
            var pending = new HangingInteraction();
            using var cancelA = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var loginA = authA.LoginAsync("cli", pending, cancelA.Token);

            await pending.CodeRequested.Task.WaitAsync(cancelA.Token);
            var busy = await Assert.ThrowsAsync<ProviderAuthenticationException>(
                () => authB.LoginAsync("cli", new Interaction("good-code"), default));
            Assert.Equal(AntigravityProfile.AccountBusyCode, busy.Code);

            await cancelA.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loginA);

            Assert.True((await authB.LoginAsync("cli", new Interaction("good-code"), default)).IsAuthenticated);
            Assert.True((await authA.GetStatusAsync(default)).IsAuthenticated);
        }
        finally
        {
            if (Directory.Exists(sharedProfile))
                Directory.Delete(sharedProfile, true);
        }
    }

    [Fact]
    public async Task TransientUsageFailuresRecoverQuicklyAndRetainPriorSnapshot()
    {
        var clock = new ManualClock();
        await using var fixture = new BackendFixture(clock: clock);
        var usage = Assert.IsAssignableFrom<IProviderUsageReader>(fixture.Provider);
        var failFlag = Path.Combine(fixture.Root, "fake-usage-fail");
        System.Text.Json.JsonElement[] QuotaCalls() => fixture.Files("started-*.json")
            .Where(invocation => invocation.GetProperty("args")[0].GetString() == "usage").ToArray();

        await File.WriteAllTextAsync(failFlag, "1");
        Assert.Null(await usage.ReadAsync(default));
        Assert.Single(QuotaCalls());

        File.Delete(failFlag);
        Assert.Null(await usage.ReadAsync(default));
        Assert.Single(QuotaCalls());

        clock.Advance(TimeSpan.FromSeconds(11));
        var recovered = Assert.IsType<ProviderUsageSnapshot>(await usage.ReadAsync(default));
        Assert.Equal(80, recovered.Values["pool.gemini_5h.remaining"]);
        Assert.Equal(2, QuotaCalls().Length);

        clock.Advance(TimeSpan.FromMinutes(6));
        await File.WriteAllTextAsync(failFlag, "1");
        var retained = Assert.IsType<ProviderUsageSnapshot>(await usage.ReadAsync(default));
        Assert.Equal(80, retained.Values["pool.gemini_5h.remaining"]);
        Assert.Equal(3, QuotaCalls().Length);

        File.Delete(failFlag);
        clock.Advance(TimeSpan.FromSeconds(11));
        var refreshed = Assert.IsType<ProviderUsageSnapshot>(await usage.ReadAsync(default));
        Assert.Equal(80, refreshed.Values["pool.gemini_5h.remaining"]);
        Assert.Equal(4, QuotaCalls().Length);
    }

    [Fact]
    public async Task UsageQueriesCoalesceAndDoNotBlockBehindModelDiscovery()
    {
        await using var fixture = new BackendFixture();
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        var catalog = Assert.IsAssignableFrom<IModelCatalogProvider>(fixture.Provider);
        var usage = Assert.IsAssignableFrom<IProviderUsageReader>(fixture.Provider);

        Assert.True((await auth.GetStatusAsync(default)).IsAuthenticated);
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-usage-delay-ms.txt"), "250");
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-model-probe-hangs"), "1");

        using var modelCancel = new CancellationTokenSource();
        var hangingModels = catalog.FetchModelsAsync(fixture.Runtime, modelCancel.Token);
        var entered = Path.Combine(fixture.Root, "fake-model-probe-entered");
        var waitDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!File.Exists(entered) && DateTimeOffset.UtcNow < waitDeadline)
            await Task.Delay(25);
        Assert.True(File.Exists(entered));

        try
        {
            var results = await Task.WhenAll(usage.ReadAsync(default), usage.ReadAsync(default));
            Assert.All(results, snapshot => Assert.NotNull(snapshot));
            var quotaCalls = fixture.Files("started-*.json")
                .Where(invocation => invocation.GetProperty("args")[0].GetString() == "usage").ToArray();
            Assert.Single(quotaCalls);
        }
        finally
        {
            await modelCancel.CancelAsync();
            try { await hangingModels; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task TransientVersionProbeFailureIsNotPermanentlyCached()
    {
        await using var fixture = new BackendFixture();
        var auth = Assert.IsAssignableFrom<IProviderAuthenticator>(fixture.Provider);
        var failFlag = Path.Combine(fixture.Root, "fake-version-fail");

        await File.WriteAllTextAsync(failFlag, "1");
        Assert.False((await auth.GetStatusAsync(default)).IsAuthenticated);

        File.Delete(failFlag);
        Assert.True((await auth.GetStatusAsync(default)).IsAuthenticated);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    private sealed class Interaction(params string[] answers) : IProviderLoginInteraction
    {
        private readonly Queue<string> _answers = new(answers);
        public List<ProviderLoginPrompt> Prompts { get; } = [];
        public List<ProviderLoginEvent> Events { get; } = [];

        public ValueTask NotifyAsync(ProviderLoginEvent notification, CancellationToken cancellationToken)
        {
            Events.Add(notification);
            return ValueTask.CompletedTask;
        }

        public Task<string> PromptAsync(ProviderLoginPrompt prompt, CancellationToken cancellationToken)
        {
            Prompts.Add(prompt);
            return Task.FromResult(_answers.Dequeue());
        }
    }

    private sealed class HangingInteraction : IProviderLoginInteraction
    {
        public TaskCompletionSource CodeRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<ProviderLoginEvent> Events { get; } = [];

        public ValueTask NotifyAsync(ProviderLoginEvent notification, CancellationToken cancellationToken)
        {
            Events.Add(notification);
            return ValueTask.CompletedTask;
        }

        public async Task<string> PromptAsync(ProviderLoginPrompt prompt, CancellationToken cancellationToken)
        {
            CodeRequested.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return string.Empty;
        }
    }

    private sealed class DummyStore : IProviderCredentialStore
    {
        public Task<System.Text.Json.JsonElement?> ReadAsync(CancellationToken ct) => Task.FromResult<System.Text.Json.JsonElement?>(null);
        public Task<System.Text.Json.JsonElement?> ModifyAsync(Func<System.Text.Json.JsonElement?, CancellationToken, Task<System.Text.Json.JsonElement?>> update, CancellationToken ct) => Task.FromResult<System.Text.Json.JsonElement?>(null);
        public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
