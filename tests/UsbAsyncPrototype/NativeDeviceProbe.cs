using System.Runtime.InteropServices;
using System.Text;

namespace UsbAsyncPrototype;

// Explicit manual Linux probe. Not packaged in the production DLL.
// Only getVersion, no game memory access or write command.
internal static class NativeDeviceProbe
{
    private const string Library="usb-prototype-abi";
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_context_discover(out IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_connect(IntPtr context,uint port,out IntPtr device);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_disconnect(IntPtr device);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_pump(IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern void usb_test_interrupt(IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern void usb_test_context_free(IntPtr context);

    internal static async Task Run(uint port)
    {
        if(!OperatingSystem.IsLinux()||port is 0 or >255)
            throw new ArgumentOutOfRangeException(nameof(port),"Linux probe, port 1..255");
        if(usb_test_context_discover(out var context)!=0||context==IntPtr.Zero)
            throw new IOException("Native context creation failed");
        int connected=usb_test_connect(context,port,out var device);
        if(connected!=0||device==IntPtr.Zero)
        {
            usb_test_context_free(context);
            throw new IOException($"Native connection failed: {connected}");
        }
        var registry=new PendingTransferRegistry();
        int stop=0,pumpError=0,disconnectError=0;
        var pump=new Thread(()=>
        {
            while(Volatile.Read(ref stop)==0)
            {
                int code=usb_test_pump(context);
                if(code!=0&&code!=-10)
                {
                    Volatile.Write(ref pumpError,code);
                    return;
                }
            }
        }){IsBackground=true,Name="USB device probe event pump"};
        bool started=false;
        var close=new ConnectionDrain(registry,()=>
        {
            Volatile.Write(ref stop,1);
            if(started)
            {
                usb_test_interrupt(context);
                if(!pump.Join(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Pump not joined; device/context retained");
            }
        },()=>{},()=>{disconnectError=usb_test_disconnect(device);},()=>usb_test_context_free(context));

        async Task<int> Transfer(Memory<byte> memory,int timeout,byte endpoint)
        {
            if(registry.IsClosing)throw new IOException("Connection closing");
            if(Volatile.Read(ref pumpError)!=0)throw new IOException("Event pump failed");
            var op=new NativeCallbackBridge(memory,endpoint,timeout);
            op.StartNative(registry,device);
            var outcome=await op.Lifetime.Completion.ConfigureAwait(false);
            if(outcome.Status!=TransferStatus.Completed||outcome.CancelRequested||
                outcome.Bytes<0||outcome.Bytes>memory.Length)
                throw new IOException($"Native transfer {outcome.Status}, submit={op.NativeSubmitCode}, bytes={outcome.Bytes}");
            return outcome.Bytes;
        }

        Task<byte[]>? exchange=null;
        using var cancel=new CancellationTokenSource();
        ConsoleCancelEventHandler handler=(_,e)=>{e.Cancel=true;cancel.Cancel();};
        Console.CancelKeyPress+=handler;
        try
        {
            pump.Start();started=true;
            var frame=new FrameSession((b,t)=>Transfer(b,t,1),(b,t)=>Transfer(b,t,0x81));
            exchange=frame.ExchangeAsync(Encoding.ASCII.GetBytes("getVersion"),cancel.Token);
            // This deadline abandons only the outer wait; the finally block
            // still closes admission and drains native completions.
            byte[] result=await exchange.WaitAsync(TimeSpan.FromSeconds(20),cancel.Token).ConfigureAwait(false);
            if(result.Length is <1 or >256)throw new IOException("Unexpected getVersion response length");
            Console.WriteLine($"Native USB getVersion: {Encoding.UTF8.GetString(result).TrimEnd('\0','\r','\n')}; bytes={result.Length}");
        }
        finally
        {
            Console.CancelKeyPress-=handler;
            // If drain times out, never force native cleanup. This standalone
            // process exits with failure; context and transfer roots are kept.
            await close.BeginClose().WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            if(exchange is not null)
            {
                try { await exchange.ConfigureAwait(false); }
                catch { /* original exception propagates; no replay */ }
            }
            if(disconnectError!=0)Console.Error.WriteLine($"Native release interface returned {disconnectError}");
            if(Volatile.Read(ref pumpError)!=0)throw new IOException($"Native event pump failed: {pumpError}");
        }
    }

    internal static async Task TestRejectedSubmission()
    {
        var registry=new PendingTransferRegistry();
        for(int i=0;i<128;i++)
        {
            var op=new NativeCallbackBridge(new byte[16],1,2000);
            op.StartNative(registry,IntPtr.Zero);
            var outcome=await op.Lifetime.Completion.ConfigureAwait(false);
            if(op.NativeSubmitCode!=-2||outcome.Status!=TransferStatus.SubmitFailed||op.Releases!=1)
                throw new Exception("Null-device native wrapper rejection");
        }
        await registry.BeginClose().WaitAsync(TimeSpan.FromSeconds(5));
        if(registry.PendingCount!=0)throw new Exception("Rejected transfer drain");
        Console.WriteLine("USB native submit wrapper: 128 null-device rejections, exactly-once cleanup and drain passed (libusb submit not called).");
    }
}
