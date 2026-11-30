using System.Runtime.InteropServices;

namespace UsbAsyncPrototype;

// Test-only handle reference lease. The session still needs a close/drain
// gate for device interfaces and the event context; SafeHandle alone does
// not serialize those operations.
internal sealed class DeviceHandleLease : IDisposable
{
    private SafeHandle? owner;
    internal IntPtr Pointer { get; }

    internal DeviceHandleLease(SafeHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        bool added=false;
        try
        {
            handle.DangerousAddRef(ref added);
            if(handle.IsInvalid) throw new InvalidOperationException("Invalid device handle.");
            Pointer=handle.DangerousGetHandle();
            owner=handle;
        }
        catch
        {
            if(added) handle.DangerousRelease();
            throw;
        }
    }
    public void Dispose() => Interlocked.Exchange(ref owner,null)?.DangerousRelease();
}

internal static class DeviceHandleLeaseTests
{
    private sealed class FixtureHandle : SafeHandle
    {
        internal int Released;
        internal FixtureHandle(bool valid=true) : base(IntPtr.Zero,true)
        {
            if(valid) SetHandle(Marshal.AllocHGlobal(8));
        }
        public override bool IsInvalid => handle==IntPtr.Zero;
        protected override bool ReleaseHandle()
        {
            Marshal.FreeHGlobal(handle);
            Interlocked.Increment(ref Released);
            return true;
        }
    }
    private static void Check(bool ok,string message)
    {
        if(!ok) throw new Exception(message);
    }
    internal static async Task Run()
    {
        using(var f=new FixtureHandle())
        {
            var first=new DeviceHandleLease(f);
            var second=new DeviceHandleLease(f);
            Check(first.Pointer==second.Pointer,"pointer mismatch");
            f.Dispose();
            Check(f.Released==0,"device released while transfer holds reference");
            Marshal.WriteByte(first.Pointer,0,123);
            first.Dispose();first.Dispose();
            Check(f.Released==0&&Marshal.ReadByte(second.Pointer)==123,"lease ownership");
            second.Dispose();second.Dispose();
            Check(f.Released==1,"release count");
            bool rejected=false;
            try { using var after=new DeviceHandleLease(f); }
            catch(ObjectDisposedException) { rejected=true; }
            Check(rejected,"closed handle accepted");
        }
        using(var invalid=new FixtureHandle(false))
        {
            bool rejected=false;
            try {using var bad=new DeviceHandleLease(invalid);}
            catch(InvalidOperationException){rejected=true;}
            Check(rejected,"invalid handle accepted");
        }
        for(int i=0;i<256;i++)
        {
            using var f=new FixtureHandle();
            var lease=new DeviceHandleLease(f);
            using var start=new ManualResetEventSlim(false);
            var close=Task.Run(()=>{start.Wait();f.Dispose();});
            var complete=Task.Run(()=>{start.Wait();Marshal.WriteByte(lease.Pointer,0,0x55);lease.Dispose();});
            start.Set();
            await Task.WhenAll(close,complete);
            Check(f.Released==1,"close/completion race released incorrectly");
        }
        Console.WriteLine("USB handle lease: two owners, duplicate disposal, closed/invalid handles, 256 close/completion races passed (SafeHandle fixture, not device).");
    }
}
