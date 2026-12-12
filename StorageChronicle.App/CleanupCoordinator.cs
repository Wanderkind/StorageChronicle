using System.Diagnostics;

namespace StorageChronicle.App;

/// <summary>
/// Allows one DiskJanitor operation (preview, approval preview or cleanup) at a time across all
/// drive tabs. The engine's own cross-process mutex still guards against scheduled runs and other
/// app instances; this coordinator keeps this window's actions consistent and supports closing.
/// </summary>
internal static class CleanupCoordinator
{
    private static Operation? _active;

    public static event EventHandler? Changed;

    public static Operation? Active => _active;
    public static bool IsBusy => _active is not null;

    public static Operation? TryBegin(string owner, string description, bool destructive)
    {
        if (_active is not null)
            return null;
        _active = new Operation(owner, description, destructive);
        Changed?.Invoke(null, EventArgs.Empty);
        return _active;
    }

    public static Task WhenIdle() => _active?.Completion ?? Task.CompletedTask;

    internal static void End(Operation operation)
    {
        if (!ReferenceEquals(_active, operation))
            return;
        _active = null;
        operation.Complete();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    internal sealed class Operation : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stopwatch _stopping = new();

        internal Operation(string owner, string description, bool destructive)
        {
            Owner = owner;
            Description = description;
            Destructive = destructive;
        }

        public string Owner { get; }
        public string Description { get; }
        public bool Destructive { get; }
        public CancellationToken Token => _cancellation.Token;
        public Task Completion => _completion.Task;
        public bool StopRequested => _cancellation.IsCancellationRequested;
        public TimeSpan StoppingFor => _stopping.Elapsed;

        public void RequestStop()
        {
            if (_cancellation.IsCancellationRequested)
                return;
            _stopping.Start();
            _cancellation.Cancel();
            Changed?.Invoke(null, EventArgs.Empty);
        }

        internal void Complete() => _completion.TrySetResult();

        public void Dispose()
        {
            End(this);
            _cancellation.Dispose();
        }
    }
}
