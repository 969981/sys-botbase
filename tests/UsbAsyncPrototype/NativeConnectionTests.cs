using System.Runtime.InteropServices;

namespace UsbAsyncPrototype;

// Connection shutdown coordinator, still test-only. It does not own physical
// device acquisition yet. Driver callbacks must be nonblocking and cleanup
// must not proceed to a later step after an earlier step throws.
internal sealed class ConnectionDrain(PendingTransferRegistry registry,
    Action stopPump,Action releaseInterface,Action closeDevice,Action freeContext)
{
    private readonly object gate=new();
    private TaskCompletionSource? closed;
    internal Task BeginClose()
    {
        TaskCompletionSource completion;
        lock(gate)
        {
            if(closed is not null) return closed.Task;
            closed=completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _=CloseCore(completion);
        return completion.Task;
    }
    private async Task CloseCore(TaskCompletionSource completion)
    {
        try
        {
            await registry.BeginClose().ConfigureAwait(false);
            // Stop/join the pump only after every cleanup-owned completion.
            stopPump();
            releaseInterface();
            closeDevice();
            freeContext();
            completion.SetResult();
        }
        catch(Exception ex) { completion.SetException(ex); }
    }
}

internal static class NativeConnectionTests
{
    private const string Library="usb-prototype-abi";
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_descriptor_fixture();
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_context_create(out IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern void usb_test_context_free(IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_connect(IntPtr context,uint port,out IntPtr device);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_disconnect(IntPtr device);

    private static void Check(bool ok,string message)
    {
        if(!ok)throw new Exception(message);
    }

    internal static async Task Run()
    {
        Check(usb_test_descriptor_fixture()==8,"endpoint descriptor fixture");
        Check(usb_test_context_create(out var context)==0&&context!=IntPtr.Zero,"no-discovery context");
        try
        {
            for(uint port=1;port<=32;port++)
            {
                int code=usb_test_connect(context,port,out var device);
                // A no-discovery context cannot expose a physical device.
                Check(device==IntPtr.Zero&&(code==-5||code==-12),$"Unexpected no-device connection {code}");
            }
            Check(usb_test_connect(context,0,out _)==-2,"invalid port");
            Check(usb_test_connect(context,256,out _)==-2,"invalid port");
            Check(usb_test_disconnect(IntPtr.Zero)==-2,"invalid disconnect");
        }
        finally {usb_test_context_free(context);}
        Console.WriteLine("USB native connection: 8 descriptor fixtures, 32 no-discovery port attempts and 3 invalid input checks passed (no device opened).");

        var registry=new PendingTransferRegistry();
        var order=new List<string>();
        var pending=new TransferLifetime(()=>order.Add("transfer"));
        Check(registry.TryRegister(pending,()=>CancelResult.NotFound),"register");
        pending.Start(()=>true);
        var connection=new ConnectionDrain(registry,()=>order.Add("pump"),()=>order.Add("interface"),
            ()=>order.Add("device"),()=>order.Add("context"));
        var close=connection.BeginClose();
        Check(ReferenceEquals(close,connection.BeginClose())&&!close.IsCompleted&&order.Count==0,"early teardown");
        try
        {
            await close.WaitAsync(TimeSpan.Zero);
            throw new Exception("expected timeout");
        }
        catch(TimeoutException){}
        Check(order.Count==0&&!close.IsCompleted,"timeout tore down resources");
        pending.Complete(TransferStatus.Cancelled,0);
        await close.WaitAsync(TimeSpan.FromSeconds(5));
        Check(order.SequenceEqual(new[]{"transfer","pump","interface","device","context"}),"teardown order");

        // An unsuccessful pump join must not release interface or context.
        var failedRegistry=new PendingTransferRegistry();
        int later=0;
        var failed=new ConnectionDrain(failedRegistry,()=>throw new IOException("pump did not join"),
            ()=>later++,()=>later++,()=>later++);
        try {await failed.BeginClose();throw new Exception("expected failed shutdown");}
        catch(IOException){}
        Check(later==0,"cleanup continued after pump failure");
        Console.WriteLine("USB connection drain: pending completion, shared close, timeout retention, ordered shutdown and failed pump protection passed (simulated teardown).");
    }
}
