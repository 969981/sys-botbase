namespace UsbAsyncPrototype;

// Test-only registry. Register BEFORE Start. A registered lifetime can be
// cancelled before submission; the driver must not submit it afterwards.
// Completion is the cleanup-owned terminal task, not a cancellation request.
// Closing is irreversible: a new connection needs a new registry.
internal sealed class PendingTransferRegistry
{
    private readonly object gate=new();
    private readonly Dictionary<TransferLifetime,Func<CancelResult>> pending=new();
    private readonly TaskCompletionSource drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool closing, cancellationDispatchComplete;
    private int cancellationErrors;

    internal int PendingCount { get { lock(gate) return pending.Count; } }
    internal bool IsClosing { get { lock(gate) return closing; } }
    internal int CancellationErrors => Volatile.Read(ref cancellationErrors);

    internal bool TryRegister(TransferLifetime lifetime,Func<CancelResult> cancel)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(cancel);
        lock(gate)
        {
            if(closing) return false;
            if(!pending.TryAdd(lifetime,cancel))
                throw new InvalidOperationException("Transfer already registered.");
        }
        // No registry lock is held across a native driver action or await.
        _=ObserveCompletion(lifetime);
        return true;
    }

    private async Task ObserveCompletion(TransferLifetime lifetime)
    {
        // TransferLifetime.Completion settles successfully only after release.
        // A faulted cleanup is not proof of drain: retain the entry.
        try { await lifetime.Completion.ConfigureAwait(false); }
        catch { return; }
        lock(gate)
        {
            pending.Remove(lifetime);
            TryPublishDrain();
        }
    }

    internal Task BeginClose()
    {
        KeyValuePair<TransferLifetime,Func<CancelResult>>[] snapshot;
        lock(gate)
        {
            if(closing) return drained.Task;
            closing=true;
            snapshot=pending.ToArray();
        }
        // Close may race completion; RequestCancel owns the transfer lock.
        // Even failed/not-found cancellation does not remove an entry.
        // Driver cancellation must be nonblocking (not await completion).
        try
        {
            foreach(var entry in snapshot)
            {
                try { if(entry.Key.RequestCancel(entry.Value)==CancelResult.Failed) Interlocked.Increment(ref cancellationErrors); }
                catch { Interlocked.Increment(ref cancellationErrors); }
            }
        }
        finally
        {
            lock(gate)
            {
                cancellationDispatchComplete=true;
                TryPublishDrain();
            }
        }
        return drained.Task;
    }

    private void TryPublishDrain()
    {
        if(closing&&cancellationDispatchComplete&&pending.Count==0)
            drained.TrySetResult();
    }

    // Timeout/cancellation only abandons this caller's WAIT, not native I/O.
    // Keep interface, handles and event pump alive until BeginClose settles.
    internal Task WaitForDrainAsync(TimeSpan timeout,CancellationToken token=default)
    {
        lock(gate)
        {
            if(!closing) throw new InvalidOperationException("BeginClose first.");
        }
        return drained.Task.WaitAsync(timeout,token);
    }
}
