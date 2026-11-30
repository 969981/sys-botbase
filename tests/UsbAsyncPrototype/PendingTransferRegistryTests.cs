namespace UsbAsyncPrototype;

internal static class PendingTransferRegistryTests
{
    private static void Check(bool ok,string message)
    {
        if(!ok) throw new Exception(message);
    }

    private static async Task Expect<T>(Func<Task> action) where T:Exception
    {
        try { await action(); }
        catch(T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    internal static async Task Run()
    {
        var empty=new PendingTransferRegistry();
        await empty.BeginClose();
        Check(empty.IsClosing&&empty.PendingCount==0,"empty drain");
        Check(!empty.TryRegister(new TransferLifetime(()=>{}),()=>CancelResult.Accepted),"closed admission");

        // Three in-flight transfers: accepted, not-found and failed cancel.
        // All three still own resources until completion, independently of
        // cancel return and any caller abandoning its wait.
        var registry=new PendingTransferRegistry();
        var releases=new int[3];
        int cancels=0;
        var lifetimes=Enumerable.Range(0,3).Select(i=>new TransferLifetime(()=>Interlocked.Increment(ref releases[i]))).ToArray();
        var statuses=new[]{CancelResult.Accepted,CancelResult.NotFound,CancelResult.Failed};
        for(int i=0;i<3;i++)
        {
            int index=i;
            Check(registry.TryRegister(lifetimes[i],()=>{Interlocked.Increment(ref cancels);return statuses[index];}),"register");
            lifetimes[i].Start(()=>true);
        }
        bool duplicate=false;
        try{registry.TryRegister(lifetimes[0],()=>CancelResult.Accepted);}catch(InvalidOperationException){duplicate=true;}
        Check(duplicate,"duplicate registration");
        Task drain=registry.BeginClose();
        Check(ReferenceEquals(drain,registry.BeginClose())&&cancels==3&&registry.CancellationErrors==1,"close idempotence");
        Check(!drain.IsCompleted&&registry.PendingCount==3&&releases.All(x=>x==0),"cancel freed active transfers");
        await Expect<TimeoutException>(()=>registry.WaitForDrainAsync(TimeSpan.Zero));
        using(var cts=new CancellationTokenSource())
        {
            cts.Cancel();
            await Expect<OperationCanceledException>(()=>registry.WaitForDrainAsync(TimeSpan.FromSeconds(5),cts.Token));
        }
        Check(!drain.IsCompleted&&releases.All(x=>x==0),"wait abandoned ownership");
        lifetimes[1].Complete(TransferStatus.Completed,8);
        lifetimes[0].Complete(TransferStatus.Cancelled,0);
        Check(!drain.IsCompleted,"drained before last completion");
        lifetimes[2].Complete(TransferStatus.NoDevice,0);
        await registry.WaitForDrainAsync(TimeSpan.FromSeconds(5));
        Check(registry.PendingCount==0&&releases.All(x=>x==1),"final cleanup");

        // Close before submission: terminal pre-cancel, no native cancel.
        var pre=new PendingTransferRegistry();
        int preReleases=0,submits=0;
        var unstarted=new TransferLifetime(()=>preReleases++);
        Check(pre.TryRegister(unstarted,()=>throw new Exception("native cancel before submit")),"pre register");
        await pre.BeginClose().WaitAsync(TimeSpan.FromSeconds(5));
        bool startRejected=false;
        try{unstarted.Start(()=>{submits++;return true;});}catch(InvalidOperationException){startRejected=true;}
        Check(startRejected&&submits==0&&preReleases==1,"pre-close submission");

        // An inline completion during cancel is safe. The drain must wait
        // until the cancellation function itself has returned.
        var inline=new PendingTransferRegistry();
        int released=0;
        var one=new TransferLifetime(()=>released++);
        Check(inline.TryRegister(one,()=>
        {
            Check(one.Complete(TransferStatus.Cancelled,0),"inline complete");
            Check(released==0,"inline early release");
            Check(!inline.BeginClose().IsCompleted,"drain published during cancel");
            return CancelResult.Accepted;
        }),"inline register");
        one.Start(()=>true);
        await inline.BeginClose().WaitAsync(TimeSpan.FromSeconds(5));
        Check(released==1&&inline.PendingCount==0,"inline cleanup");

        // The admission and close cutover are atomic. If registration wins,
        // close observes it; otherwise no driver owns the rejected lifetime.
        for(int i=0;i<256;i++)
        {
            var race=new PendingTransferRegistry();
            int freed=0;
            var candidate=new TransferLifetime(()=>Interlocked.Increment(ref freed));
            using var start=new ManualResetEventSlim(false);
            var admit=Task.Run(()=>{start.Wait();return race.TryRegister(candidate,()=>CancelResult.Accepted);});
            var close=Task.Run(async()=>{start.Wait();await race.BeginClose();});
            start.Set();
            bool accepted=await admit;
            await close.WaitAsync(TimeSpan.FromSeconds(5));
            Check(race.PendingCount==0&&race.IsClosing,"admission race drain");
            Check(freed==(accepted?1:0),"admission race ownership");
            if(!accepted)
            {
                candidate.RequestCancel(()=>throw new Exception("rejected native cancel"));
                Check(freed==1,"caller owns rejected transfer");
            }
        }

        // Many already submitted operations, terminal callbacks in parallel.
        var batch=new PendingTransferRegistry();
        int totalReleased=0;
        var many=Enumerable.Range(0,128).Select(_=>new TransferLifetime(()=>Interlocked.Increment(ref totalReleased))).ToArray();
        foreach(var transfer in many)
        {
            Check(batch.TryRegister(transfer,()=>CancelResult.NotFound),"batch admission");
            transfer.Start(()=>true);
        }
        var batchDrain=batch.BeginClose();
        Check(!batchDrain.IsCompleted&&batch.PendingCount==128,"batch early drain");
        await Task.WhenAll(many.Select(x=>Task.Run(()=>Check(x.Complete(TransferStatus.Completed,8),"batch callback"))));
        await batchDrain.WaitAsync(TimeSpan.FromSeconds(5));
        Check(totalReleased==128&&batch.PendingCount==0,"batch cleanup");
        Console.WriteLine("USB pending registry: empty/idempotent close, cancel outcomes, wait timeout/cancel, pre-submit and inline close, 256 admission races and 128 parallel completions passed (simulated only).");
    }
}
