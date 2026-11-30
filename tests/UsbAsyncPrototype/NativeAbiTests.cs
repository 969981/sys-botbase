using System.Runtime.InteropServices;

namespace UsbAsyncPrototype;

// Test-only: layout is validated against a native C witness before accessing
// the transfer. No pointer to a physical device and no actual submission.
internal static class NativeAbiTests
{
    private const string Library="usb-prototype-abi";
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeTransfer
    {
        public IntPtr Device;
        public byte Flags, Endpoint, Type;
        public uint Timeout;
        public int Status, Length, ActualLength;
        public IntPtr Callback, UserData, Buffer;
        public int NumIsoPackets;
    }

    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern uint usb_test_native_version_component(uint index);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern nuint usb_test_layout(uint index);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern IntPtr usb_test_allocate();
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_check(IntPtr transfer);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_cancel(IntPtr transfer);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern void usb_test_free(IntPtr transfer);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_context_create(out IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern int usb_test_pump(IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern void usb_test_interrupt(IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
    private static extern void usb_test_context_free(IntPtr context);

    private static void Check(bool condition,string message)
    {
        if(!condition) throw new Exception(message);
    }

    internal static void Run()
    {
        Console.WriteLine($"USB native runtime: {RuntimeInformation.OSDescription}; {RuntimeInformation.ProcessArchitecture}; libusb {usb_test_native_version_component(0)}.{usb_test_native_version_component(1)}.{usb_test_native_version_component(2)}.{usb_test_native_version_component(3)}");
        Check((nuint)IntPtr.Size==usb_test_layout(0),"Native pointer size");
        Check((nuint)Marshal.SizeOf<NativeTransfer>()==usb_test_layout(1),"Native transfer size");
        string[] fields={nameof(NativeTransfer.Device),nameof(NativeTransfer.Flags),
            nameof(NativeTransfer.Endpoint),nameof(NativeTransfer.Type),nameof(NativeTransfer.Timeout),
            nameof(NativeTransfer.Status),nameof(NativeTransfer.Length),nameof(NativeTransfer.ActualLength),
            nameof(NativeTransfer.Callback),nameof(NativeTransfer.UserData),nameof(NativeTransfer.Buffer),
            nameof(NativeTransfer.NumIsoPackets)};
        for(int i=0;i<fields.Length;i++)
        {
            var offset=(nuint)Marshal.OffsetOf<NativeTransfer>(fields[i]).ToInt64();
            Check(offset==usb_test_layout((uint)(i+2)),$"Native ABI mismatch: {fields[i]}");
            Console.WriteLine($"USB managed ABI: {fields[i]}={offset}");
        }
        for(int i=0;i<1024;i++)
        {
            IntPtr ptr=usb_test_allocate();
            Check(ptr!=IntPtr.Zero,"Native allocation failed");
            try
            {
                var t=Marshal.PtrToStructure<NativeTransfer>(ptr);
                Check(t.Device==IntPtr.Zero&&t.Flags==0&&t.Endpoint==0x81&&t.Type==2&&
                    t.Timeout==5000&&t.Status==2&&t.Length==4096&&t.ActualLength==137&&
                    t.Callback==IntPtr.Zero&&t.UserData==IntPtr.Zero&&t.Buffer==IntPtr.Zero&&
                    t.NumIsoPackets==0,"C to C# field values");
                t.Endpoint=0x02;t.Timeout=2000;t.Status=0;t.Length=1024;t.ActualLength=512;
                Marshal.StructureToPtr(t,ptr,false);
                Check(usb_test_check(ptr)==1,"C# to C field values");
                Check(usb_test_cancel(ptr)==-5,"unsubmitted cancellation");
            }
            finally { usb_test_free(ptr); }
        }
        Console.WriteLine("USB managed ABI: pointer, size, 12 offsets and 1024 native field round trips passed.");
        if(OperatingSystem.IsLinux())
        {
            for(int i=0;i<32;i++) EventCycle();
            Console.WriteLine("USB native event thread: 32 context start/pump/interrupt/join/free cycles passed (no devices or submitted transfers).");
        }
        else Console.WriteLine("USB native event context skipped: no-discovery option is Linux-only.");
    }

    private static void EventCycle()
    {
        Check(usb_test_context_create(out var context)==0&&context!=IntPtr.Zero,"Native context creation");
        int stop=0,pumps=0;
        Exception? failure=null;
        using var ready=new ManualResetEventSlim(false);
        var thread=new Thread(()=>
        {
            try
            {
                while(Volatile.Read(ref stop)==0)
                {
                    int result=usb_test_pump(context);
                    Check(result==0||result==-10,$"Native event error {result}");
                    Interlocked.Increment(ref pumps);
                    ready.Set();
                }
            }
            catch(Exception ex) { failure=ex;ready.Set(); }
        }) { IsBackground=true,Name="USB ABI fixture pump" };
        bool started=false;
        try
        {
            thread.Start();started=true;
            Check(ready.Wait(TimeSpan.FromSeconds(5)),"Event startup deadline");
        }
        finally
        {
            Volatile.Write(ref stop,1);
            if(started)
            {
                usb_test_interrupt(context);
                // Never free the context while its pump can still access it.
                if(!thread.Join(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Event thread did not terminate; context retained until process exits.");
            }
            usb_test_context_free(context);
        }
        if(failure is not null) throw new IOException("Event thread failed",failure);
        Check(pumps>0,"No event pump ran");
    }
}
