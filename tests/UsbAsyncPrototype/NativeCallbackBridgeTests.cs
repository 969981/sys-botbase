using System.Buffers.Binary;
using System.Text;

namespace UsbAsyncPrototype;

internal static class NativeCallbackBridgeTests
{
    private static void Check(bool value,string message)
    {
        if(!value)throw new Exception(message);
    }
    internal static async Task Run()
    {
        var registry=new PendingTransferRegistry();
        byte[] command=Encoding.ASCII.GetBytes("getVersion");
        byte[] expected=Enumerable.Range(0,131072).Select(i=>(byte)i).ToArray();
        int writes=0,reads=0,offset=0,releases=0;
        async Task<int> Transfer(Memory<byte> buffer,int timeout,bool isRead)
        {
            var op=new NativeCallbackBridge(buffer,isRead?(byte)0x81:(byte)1,timeout);
            op.Start(registry);
            byte[] data;
            int actual;
            if(isRead)
            {
                Check(timeout==5000,"read timeout");
                if(reads++==0)
                {
                    data=new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(data,expected.Length);
                }
                else
                {
                    int n=Math.Min(buffer.Length,997);
                    data=expected.AsSpan(offset,n).ToArray();
                    offset+=n;
                }
                actual=data.Length;
            }
            else
            {
                Check(timeout==2000,"write timeout");
                byte[] wire;
                if(writes++==0)
                {
                    wire=new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(wire,command.Length+2);
                }
                else wire=command;
                Check(op.Matches(wire),"Native command bytes");
                data=Array.Empty<byte>();
                actual=buffer.Length;
            }
            // Invoke from a worker thread to exercise unmanaged-to-managed
            // callback and asynchronous continuations, not actual USB I/O.
            await Task.Run(()=>op.Invoke(0,actual,data));
            var outcome=await op.Lifetime.Completion;
            Check(outcome.Status==TransferStatus.Completed&&outcome.Bytes==actual&&op.Releases==1,"completion ownership");
            releases++;
            return outcome.Bytes;
        }
        var frame=new FrameSession((b,t)=>Transfer(b,t,false),(b,t)=>Transfer(b,t,true));
        var response=await frame.ExchangeAsync(command);
        Check(response.SequenceEqual(expected)&&offset==expected.Length&&writes==2&&reads==133&&releases==135,"native callback frame");
        await registry.BeginClose().WaitAsync(TimeSpan.FromSeconds(5));
        Check(registry.PendingCount==0,"native frame drain");

        foreach(var entry in new[]{(1,TransferStatus.Error),(2,TransferStatus.TimedOut),(3,TransferStatus.Cancelled),(4,TransferStatus.Stall),(5,TransferStatus.NoDevice),(6,TransferStatus.Overflow)})
        {
            var pending=new PendingTransferRegistry();
            var buffer=new byte[16];
            var op=new NativeCallbackBridge(buffer,0x81,5000);
            op.Start(pending);
            var drain=pending.BeginClose();
            Check(!drain.IsCompleted&&op.Releases==0,"native fixture premature cleanup");
            await Task.Run(()=>op.Invoke(entry.Item1,0));
            var result=await op.Lifetime.Completion;
            Check(result.Status==entry.Item2&&result.CancelRequested&&op.Releases==1,"native terminal mapping");
            await drain.WaitAsync(TimeSpan.FromSeconds(5));
            Check(pending.PendingCount==0,"native terminal drain");
        }
        var failed=new PendingTransferRegistry();
        var failedOp=new NativeCallbackBridge(new byte[16],1,2000);
        failedOp.Start(failed,false);
        Check((await failedOp.Lifetime.Completion).Status==TransferStatus.SubmitFailed&&failedOp.Releases==1,"synthetic submit failure");
        await failed.BeginClose().WaitAsync(TimeSpan.FromSeconds(5));

        var closed=new PendingTransferRegistry();
        await closed.BeginClose();
        var rejected=new NativeCallbackBridge(new byte[16],1,2000);
        bool refused=false;
        try{rejected.Start(closed);}catch(IOException){refused=true;}
        Check(refused&&rejected.Releases==1,"rejected cleanup");
        Console.WriteLine("USB native callback bridge: 128KiB frame, 135 C-to-C# callbacks, six error terminal statuses, synthetic submit failure and rejected admission passed (no device submission).");
    }
}
