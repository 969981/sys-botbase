namespace UsbAsyncPrototype;

internal enum TransferStatus { Completed, TimedOut, NoDevice, Cancelled, SubmitFailed, Error, Stall, Overflow }
internal enum CancelResult { Accepted, NotFound, Failed }
internal readonly record struct TransferOutcome(TransferStatus Status, int Bytes, bool CancelRequested);

// Test-only lifecycle model. The driver contract is deliberately explicit:
// Submit(false) means no native callback will occur. Cancel never transfers
// ownership back. Complete means native I/O no longer accesses the buffer.
// Driver functions return status, not exceptions with ambiguous ownership.
// Release models native free/unpin and must finish before publishing Task.
// No LibUsbDotNet internals or hardware are invoked here.
internal sealed class TransferLifetime(Action release)
{
    private readonly object gate = new();
    private readonly TaskCompletionSource<TransferOutcome> completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool started, cancelRequested, released;
    private int driverDepth;
    private TransferOutcome? terminal;
    internal Task<TransferOutcome> Completion => completion.Task;

    internal void Start(Func<bool> submit)
    {
        lock(gate)
        {
            if(started || terminal.HasValue) throw new InvalidOperationException("Already started or cancelled.");
            started=true;
            driverDepth++;
            try
            {
                if(!submit())
                {
                    if(terminal.HasValue) throw new InvalidOperationException("Driver violated failed-submit contract.");
                    terminal=new(TransferStatus.SubmitFailed,0,cancelRequested);
                }
            }
            finally { driverDepth--; Finish(); }
        }
    }

    internal CancelResult? RequestCancel(Func<CancelResult> cancel)
    {
        lock(gate)
        {
            if(terminal.HasValue || cancelRequested) return null;
            cancelRequested=true;
            if(!started)
            {
                terminal=new(TransferStatus.Cancelled,0,true);
                Finish();
                return null;
            }
            driverDepth++;
            try { return cancel(); }
            finally { driverDepth--; Finish(); }
        }
    }

    internal bool Complete(TransferStatus status,int bytes)
    {
        lock(gate)
        {
            if(!started || terminal.HasValue) return false;
            if(status==TransferStatus.SubmitFailed || bytes<0)
                throw new ArgumentOutOfRangeException(nameof(status));
            terminal=new(status,bytes,cancelRequested);
            Finish();
            return true;
        }
    }

    private void Finish()
    {
        // Also handle an inline callback during submission/cancel: release
        // only after the driver call returns, not while it may use the handle.
        if(!terminal.HasValue || driverDepth!=0 || released) return;
        released=true;
        release();
        completion.SetResult(terminal.Value);
    }
}
