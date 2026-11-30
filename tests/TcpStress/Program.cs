using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SysBot.Base;

if ((args.Length != 2 && args.Length != 3) || !int.TryParse(args[0], out int count) || count < 1 || count > 1_000_000 ||
    (args.Length == 3 && args[2] != "nodelay"))
    throw new ArgumentException("Usage: TcpStress <1..1000000> <report.json> [nodelay]");
bool noDelay = args.Length == 3;

const int warmup = 4096;
int[] lengths = [8, 344, 448];
ulong[] addresses = [0x1000, 0x2000, 0x3000];
var payloads = lengths.Select((n, k) => Enumerable.Range(0, n).Select(i => (byte)((i + k * 17) % 251)).ToArray()).ToArray();
var frames = payloads.Select(p => Encoding.ASCII.GetBytes(Convert.ToHexString(p) + "\n")).ToArray();
var commands = lengths.Select((n,k) => Encoding.ASCII.GetString(SwitchCommand.PeekAbsolute(addresses[k],n)).TrimEnd('\r','\n')).ToArray();
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(20));
var token = stop.Token;
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int serverCount = 0;
long responseBytes = 0;
var server = Task.Run(async () =>
{
    using var peer = await listener.AcceptTcpClientAsync(token);
    peer.NoDelay = true;
    using var stream = peer.GetStream();
    using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, true);
    while (await reader.ReadLineAsync(token) is string line)
    {
        int k = serverCount % lengths.Length;
        if (line != commands[k]) throw new InvalidDataException($"Command mismatch at {serverCount}.");
        var frame = frames[k];
        // Periodically split the response; TCP is permitted to coalesce writes.
        if ((serverCount & 1023) == 0)
        {
            await stream.WriteAsync(frame.AsMemory(0, 1), token);
            await stream.WriteAsync(frame.AsMemory(1), token);
        }
        else await stream.WriteAsync(frame, token);
        responseBytes += frame.Length;
        serverCount++;
    }
}, token);

var config = new SwitchConnectionConfig { IP="127.0.0.1", Port=((IPEndPoint)listener.LocalEndpoint).Port, Protocol=SwitchProtocol.WiFi };
var client = SwitchSocketAsync.CreateInstance(config);
client.ResponseTimeout = TimeSpan.FromSeconds(10);
client.TcpNoDelay = noDelay;
var samples = new long[count];
var checkpoints = new List<object>();
long measuredBytes = 0, wireBytes = 0;
int measured = 0;
Exception? failure = null;
long beforeAlloc = 0, afterAlloc = 0, beforeHeap = 0, afterHeap = 0;
int[] beforeGc = new int[3], afterGc = new int[3];
double elapsed = 0;
using var process = Process.GetCurrentProcess();

async Task ReadAndVerify(int index)
{
    int k = index % lengths.Length;
    var data = await client.ReadBytesAbsoluteAsync(addresses[k],lengths[k],token).ConfigureAwait(false);
    if (!data.AsSpan().SequenceEqual(payloads[k]))
        throw new InvalidDataException($"Response mismatch at request {index}.");
    if (client.IsTransportDesynchronized) throw new IOException("Transport desynchronized.");
}

client.Connect();
try
{
    for (int i=0;i<warmup;i++) await ReadAndVerify(i);
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    beforeHeap = GC.GetTotalMemory(false);
    beforeAlloc = GC.GetTotalAllocatedBytes(precise:true);
    for (int g=0;g<3;g++) beforeGc[g]=GC.CollectionCount(g);
    long begin=Stopwatch.GetTimestamp();
    for (int i=0;i<count;i++)
    {
        long start=Stopwatch.GetTimestamp();
        await ReadAndVerify(warmup+i);
        samples[i]=Stopwatch.GetTimestamp()-start;
        int k=(warmup+i)%lengths.Length;
        measuredBytes+=lengths[k];
        wireBytes+=frames[k].Length;
        measured++;
        if ((i+1)%10000==0 || i+1==count)
        {
            process.Refresh();
            checkpoints.Add(new{commands=i+1,elapsedSeconds=Stopwatch.GetElapsedTime(begin).TotalSeconds,
                managedHeapEstimateBytes=GC.GetTotalMemory(false),workingSetBytes=process.WorkingSet64});
        }
        if ((i+1)%100000==0) Console.WriteLine($"Verified {i+1:N0}/{count:N0} reads.");
    }
    elapsed=Stopwatch.GetElapsedTime(begin).TotalSeconds;
    afterAlloc=GC.GetTotalAllocatedBytes(precise:true);
    for(int g=0;g<3;g++) afterGc[g]=GC.CollectionCount(g)-beforeGc[g];
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    afterHeap=GC.GetTotalMemory(false);
}
catch(Exception ex) { failure=ex; }
finally
{
    try { client.Disconnect(); } catch(Exception ex) { failure ??= ex; stop.Cancel(); }
    try { await server.WaitAsync(TimeSpan.FromSeconds(15)); }
    catch(Exception ex) { failure ??=ex; stop.Cancel(); listener.Stop(); }
}
if (serverCount!=warmup+measured) failure ??=new IOException($"Server count {serverCount} differs from expected {warmup+measured}.");
Array.Sort(samples,0,measured);
double Percentile(double p) => measured==0 ? 0 : samples[Math.Max(0,(int)Math.Ceiling(p*measured)-1)]*1000.0/Stopwatch.Frequency;
var report=new
{
    scope="Actual async DLL, localhost fixture, one request at a time, no physical console or USB. Process GC includes mock server and harness.",
    tcpNoDelay=noDelay,requested=count,completed=measured,warmup,serverCommands=serverCount,
    errors=failure is null?0:1,error=failure?.ToString(),
    elapsedSeconds=elapsed,commandsPerSecond=elapsed>0?measured/elapsed:0,
    payloadBytes=measuredBytes,responseWireBytes=wireBytes,serverResponseBytesIncludingWarmup=responseBytes,
    payloadMiBPerSecond=elapsed>0?measuredBytes/1048576.0/elapsed:0,
    p50Ms=Percentile(.5),p95Ms=Percentile(.95),p99Ms=Percentile(.99),maxMs=Percentile(1),
    processAllocatedBytes=afterAlloc-beforeAlloc,managedHeapBeforeBytes=beforeHeap,managedHeapAfterForcedGcBytes=afterHeap,
    gcCollections=afterGc,checkpoints,runtime=Environment.Version.ToString(),os=Environment.OSVersion.ToString()
};
string file=Path.GetFullPath(args[1]);
Directory.CreateDirectory(Path.GetDirectoryName(file)!);
await File.WriteAllTextAsync(file,JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
Console.WriteLine($"Verified {measured:N0}/{count:N0}; server {serverCount:N0} including warmup; errors={report.errors}; {report.commandsPerSecond:F1} cmd/s; P50/P95/P99 {report.p50Ms:F3}/{report.p95Ms:F3}/{report.p99Ms:F3} ms.");
Console.WriteLine($"Process allocations {report.processAllocatedBytes:N0} B; GC {string.Join("/",afterGc)}; post-GC heap {beforeHeap:N0} -> {afterHeap:N0} B.");
if(failure is not null) throw new Exception("Stress failed",failure);
