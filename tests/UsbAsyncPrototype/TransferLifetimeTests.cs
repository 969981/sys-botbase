using System.Runtime.InteropServices;

namespace UsbAsyncPrototype;

internal static class TransferLifetimeTests
{
    private static void Check(bool condition,string message)
    {
        if(!condition) throw new Exception(message);
    }

    // Real managed pin and unmanaged allocation, but a simulated native
    // transfer; this does not allocate or submit a libusb transfer.
    private sealed class Fixture : IDisposable
    {
        private GCHandle pin;
        private IntPtr native;
        internal int Releases;
        internal bool InDriver;
        internal TransferLifetime Life { get; }

        internal Fixture()
        {
            pin=GCHandle.Alloc(new byte[64],GCHandleType.Pinned);
            native=Marshal.AllocHGlobal(64);
            Life=new(Release);
        }
        internal void Touch()
        {
            Check(pin.IsAllocated&&native!=IntPtr.Zero,"premature resource release");
            Marshal.WriteByte(native,0,0x55);
        }
        private void Release()
        {
            Check(!InDriver&&!Life.Completion.IsCompleted&&Releases==0,"cleanup ordering");
            Touch();
            pin.Free();
            Marshal.FreeHGlobal(native);
            native=IntPtr.Zero;
            Releases++;
        }
        public void Dispose()
        {
            // Test teardown only; never used to simulate safe native cancellation.
            if(pin.IsAllocated) pin.Free();
            if(native!=IntPtr.Zero) {Marshal.FreeHGlobal(native);native=IntPtr.Zero;}
        }
    }

    internal static async Task Run()
    {
        using(var f=new Fixture())
        {
            f.Life.Start(()=>false);
            Check((await f.Life.Completion).Status==TransferStatus.SubmitFailed&&f.Releases==1,"submit failure");
            Check(!f.Life.Complete(TransferStatus.Completed,64),"late callback accepted");
        }
        using(var f=new Fixture())
        {
            Check(f.Life.RequestCancel(()=>throw new Exception("cancel called before submit")) is null,"pre-cancel");
            Check((await f.Life.Completion).Status==TransferStatus.Cancelled&&f.Releases==1,"pre-cancel cleanup");
        }
        using(var f=new Fixture())
        {
            f.Life.Start(()=>
            {
                f.InDriver=true;
                Check(f.Life.Complete(TransferStatus.Completed,64),"inline callback");
                Check(!f.Life.Completion.IsCompleted&&f.Releases==0,"inline submit released");
                f.Touch();f.InDriver=false;return true;
            });
            Check((await f.Life.Completion).Bytes==64&&f.Releases==1,"inline submit result");
        }
        using(var f=new Fixture())
        {
            f.Life.Start(()=>true);
            Check(f.Life.RequestCancel(()=>
            {
                f.InDriver=true;
                Check(f.Life.Complete(TransferStatus.Cancelled,0),"inline cancel callback");
                Check(!f.Life.Completion.IsCompleted&&f.Releases==0,"inline cancel released");
                f.Touch();f.InDriver=false;return CancelResult.Accepted;
            })==CancelResult.Accepted,"cancel result");
            Check((await f.Life.Completion).CancelRequested&&f.Releases==1,"inline cancellation cleanup");
        }
        foreach(var cancel in Enum.GetValues<CancelResult>())
        foreach(var status in new[]{TransferStatus.Completed,TransferStatus.TimedOut,TransferStatus.NoDevice,TransferStatus.Cancelled})
        {
            using var f=new Fixture();
            f.Life.Start(()=>true);
            Check(f.Life.RequestCancel(()=>cancel)==cancel,"cancel return");
            Check(f.Life.RequestCancel(()=>throw new Exception("duplicate cancel")) is null,"duplicate cancellation");
            Check(!f.Life.Completion.IsCompleted&&f.Releases==0,"cancel returned before callback");
            f.Touch();
            Check(f.Life.Complete(status,8),"completion rejected");
            var result=await f.Life.Completion;
            Check(result.Status==status&&result.CancelRequested&&result.Bytes==8&&f.Releases==1,"completion result");
            Check(!f.Life.Complete(status,8),"duplicate completion");
        }
        // Both race orders are legal. The callback is the only terminal
        // event after a successful submit, even when Cancel returns NotFound.
        for(int i=0;i<256;i++)
        {
            using var f=new Fixture();
            f.Life.Start(()=>true);
            using var start=new ManualResetEventSlim(false);
            var cancel=Task.Run(()=>{start.Wait();return f.Life.RequestCancel(()=>CancelResult.NotFound);});
            var complete=Task.Run(()=>{start.Wait();return f.Life.Complete(TransferStatus.Completed,64);});
            start.Set();
            await Task.WhenAll(cancel,complete);
            var result=await f.Life.Completion;
            Check(result.Status==TransferStatus.Completed&&result.Bytes==64&&f.Releases==1&&complete.Result,"race ownership");
            Check(result.CancelRequested==(cancel.Result is not null),"race outcome");
        }
        Console.WriteLine("USB native lifetime model: submit failure, pre-cancel, inline callbacks, 12 cancel/status combinations, 256 cancel/completion races, exactly-once cleanup before publication passed (simulated driver only).");
    }
}
