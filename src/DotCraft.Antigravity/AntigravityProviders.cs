using DotCraft.Agents;
using DotCraft.Contributions;
using DotCraft.Sessions;

namespace DotCraft.Antigravity;

internal sealed class AntigravityProviders(AntigravitySettings settings, string dataRoot, string workspaceRoot, CancellationToken stopping)
    : IModelBackendSource, IModelBackend, ITurnLifecycleContributor, IAsyncDisposable
{
    private readonly CancellationTokenSource _stopping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    private readonly object _gate = new();
    private readonly Dictionary<string, (AntigravityBackend Backend, Task Supervisor)> _providers = new(StringComparer.Ordinal);

    public IModelBackend Backend => this;
    public ModelBackendDescriptor Descriptor => AntigravityBackend.ModelDescriptor;
    public CancellationToken Stopping => _stopping.Token;

    internal static string ProviderRoot(string workspaceRoot, string providerId) =>
        Path.Combine(Path.GetDirectoryName(workspaceRoot)!,
            AntigravityRequest.Hash(string.Join('\0', Path.GetFileName(workspaceRoot), providerId))[..32]);

    internal static string ProfileRoot(string dataRoot, string providerId) =>
        Path.Combine(dataRoot, "profiles",
            AntigravityRequest.Hash(providerId.Trim().ToLowerInvariant())[..32]);

    public IModelProvider CreateProvider(ModelBackendContext context)
    {
        var id = context.Runtime.ProviderId;
        lock (_gate)
        {
            Stopping.ThrowIfCancellationRequested();
            if (!_providers.TryGetValue(id, out var entry))
            {
                var backend = new AntigravityBackend(
                    settings,
                    ProviderRoot(workspaceRoot, id),
                    Stopping,
                    profileRoot: ProfileRoot(dataRoot, id));
                entry = (backend, backend.SuperviseAsync(Stopping));
                _providers.Add(id, entry);
            }
            return entry.Backend.CreateProvider(context);
        }
    }

    public async Task OnTurnEndedAsync(TurnLifecycleContext context, CancellationToken cancellationToken = default)
    {
        AntigravityBackend[] backends;
        lock (_gate) backends = _providers.Values.Select(entry => entry.Backend).ToArray();
        foreach (var backend in backends)
            await backend.OnTurnEndedAsync(context, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        (AntigravityBackend Backend, Task Supervisor)[] entries;
        lock (_gate)
        {
            entries = _providers.Values.ToArray();
            _providers.Clear();
        }
        try { await Task.WhenAll(entries.Select(entry => StopAsync(entry.Backend, entry.Supervisor))); }
        finally { _stopping.Dispose(); }
    }

    private static async Task StopAsync(AntigravityBackend backend, Task supervisor)
    {
        try { await supervisor; }
        finally { await backend.DisposeAsync(); }
    }
}
