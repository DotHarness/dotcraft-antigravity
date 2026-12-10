using System.Text.Json;
using DotCraft.Agents;
using DotCraft.Configuration;
using DotCraft.Plugins;
using DotCraft.Runtime;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class AntigravityPluginHostTests
{
    [Fact]
    public async Task PackagedBackendUsesSeparateProfilesForTwoConfiguredProviders()
    {
        var root = Path.Combine(Path.GetTempPath(), "antigravity-plugin-host-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        var userData = Path.Combine(root, "user-data");
        const string id = "antigravity";
        CopyPackagedPlugin(workspace, id);
        var destination = Path.Combine(workspace, ".craft", "plugins", id);

        var parsed = PluginManifestParser.Load(destination);
        Assert.NotNull(parsed.Manifest?.Dotnet);
        Assert.DoesNotContain(parsed.Diagnostics, d => d.Severity == PluginDiagnosticSeverity.Error);

        Directory.CreateDirectory(userData);
        await File.WriteAllTextAsync(
            Path.Combine(userData, PluginConfigStore.FileName),
            JsonSerializer.Serialize(new Dictionary<string, object> { [id] = new { executablePath = BackendFixture.Executable } }));

        var config = new AppConfig
        {
            GlobalConfigPath = Path.Combine(userData, "config.json"),
            Providers = new() { ["ag"] = new() { BackendId = id }, ["ag2"] = new() { BackendId = id } }
        };

        var host = BuildHost(config, workspace, userData);
        try
        {
            await StartAndEnableAsync(host, id);
            var runtime = host.Services.GetRequiredService<IDotNetExtensionRuntimeCoordinator>();

            var resolver = host.Services.GetRequiredService<ModelBackendResolver>();
            var descriptor = Assert.Single(resolver.GetBackends(), b => b.Id == id);
            Assert.Equal("Antigravity", descriptor.DisplayName);
            Assert.Single(descriptor.AuthenticationMethods, m => m.Id == "cli" && m.Kind == "cli");

            await CheckProviderIsolationAsync(host.Services, config, resolver);

            await runtime.SetEnabledAsync(id, false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (runtime.Snapshot.Plugins.Single(p => p.PluginId == id).State != DotNetExtensionRuntimeState.Stopped)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(100, timeout.Token);
            }
            Assert.Equal(0, runtime.Snapshot.Plugins.Single(p => p.PluginId == id).LeakedGenerations);

            var dataRoot = AntigravitySessions.WorkspaceRoot(Path.Combine(userData, "plugin-data", id), workspace);
            var firstRoot = AntigravityProviders.ProviderRoot(dataRoot, "ag");
            var secondRoot = AntigravityProviders.ProviderRoot(dataRoot, "ag2");
            Assert.Single(Directory.GetFiles(firstRoot, "logout-*.json"));
            Assert.Empty(Directory.GetFiles(secondRoot, "logout-*.json"));
        }
        finally
        {
            await StopAndDisposeHostAsync(host);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PackagedBackendSharesProviderProfileAcrossTwoWorkspaces()
    {
        var root = Path.Combine(Path.GetTempPath(), "antigravity-plugin-shared-host-" + Guid.NewGuid().ToString("N"));
        var workspaceA = Path.Combine(root, "workspace-a");
        var workspaceB = Path.Combine(root, "workspace-b");
        var userData = Path.Combine(root, "user-data");
        const string id = "antigravity";

        CopyPackagedPlugin(workspaceA, id);
        CopyPackagedPlugin(workspaceB, id);

        Directory.CreateDirectory(userData);
        await File.WriteAllTextAsync(
            Path.Combine(userData, PluginConfigStore.FileName),
            JsonSerializer.Serialize(new Dictionary<string, object> { [id] = new { executablePath = BackendFixture.Executable } }));

        var profileRoot = AntigravityProviders.ProfileRoot(Path.Combine(userData, "plugin-data", id), "ag");
        Directory.CreateDirectory(profileRoot);
        await File.WriteAllTextAsync(Path.Combine(profileRoot, "fake-account.json"), "{\"authenticated\":false}");

        var config = new AppConfig
        {
            GlobalConfigPath = Path.Combine(userData, "config.json"),
            Providers = new() { ["ag"] = new() { BackendId = id } }
        };

        var hostA = BuildHost(config, workspaceA, userData);
        var hostB = BuildHost(config, workspaceB, userData);
        try
        {
            await StartAndEnableAsync(hostA, id);
            await StartAndEnableAsync(hostB, id);

            var authA = GetAuthenticator(hostA, config, "ag");
            var authB = GetAuthenticator(hostB, config, "ag");

            Assert.False((await authA.GetStatusAsync(default)).IsAuthenticated);
            Assert.False((await authB.GetStatusAsync(default)).IsAuthenticated);

            var signedIn = await authA.LoginAsync("cli", new CodeInteraction("good-code"), default);
            Assert.True(signedIn.IsAuthenticated);
            Assert.True((await authB.GetStatusAsync(default)).IsAuthenticated);

            using var clientA = hostA.Services.GetRequiredService<ChatClientRegistry>().GetChatClient(config, "ag", "gemini-4-neon");
            using var clientB = hostB.Services.GetRequiredService<ChatClientRegistry>().GetChatClient(config, "ag", "gemini-4-neon");
            var replies = await Task.WhenAll(
                clientA.GetResponseAsync([new(ChatRole.User, "hello A")]).WaitAsync(TimeSpan.FromSeconds(15)),
                clientB.GetResponseAsync([new(ChatRole.User, "hello B")]).WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.All(replies, reply => Assert.Equal(ChatFinishReason.Stop, reply.FinishReason));

            await authB.LogoutAsync(default);
            Assert.False((await authA.GetStatusAsync(default)).IsAuthenticated);
        }
        finally
        {
            await StopAndDisposeHostAsync(hostA);
            await StopAndDisposeHostAsync(hostB);
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static void CopyPackagedPlugin(string workspace, string id)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "antigravity-plugin");
        var destination = Path.Combine(workspace, ".craft", "plugins", id);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var path = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(file, path);
        }
    }

    private static IHost BuildHost(AppConfig config, string workspace, string userData)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddDotCraftRuntime(new() { Config = config, WorkspacePath = workspace, UserDataPath = userData });
        builder.Services.AddSingleton<IConfigSchemaProvider>(new EmptySchema());
        builder.Services.AddSingleton<IConfigDescriptorRegistry>(new EmptySchema());
        return builder.Build();
    }

    private static async Task StartAndEnableAsync(IHost host, string id)
    {
        await host.StartAsync();
        var runtime = host.Services.GetRequiredService<IDotNetExtensionRuntimeCoordinator>();
        await runtime.TrustAsync(id);
        await runtime.SetEnabledAsync(id, true);
        var active = Assert.Single(runtime.Snapshot.Plugins, p => p.PluginId == id);
        Assert.True(active.State == DotNetExtensionRuntimeState.Active, string.Join(" | ", active.Blockers.Select(b => b.Message)));
    }

    private static IProviderAuthenticator GetAuthenticator(IHost host, AppConfig config, string providerId)
    {
        var resolver = host.Services.GetRequiredService<ModelBackendResolver>();
        return Assert.IsAssignableFrom<IProviderAuthenticator>(resolver
            .Resolve(ModelProviderResolver.ResolveProvider(config, providerId))
            .GetService(typeof(IProviderAuthenticator)));
    }

    private static async Task StopAndDisposeHostAsync(IHost host)
    {
        await host.StopAsync();
        await ((IAsyncDisposable)host).DisposeAsync();
    }

    private sealed class CodeInteraction(string code) : IProviderLoginInteraction
    {
        public ValueTask NotifyAsync(ProviderLoginEvent notification, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public Task<string> PromptAsync(ProviderLoginPrompt prompt, CancellationToken cancellationToken) => Task.FromResult(code);
    }

    private static async Task CheckProviderIsolationAsync(IServiceProvider services, AppConfig config, ModelBackendResolver resolver)
    {
        var clients = services.GetRequiredService<ChatClientRegistry>();
        using var client = clients.GetChatClient(config, "ag", "gemini-4-neon");
        Assert.Equal(ModelSteeringMode.AtNextBoundary, client.GetService<ModelSteeringPolicy>()?.Mode);
        var result = await client.GetResponseAsync([new(ChatRole.User, "hello")]).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ChatFinishReason.Stop, result.FinishReason);

        IProviderAuthenticator Auth(string providerId) => Assert.IsAssignableFrom<IProviderAuthenticator>(resolver
            .Resolve(ModelProviderResolver.ResolveProvider(config, providerId)).GetService(typeof(IProviderAuthenticator)));
        var first = Auth("ag");
        var second = Auth("ag2");
        Assert.True((await second.GetStatusAsync(default)).IsAuthenticated);
        await first.LogoutAsync(default);
        Assert.False((await first.GetStatusAsync(default)).IsAuthenticated);
        Assert.True((await second.GetStatusAsync(default)).IsAuthenticated);
    }

    private sealed class EmptySchema : IConfigSchemaProvider, IConfigDescriptorRegistry
    {
        public IReadOnlyList<ConfigSchemaSection> GetConfigSchema() => [];
        public IReadOnlyList<ConfigFieldDescriptor> Fields => [];
    }
}
