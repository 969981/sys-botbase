using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using LibUsbDotNet.LibUsb;
using UsbAsyncPrototype;

if(args.Length!=0)
{
    if(args.Length!=2 || args[0]!="--native-probe" || !uint.TryParse(args[1],out uint port) || port is 0 or >255)
        throw new ArgumentException("Usage: --native-probe PORT (Linux only)");
    await NativeDeviceProbe.Run(port);
    return;
}

static void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
}
static async Task Expect<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}
static byte[] Length(int length)
{
    byte[] b = new byte[4];
    BinaryPrimitives.WriteInt32LittleEndian(b, length);
    return b;
}

var assembly = typeof(UsbEndpointReader).Assembly;
Console.WriteLine($"USB package assembly: {assembly.FullName}");
Console.WriteLine($"USB package informational version: {assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}");
foreach (var type in new[] { typeof(UsbEndpointBase), typeof(UsbEndpointReader), typeof(UsbEndpointWriter), typeof(UsbContext) })
{
    foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
        .Where(m => m.Name.Contains("Async", StringComparison.OrdinalIgnoreCase) ||
                    m.Name.Contains("HandlingEvents", StringComparison.OrdinalIgnoreCase))
        .OrderBy(m => m.ToString(), StringComparer.Ordinal))
        Console.WriteLine($"USB API audit: {type.Name} {(method.IsPublic ? "public" : method.IsFamily ? "protected" : "nonpublic")} {method}");
}
var native = assembly.GetType("LibUsbDotNet.LibUsb.AsyncTransfer", false);
Console.WriteLine($"USB API audit: internal AsyncTransfer present={native is not null}; native adapter NOT invoked.");

// Legacy command header includes +2 although payload has no CRLF.
// Read chunks may complete partially: only actual progress advances.
byte[] command = Encoding.ASCII.GetBytes("getVersion");
byte[] expected = Enumerable.Range(0, 131072).Select(i => (byte)i).ToArray();
var writes = new List<byte[]>();
int position = -4, reads = 0;
var session = new FrameSession((buffer, timeout) =>
{
    Check(timeout == 2000, "write timeout");
    writes.Add(buffer.ToArray());
    return Task.FromResult(buffer.Length);
}, (buffer, timeout) =>
{
    Check(timeout == 5000, "read timeout");
    reads++;
    if (position == -4)
    {
        Length(expected.Length).AsMemory().CopyTo(buffer);
        position = 0;
        return Task.FromResult(4);
    }
    int n = Math.Min(buffer.Length, 997);
    expected.AsMemory(position, n).CopyTo(buffer);
    position += n;
    return Task.FromResult(n);
});
Check((await session.ExchangeAsync(command)).SequenceEqual(expected), "payload mismatch");
Check(writes.Count == 2 && writes[0].SequenceEqual(Length(command.Length+2)) &&
    writes[1].SequenceEqual(command) && reads > 32 && !session.Broken, "frame mismatch");
Console.WriteLine($"USB async frame fixture: 128KiB, {reads} completed reads, exact command/header/payload.");

// Faults must poison the session, without another submission.
foreach (int mode in Enumerable.Range(0, 6))
{
    int w=0, q=0;
    var fault = new FrameSession((b, _) =>
    {
        w++;
        if (mode==0 || (mode==1 && w==2)) return Task.FromResult(b.Length-1);
        return Task.FromResult(b.Length);
    }, (b, _) =>
    {
        q++;
        if(mode==2) return Task.FromResult(3);
        if(q==1)
        {
            Length(mode==3 ? int.MaxValue : 8).AsMemory().CopyTo(b);
            return Task.FromResult(4);
        }
        return Task.FromResult(mode==4 ? 0 : b.Length+1);
    });
    await Expect<IOException>(()=>fault.ExchangeAsync(command));
    Check(fault.Broken, "failure did not poison session");
    int prior = w+q;
    await Expect<IOException>(()=>fault.ExchangeAsync(command));
    Check(w+q==prior, "broken session submitted another transfer");
}

// Cancellation before ownership acquisition must not start native I/O.
int calls=0;
var pre = new FrameSession((b,_)=>{calls++;return Task.FromResult(b.Length);},
    (b,_)=>{calls++;Length(0).AsMemory().CopyTo(b);return Task.FromResult(4);});
using(var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    await Expect<OperationCanceledException>(()=>pre.ExchangeAsync(command,cancelled.Token));
}
Check(calls==0&&!pre.Broken, "pre-cancel poisoned clean session");
Check((await pre.ExchangeAsync(command)).Length==0&&calls==3, "empty response");

// Simulated pending completion: cancellation must not release the gate
// or allow another request before the outstanding transfer stops.
foreach (int phase in Enumerable.Range(0,4))
{
    int writesCount=0, readCount=0, pendingLength=0;
    Memory<byte> pendingMemory=default;
    var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<int> Pending(Memory<byte> b)
    {
        pendingMemory=b;pendingLength=b.Length;
        submitted.SetResult();
        return completion.Task;
    }
    var pending = new FrameSession((b,_) =>
    {
        writesCount++;
        return phase==writesCount-1 ? Pending(b) : Task.FromResult(b.Length);
    }, (b,_) =>
    {
        readCount++;
        if(readCount==1) Length(8).AsMemory().CopyTo(b);
        return phase==readCount+1 ? Pending(b) : Task.FromResult(b.Length);
    });
    using var cts=new CancellationTokenSource();
    var first=pending.ExchangeAsync(command,cts.Token);
    await submitted.Task.WaitAsync(TimeSpan.FromSeconds(5)); // fixture signal only
    cts.Cancel();
    var second=pending.ExchangeAsync(command);
    Check(!first.IsCompleted&&!second.IsCompleted,"gate released before native completion");
    int before=writesCount+readCount;
    // The simulated transfer can still access its memory before completion.
    Check(pendingMemory.Length==pendingLength,"pending buffer lost");
    completion.SetResult(pendingLength);
    await Expect<OperationCanceledException>(()=>first);
    await Expect<IOException>(()=>second);
    Check(pending.Broken&&writesCount+readCount==before,"cancelled frame replayed");
}
Console.WriteLine("USB async frame fixture: six failure paths, pre-cancel, four in-flight cancellation phases, no replay and gate ownership passed (simulated only).");

await TransferLifetimeTests.Run();

await DeviceHandleLeaseTests.Run();

if(Environment.GetEnvironmentVariable("USB_NATIVE_ABI_TEST")=="1") NativeAbiTests.Run();

await PendingTransferRegistryTests.Run();

if(Environment.GetEnvironmentVariable("USB_NATIVE_ABI_TEST")=="1") await NativeCallbackBridgeTests.Run();

if(Environment.GetEnvironmentVariable("USB_NATIVE_ABI_TEST")=="1" && OperatingSystem.IsLinux()) await NativeConnectionTests.Run();

if(Environment.GetEnvironmentVariable("USB_NATIVE_ABI_TEST")=="1") await NativeDeviceProbe.TestRejectedSubmission();
