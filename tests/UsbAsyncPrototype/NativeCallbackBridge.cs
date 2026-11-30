using System.Buffers;
using System.Runtime.InteropServices;

namespace UsbAsyncPrototype;

// Test-only bridge: actual native allocation, pin and unmanaged callback ABI.
// Synthetic Start/Invoke remain separate from explicit hardware StartNative.
// Native submission requires a claimed device and a running event pump.
internal sealed class NativeCallbackBridge
{
    private const string Library="usb-prototype-abi";
    // LIBUSB_CALL is WINAPI on Windows and the platform default elsewhere.
    // The C shim exports ordinary Cdecl entry points independently.
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void Callback(IntPtr transfer);
    private static readonly Callback callback=OnNativeCompletion;
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern IntPtr usb_test_prepare(IntPtr buffer,int length,byte endpoint,uint timeout,Callback callback,IntPtr userData);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern void usb_test_free(IntPtr transfer);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_match(IntPtr transfer,byte[] expected,int length);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern void usb_test_get_completion(IntPtr transfer,out IntPtr userData,out int status,out int actual);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_invoke(IntPtr transfer,int status,int actual,byte[] data,int dataLength);

    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_submit(IntPtr transfer,IntPtr device);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_cancel(IntPtr transfer);

    private MemoryHandle pin;
    private GCHandle root;
    private IntPtr native;
    private int invoked,releases;
    private bool submitted;
    internal int Releases => Volatile.Read(ref releases);
    internal int? NativeSubmitCode { get; private set; }
    internal TransferLifetime Lifetime { get; }

    internal unsafe NativeCallbackBridge(Memory<byte> buffer,byte endpoint,int timeout)
    {
        if(buffer.IsEmpty||timeout<=0) throw new ArgumentOutOfRangeException(nameof(buffer));
        Lifetime=new(Release);
        try
        {
            pin=buffer.Pin();
            root=GCHandle.Alloc(this);
            native=usb_test_prepare((IntPtr)pin.Pointer,buffer.Length,endpoint,(uint)timeout,callback,GCHandle.ToIntPtr(root));
            if(native==IntPtr.Zero) throw new OutOfMemoryException("Fixture native transfer allocation");
        }
        catch { Release();throw; }
    }

    internal void Start(PendingTransferRegistry registry,bool succeed=true)
    {
        if(!registry.TryRegister(Lifetime,()=>CancelResult.NotFound))
        {
            Lifetime.RequestCancel(()=>CancelResult.NotFound);
            throw new IOException("Closed registry");
        }
        // Close before Start rejects submission through the lifetime model.
        Lifetime.Start(()=>succeed);
        submitted=succeed;
    }

    // Registry keeps the connection alive through terminal cleanup.
    // Native submit/cancel and callback are serialized by TransferLifetime.
    // Do not reuse this transfer for another submission.
    internal void StartNative(PendingTransferRegistry registry,IntPtr device)
    {
        if(!registry.TryRegister(Lifetime,()=>usb_test_cancel(native) switch
        {
            0=>CancelResult.Accepted,
            -5=>CancelResult.NotFound,
            _=>CancelResult.Failed
        }))
        {
            Lifetime.RequestCancel(()=>CancelResult.NotFound);
            throw new IOException("Closed registry");
        }
        Lifetime.Start(()=>
        {
            NativeSubmitCode=usb_test_submit(native,device);
            return NativeSubmitCode==0;
        });
    }

    internal bool Matches(byte[] expected) =>
        submitted&&Volatile.Read(ref invoked)==0&&usb_test_match(native,expected,expected.Length)==1;

    internal void Invoke(int status,int bytes,byte[]? data=null)
    {
        if(!submitted||Interlocked.Exchange(ref invoked,1)!=0)
            throw new InvalidOperationException("Fixture callback already issued or not submitted.");
        data??=Array.Empty<byte>();
        // Native callback owns cleanup; native pointer is not used again.
        if(usb_test_invoke(native,status,bytes,data,data.Length)!=1)
            throw new InvalidOperationException("Invalid fixture completion.");
    }

    private static void OnNativeCompletion(IntPtr transfer)
    {
        try
        {
            usb_test_get_completion(transfer,out var userData,out int status,out int actual);
            var owner=(NativeCallbackBridge)GCHandle.FromIntPtr(userData).Target!;
            var mapped=status switch
            {
                0=>TransferStatus.Completed,
                1=>TransferStatus.Error,
                2=>TransferStatus.TimedOut,
                3=>TransferStatus.Cancelled,
                4=>TransferStatus.Stall,
                5=>TransferStatus.NoDevice,
                6=>TransferStatus.Overflow,
                _=>TransferStatus.Error
            };
            if(!owner.Lifetime.Complete(mapped,actual))
                throw new InvalidOperationException("Unexpected duplicate native callback");
        }
        catch(Exception ex)
        {
            // This is a test harness: fail the test process rather than
            // unwind a managed exception across an unmanaged callback.
            Environment.FailFast("USB fixture native callback failed",ex);
        }
    }

    private void Release()
    {
        if(native!=IntPtr.Zero){usb_test_free(native);native=IntPtr.Zero;}
        if(root.IsAllocated)root.Free();
        pin.Dispose();
        Interlocked.Increment(ref releases);
    }
}
