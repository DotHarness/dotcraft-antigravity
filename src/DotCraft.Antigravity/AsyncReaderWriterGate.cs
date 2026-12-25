namespace DotCraft.Antigravity;

internal sealed class AsyncReaderWriterGate
{
    private readonly object _gate = new();
    private int _readers;
    private bool _writerActive;
    private readonly Queue<Waiter> _waitingReaders = new();
    private readonly Queue<Waiter> _waitingWriters = new();

    public Task<IDisposable> EnterReadAsync(CancellationToken ct = default)
    {
        Waiter waiter;
        lock (_gate)
        {
            DrainCanceledWritersLocked();
            if (!_writerActive && _waitingWriters.Count == 0)
            {
                _readers++;
                return Task.FromResult<IDisposable>(new Lease(this, isWrite: false));
            }
            if (ct.IsCancellationRequested)
                return Task.FromCanceled<IDisposable>(ct);

            waiter = new Waiter(isWrite: false);
            _waitingReaders.Enqueue(waiter);
        }

        RegisterCancellation(waiter, ct);
        return waiter.Completion.Task;
    }

    public Task<IDisposable> EnterWriteAsync(CancellationToken ct = default)
    {
        Waiter waiter;
        lock (_gate)
        {
            if (!_writerActive && _readers == 0)
            {
                _writerActive = true;
                return Task.FromResult<IDisposable>(new Lease(this, isWrite: true));
            }
            if (ct.IsCancellationRequested)
                return Task.FromCanceled<IDisposable>(ct);

            waiter = new Waiter(isWrite: true);
            _waitingWriters.Enqueue(waiter);
        }

        RegisterCancellation(waiter, ct);
        return waiter.Completion.Task;
    }

    private void RegisterCancellation(Waiter waiter, CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
            return;

        var registration = ct.Register(static state =>
        {
            var (owner, target, token) = ((AsyncReaderWriterGate, Waiter, CancellationToken))state!;
            owner.CancelWaiter(target, token);
        }, (this, waiter, ct));

        var disposeNow = false;
        lock (_gate)
        {
            if (waiter.Granted || waiter.Canceled)
                disposeNow = true;
            else
                waiter.Registration = registration;
        }

        if (disposeNow)
            registration.Dispose();
    }

    private void CancelWaiter(Waiter waiter, CancellationToken ct)
    {
        CancellationTokenRegistration registration;
        List<(Waiter Waiter, CancellationTokenRegistration Registration)>? toWake = null;
        lock (_gate)
        {
            if (waiter.Granted || waiter.Canceled)
                return;

            waiter.Canceled = true;
            registration = waiter.Registration;
            waiter.Registration = default;
            if (waiter.IsWrite)
                toWake = PumpLocked();
        }

        registration.Dispose();
        waiter.Completion.TrySetCanceled(ct);
        Wake(toWake);
    }

    private void Release(bool isWrite)
    {
        List<(Waiter Waiter, CancellationTokenRegistration Registration)>? toWake;
        lock (_gate)
        {
            if (isWrite)
                _writerActive = false;
            else
                _readers--;
            toWake = PumpLocked();
        }

        Wake(toWake);
    }

    private void DrainCanceledWritersLocked()
    {
        while (_waitingWriters.Count > 0 && _waitingWriters.Peek().Canceled)
            _waitingWriters.Dequeue();
    }

    private List<(Waiter Waiter, CancellationTokenRegistration Registration)>? PumpLocked()
    {
        if (_writerActive)
            return null;

        DrainCanceledWritersLocked();
        if (_waitingWriters.Count > 0)
        {
            if (_readers == 0)
            {
                var writer = _waitingWriters.Dequeue();
                writer.Granted = true;
                _writerActive = true;
                var reg = writer.Registration;
                writer.Registration = default;
                return [(writer, reg)];
            }
            return null;
        }

        List<(Waiter Waiter, CancellationTokenRegistration Registration)>? woken = null;
        while (_waitingReaders.Count > 0)
        {
            var reader = _waitingReaders.Dequeue();
            if (reader.Canceled)
                continue;
            reader.Granted = true;
            _readers++;
            var reg = reader.Registration;
            reader.Registration = default;
            (woken ??= []).Add((reader, reg));
        }
        return woken;
    }

    private void Wake(List<(Waiter Waiter, CancellationTokenRegistration Registration)>? waiters)
    {
        if (waiters is null)
            return;

        foreach (var (waiter, registration) in waiters)
        {
            registration.Dispose();
            waiter.Completion.TrySetResult(new Lease(this, waiter.IsWrite));
        }
    }

    private sealed class Waiter(bool isWrite)
    {
        public bool IsWrite { get; } = isWrite;
        public bool Granted { get; set; }
        public bool Canceled { get; set; }
        public CancellationTokenRegistration Registration { get; set; }
        public TaskCompletionSource<IDisposable> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Lease(AsyncReaderWriterGate owner, bool isWrite) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.Release(isWrite);
        }
    }
}
