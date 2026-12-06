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
        var source = Path.Combine(AppContext.BaseDirectory, "antigravity-plugin");
        var destination = Path.Combine(workspace, ".craft", "plugins", id);

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var path = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(file, path);
        }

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

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddDotCraftRuntime(new() { Config = config, WorkspacePath = workspace, UserDataPath = userData });
        builder.Services.AddSingleton<IConfigSchemaProvider>(new EmptySchema());
        builder.Services.AddSingleton<IConfigDescriptorRegistry>(new EmptySchema());

        var host = builder.Build();
        try
        {
            await host.StartAsync();
            var runtime = host.Services.GetRequiredService<IDotNetExtensionRuntimeCoordinator>();
            await runtime.TrustAsync(id);
            await runtime.SetEnabledAsync(id, true);

            var active = Assert.Single(runtime.Snapshot.Plugins, p => p.PluginId == id);
            Assert.True(active.State == DotNetExtensionRuntimeState.Active, string.Join(" | ", active.Blockers.Select(b => b.Message)));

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
            await host.StopAsync();
            await ((IAsyncDisposable)host).DisposeAsync();
            Directory.Delete(root, true);
        }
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
