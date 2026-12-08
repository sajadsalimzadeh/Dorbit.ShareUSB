namespace Dorbit.ShareUSB.Core;

/// <summary>A retained connection. Pause detaches USB; Resume reuses credentials held only in memory.</summary>
public sealed class PausableDeviceConnection : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly Func<CancellationToken, Action<string>, Task> run;
    private CancellationTokenSource? active;
    private bool disposed;
    private int generation;
    public Action<string>? StatusChanged { get; set; }
    public Task Completion { get; private set; } = Task.CompletedTask;

    public PausableDeviceConnection(Uri address, string busId, string? password)
        : this((ct, status) => new DeviceConnection(address, busId, password) { StatusChanged = status }.RunAsync(ct)) { }

    public PausableDeviceConnection(Func<CancellationToken, Action<string>, Task> run) => this.run = run;

    public async Task ResumeAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!Completion.IsCompleted) return;
            active?.Dispose(); active = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var version = ++generation;
            Completion = Run(active.Token, version);
        }
        finally { gate.Release(); }
    }
    private async Task Run(CancellationToken ct, int version)
    {
        try { await run(ct, text => { if (version == generation) StatusChanged?.Invoke(text); }); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException) { if (version == generation) StatusChanged?.Invoke($"Stopped: {e.Message}"); }
    }
    public async Task PauseAsync()
    {
        await gate.WaitAsync();
        try { await Stop(); }
        finally { gate.Release(); }
    }
    private async Task Stop()
    {
        ++generation;
        if (active is not null) await active.CancelAsync();
        await Completion;
        active?.Dispose(); active = null;
    }
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { if (disposed) return; disposed = true; await Stop(); StatusChanged = null; }
        finally { gate.Release(); }
    }
}
