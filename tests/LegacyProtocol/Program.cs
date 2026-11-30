using System.Diagnostics;
using System.Buffers;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics.Arm;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SysBot.Base;

static void Check(bool value, string message)
{
    if (!value) throw new Exception(message);
}
static byte[] Expected(ulong address, int length)
    => Enumerable.Range(0, length).Select(i => (byte)((address + (ulong)i) % 251)).ToArray();

if(Environment.GetEnvironmentVariable("EXPECT_SCALAR_HEX")=="1")
    Check(!Ssse3.IsSupported && !AdvSimd.Arm64.IsSupported,"Hardware intrinsics were not disabled");

// Exercise the public configuration without opening a USB device, and the
// exact linked pure planner used by the real native read loop.
var usbChunkPolicy=new SwitchUSBAsync(1);
Check(usbChunkPolicy.ReadTransferSizeOverride is null,"USB default changed");
foreach(int cap in new[]{4096,8192,16384,32768,65536,131072})
{
    usbChunkPolicy.ReadTransferSizeOverride=cap;
    Check(usbChunkPolicy.ReadTransferSizeOverride==cap,"USB cap not stored");
    foreach(int total in new[]{0,1,344,448,4095,4096,4097,32769,131072})
    {
        int offset=0,calls=0;
        while(offset<total)
        {
            int want=UsbPayloadReadPlan.Next(total,offset,cap);
            Check(want>0&&want<=cap&&want<=total-offset,"Invalid USB planned size");
            offset=UsbPayloadReadPlan.Advance(offset,want,want);
            calls++;
        }
        Check(offset==total&&calls==(total+cap-1)/cap,"USB exact chunk count");
    }
    int shortOffset=0;
    while(shortOffset<131073)
    {
        int want=UsbPayloadReadPlan.Next(131073,shortOffset,cap);
        shortOffset=UsbPayloadReadPlan.Advance(shortOffset,want,Math.Max(1,want/2));
    }
    Check(shortOffset==131073,"USB short progress mismatch");
}
foreach(int bad in new[]{int.MinValue,-1,0,1,4095,4097,262144,int.MaxValue})
{
    bool rejected=false;
    try{usbChunkPolicy.ReadTransferSizeOverride=bad;}catch(ArgumentOutOfRangeException){rejected=true;}
    Check(rejected&&usbChunkPolicy.ReadTransferSizeOverride==131072,"Invalid USB override accepted");
}
foreach(int bad in new[]{-1,0,4097})
{
    bool rejected=false;
    try{UsbPayloadReadPlan.Advance(0,4096,bad);}catch(IOException){rejected=true;}
    Check(rejected,"Invalid USB progress accepted");
}
usbChunkPolicy.ReadTransferSizeOverride=null;
Check(usbChunkPolicy.ReadTransferSizeOverride is null,"USB default reset failed");
Console.WriteLine("USB host payload policy: six caps, 54 exact chunk plans, short progress, invalid sizes and default reset passed (no physical USB).");

// Verify real public command builders against the pre-optimization format.
static byte[] OldPeek(string prefix, ulong offset, int count, int width, bool crlf)
{
    string command = width == 8
        ? $"{prefix} 0x{offset:X8} {count}"
        : $"{prefix} 0x{offset:X16} {count}";
    if(crlf) command += "\r\n";
    return Encoding.ASCII.GetBytes(command);
}
int commandCases=0;
foreach(ulong address in new ulong[]{0,1,0xABCDEF, uint.MaxValue, 0x100000000, ulong.MaxValue})
foreach(int size in new[]{int.MinValue,-1,0,1,8,344,448,32768,1048576,int.MaxValue})
foreach(bool crlf in new[]{false,true})
{
    Check(SwitchCommand.PeekAbsolute(address,size,crlf).SequenceEqual(OldPeek("peekAbsolute",address,size,16,crlf)),"Absolute peek wire changed");
    Check(SwitchCommand.PeekMain(address,size,crlf).SequenceEqual(OldPeek("peekMain",address,size,16,crlf)),"Main peek wire changed");
    Check(SwitchCommand.Peek((uint)address,size,crlf).SequenceEqual(OldPeek("peek",(uint)address,size,8,crlf)),"Heap peek wire changed");
    commandCases+=3;
}
var allBytes=Enumerable.Range(0,256).Select(i=>(byte)i).ToArray();
string oldHex=string.Concat(allBytes.Select(x=>$"{x:X2}"));
Check(Encoding.ASCII.GetString(SwitchCommand.PokeAbsolute(0x1234,allBytes))==$"pokeAbsolute 0x{0x1234UL:X16} 0x{oldHex}\r\n","Poke HEX changed");
Check(Encoding.ASCII.GetString(SwitchCommand.PointerPoke(new long[]{1,-2},allBytes,false))==$"pointerPoke 0x{oldHex} 1 -2","Pointer poke HEX changed");
var firstCommand=SwitchCommand.PeekAbsolute(0,8);
firstCommand[0]=0;
Check(SwitchCommand.PeekAbsolute(0,8)[0]==(byte)'p',"Command arrays are not independently owned");
const int commandRepeats=100000;
Func<int,byte[]> oldCommand=i=>OldPeek("peekAbsolute",(ulong)i,344,16,true);
Func<int,byte[]> newCommand=i=>SwitchCommand.PeekAbsolute((ulong)i,344);
(long bytes,double elapsed) CommandMeasure(Func<int,byte[]> build)
{
    for(int i=0;i<4096;i++) GC.KeepAlive(build(i));
    var watch=new Stopwatch();
    long start=GC.GetAllocatedBytesForCurrentThread();
    watch.Start();
    for(int i=0;i<commandRepeats;i++) GC.KeepAlive(build(i));
    watch.Stop();
    return (GC.GetAllocatedBytesForCurrentThread()-start,watch.Elapsed.TotalMilliseconds);
}
var oldCommands=CommandMeasure(oldCommand);
var newCommands=CommandMeasure(newCommand);
Check(newCommands.bytes<oldCommands.bytes,"Command builder allocation reduction missing");
Console.WriteLine($"Command parity: {commandCases} read cases plus write HEX and ownership passed.");
Console.WriteLine($"Command build {commandRepeats} requests: old {oldCommands.bytes} B / {oldCommands.elapsed:F3} ms, direct {newCommands.bytes} B / {newCommands.elapsed:F3} ms.");
if(args.Length==1)
{
    string file=Path.GetFullPath(args[0]);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.WriteAllText(file+".commands.json",JsonSerializer.Serialize(new{commandCases,commandRepeats,oldBytes=oldCommands.bytes,newBytes=newCommands.bytes,oldMs=oldCommands.elapsed,newMs=newCommands.elapsed},new JsonSerializerOptions{WriteIndented=true}));
}

// Isolate the allocation cost of the old intermediate decoded arrays versus
// the new direct-destination algorithm. Both use the same runtime decoder.
// This is not the full socket/async allocation count.
static byte[] DecodeSegments(byte[] hex, int size, int chunk, bool direct)
{
    var result=new byte[size];
    for(int offset=0;offset<size;)
    {
        int n=Math.Min(chunk,size-offset);
        var input=hex.AsSpan(offset*2,n*2);
        if(direct)
        {
            var status=Convert.FromHexString(input,result.AsSpan(offset,n),out int consumed,out int written);
            Check(status==OperationStatus.Done && consumed==2*n && written==n,"Direct segment decode failed");
        }
        else
        {
            var temp=new byte[n];
            var status=Convert.FromHexString(input,temp,out int consumed,out int written);
            Check(status==OperationStatus.Done && consumed==2*n && written==n,"Intermediate segment decode failed");
            temp.CopyTo(result,offset);
        }
        offset+=n;
    }
    return result;
}
var allocationRows=new List<object>();
foreach(int size in new[]{4096,32768,131072,1048576})
{
    const int chunk=448, repetitions=16;
    var data=Expected(0,size);
    var hex=Encoding.ASCII.GetBytes(Convert.ToHexString(data));
    Check(DecodeSegments(hex,size,chunk,false).SequenceEqual(data),"Old allocation fixture differs");
    Check(DecodeSegments(hex,size,chunk,true).SequenceEqual(data),"Direct allocation fixture differs");
    (long bytes,double ms) Measure(bool direct)
    {
        var watch=new Stopwatch();
        long start=GC.GetAllocatedBytesForCurrentThread();
        watch.Start();
        for(int i=0;i<repetitions;i++) GC.KeepAlive(DecodeSegments(hex,size,chunk,direct));
        watch.Stop();
        return (GC.GetAllocatedBytesForCurrentThread()-start,watch.Elapsed.TotalMilliseconds);
    }
    var before=Measure(false); var after=Measure(true);
    Check(before.bytes-after.bytes>= (long)size*repetitions,"Expected intermediate allocation reduction absent");
    allocationRows.Add(new{size,chunk,repetitions,oldBytes=before.bytes,newBytes=after.bytes,oldMs=before.ms,newMs=after.ms});
    Console.WriteLine($"Segment allocation fixture {size} bytes x {repetitions}: old {before.bytes} B, direct {after.bytes} B; {before.ms:F3} / {after.ms:F3} ms.");
}
if(args.Length==1)
{
    string file=Path.GetFullPath(args[0]);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.WriteAllText(file+".allocations.json",JsonSerializer.Serialize(new{scope="isolated decode algorithm; excludes socket and async state allocations",ssse3=Ssse3.IsSupported,arm64=AdvSimd.Arm64.IsSupported,results=allocationRows},new JsonSerializerOptions{WriteIndented=true}));
}

// Same .NET UTF-8 HEX primitive as the optimized TCP decoder.
foreach (int n in new[]{0,1,8,15,16,17,344,448,4096,32768,1048576})
{
    var bytes=Enumerable.Range(0,n).Select(i=>(byte)i).ToArray();
    foreach (string value in new[]{Convert.ToHexString(bytes),Convert.ToHexString(bytes).ToLowerInvariant()})
    {
        var input=Encoding.ASCII.GetBytes(value);
        var scalar=new byte[n]; SysBot.Base.Decoder.LoadHexBytesTo(input,scalar,2);
        var fast=new byte[n];
        var status=Convert.FromHexString(input,fast,out int consumed,out int written);
        Check(status==OperationStatus.Done && consumed==input.Length && written==n && scalar.SequenceEqual(fast) && fast.SequenceEqual(bytes),"HEX primitive mismatch");
    }
}
var hexBench=Encoding.ASCII.GetBytes(Convert.ToHexString(Expected(0,1048576)));
var target=new byte[1048576];
SysBot.Base.Decoder.LoadHexBytesTo(hexBench,target,2);
Convert.FromHexString(hexBench,target,out _,out _);
var timer=Stopwatch.StartNew();
for(int k=0;k<32;k++) SysBot.Base.Decoder.LoadHexBytesTo(hexBench,target,2);
timer.Stop(); double scalarMs=timer.Elapsed.TotalMilliseconds;
timer.Restart();
for(int k=0;k<32;k++) Check(Convert.FromHexString(hexBench,target,out _,out _)==OperationStatus.Done,"HEX benchmark decode failed");
timer.Stop();
Console.WriteLine($"Host HEX decode 32 MiB: scalar {scalarMs:F3} ms, runtime {timer.Elapsed.TotalMilliseconds:F3} ms; SSSE3={Ssse3.IsSupported}, ARM64={AdvSimd.Arm64.IsSupported}.");
var usbPolicy=new SwitchUSBAsync(1);
Check(usbPolicy.ReadDelayMilliseconds==1,"USB legacy delay changed");
usbPolicy.ApplyPerformanceProfile(PerformanceProfile.Fast);
Check(usbPolicy.ReadDelayMilliseconds==0 && usbPolicy.MaximumTransferSize==448 && usbPolicy.BaseDelay==1,"USB Fast profile changed write policy");
usbPolicy.ApplyPerformanceProfile(PerformanceProfile.Legacy);
Check(usbPolicy.ReadDelayMilliseconds==1,"USB Legacy reset failed");
usbPolicy.ReadDelayMilliseconds=0;
Check(usbPolicy.ReadDelayMilliseconds==0 && usbPolicy.BaseDelay==1,"USB read setting changed write delay");
try { usbPolicy.ReadDelayMilliseconds=-1; throw new Exception("Invalid delay accepted"); }
catch(ArgumentOutOfRangeException) {}
Console.WriteLine("USB pacing configuration passed (no native device opened).");

using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = stop.Token;
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var requests = new List<string>();
int Count() { lock(requests) return requests.Count; }
string[] Since(int first) { lock(requests) return requests.Skip(first).ToArray(); }
ulong Address(string text) => ulong.Parse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
var server = Task.Run(async () =>
{
    using var socket = await listener.AcceptTcpClientAsync(token);
    socket.NoDelay = true;
    using var stream = socket.GetStream();
    using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, true);
    while (await reader.ReadLineAsync(token) is string line)
    {
        lock(requests) requests.Add(line);
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts[0] == "pokeAbsolute") continue; // mock only; no real memory is written.
        byte[] raw;
        if (parts[0] is "pointerPeek" or "pointerPeekMulti")
        {
            using var buffer = new MemoryStream();
            foreach (var group in line[(line.IndexOf(' ')+1)..].Split('*'))
            {
                var fields = group.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int n = int.Parse(fields[0], CultureInfo.InvariantCulture);
                ulong key = (ulong)long.Parse(fields[1], CultureInfo.InvariantCulture);
                Check(fields.Length >= 3, "Missing pointer offsets");
                buffer.Write(Expected(key,n));
            }
            raw = buffer.ToArray();
        }
        else if (parts[0] == "peekAbsoluteMulti")
        {
            using var buffer = new MemoryStream();
            for (int i=1; i<parts.Length; i+=2)
                buffer.Write(Expected(Address(parts[i]), int.Parse(parts[i+1])));
            raw = buffer.ToArray();
        }
        else
        {
            Check(parts[0] == "peekAbsolute" && parts.Length == 3, "Unexpected wire command: " + line);
            ulong address = Address(parts[1]);
            if (address == 0xBAD1) { await stream.WriteAsync(new byte[]{10}, token); continue; }
            if (address == 0xBAD2) { await stream.WriteAsync(new byte[]{65,66}, token); continue; }
            if (address == 0xBAD3) { await stream.WriteAsync(Encoding.ASCII.GetBytes("00g0000000000000\n"), token); continue; }
            raw = Expected(address, int.Parse(parts[2]));
        }
        var encoded = Encoding.ASCII.GetBytes(Convert.ToHexString(raw) + "\n");
        // Deliberately fragment header/data/terminator; TCP may coalesce these sends.
        for (int pos=0; pos<encoded.Length; )
        {
            int count = Math.Min(pos==0?1:4093,encoded.Length-pos);
            await stream.WriteAsync(encoded.AsMemory(pos,count),token);
            pos += count;
        }
    }
},token);
var client = SwitchSocketAsync.CreateInstance(new SwitchConnectionConfig {
    IP="127.0.0.1", Port=((IPEndPoint)listener.LocalEndpoint).Port, Protocol=SwitchProtocol.WiFi
});
var rows = new List<object>();
client.Connect();
try
{
    Check(client.MaximumTransferSize == 448 && client.BaseDelay == 64 &&
          client.DelayFactor == 256 && client.ReadTransferSizeOverride is null &&
          client.ReadInterChunkDelayMilliseconds is null, "Legacy defaults changed");
    async Task Measure(string profile, int size, int chunk)
    {
        int before = Count();
        var sw = Stopwatch.StartNew();
        var data = await client.ReadBytesAbsoluteAsync(0x100000, size, token);
        sw.Stop();
        Check(data.SequenceEqual(Expected(0x100000,size)), "Read data mismatch");
        var actual = Since(before);
        Check(actual.Length == (size + chunk - 1)/chunk, "Wrong command count");
        int consumed = 0;
        foreach (var command in actual)
        {
            var fields=command.Split(' ');
            Check(fields[0]=="peekAbsolute" && Address(fields[1])==0x100000UL+(ulong)consumed, "Wrong address/order");
            int n=int.Parse(fields[2]);
            Check(n==Math.Min(chunk,size-consumed), "Wrong chunk size");
            consumed+=n;
        }
        rows.Add(new {profile,size,chunk,requests=actual.Length,elapsedMs=sw.Elapsed.TotalMilliseconds});
        Console.WriteLine($"{profile} {size} bytes: {actual.Length} commands, {sw.Elapsed.TotalMilliseconds:F3} ms");
    }
    await Measure("legacy",448,448);
    await Measure("legacy",32768,448);
    client.ApplyPerformanceProfile(PerformanceProfile.Fast);
    Check(client.TcpNoDelay && client.ReadInterChunkDelayMilliseconds==0 && client.ReadTransferSizeOverride is null,"Fast default must not assume large-read support");
    await Measure("fast-profile-safe-chunk",32768,448);
    client.ApplyPerformanceProfile(PerformanceProfile.Fast,verifiedLargeReads:true);
    Check(client.ReadTransferSizeOverride==32768 && client.MaximumTransferSize==448 && client.BaseDelay==64 && client.DelayFactor==256,"Fast profile changed write defaults");
    await Measure("fast-profile-verified-large",32768,32768);
    client.ApplyPerformanceProfile(PerformanceProfile.Legacy);
    Check(!client.TcpNoDelay && client.ReadTransferSizeOverride is null && client.ReadInterChunkDelayMilliseconds is null,"Legacy restore failed");
    try { client.ApplyPerformanceProfile((PerformanceProfile)999); throw new Exception("Invalid profile accepted"); }
    catch(ArgumentOutOfRangeException) { Check(!client.TcpNoDelay,"Invalid profile changed settings"); }
    Console.WriteLine("Async Fast/Legacy profile and explicit large-read opt-in passed.");
    foreach(int chunk in new[]{4096,8192,16384,32768,65536,131072,262144,1048576})
    {
        client.ReadTransferSizeOverride=chunk;
        client.ReadInterChunkDelayMilliseconds=0;
        await Measure("opt-in-loopback",chunk,chunk);
        if(chunk<=131072) await Measure("opt-in-loopback",chunk+17,chunk);
    }
    var addresses = new Dictionary<ulong,int>{{0x5000,8},{0x7000,344},{0x6000,448}};
    int before=Count();
    var multi=await client.ReadBytesAbsoluteMultiAsync(addresses,token);
    Check(multi.SequenceEqual(addresses.SelectMany(x=>Expected(x.Key,x.Value))),"MultiRead order mismatch");
    Check(Count()==before+1,"MultiRead did not use one command");
    var adjacent=new Dictionary<ulong,int>{{0x1000,8},{0x1008,8},{0x1010,16},{0x2000,4},{0x2002,4},{0x800,8}};
    ISwitchConnectionAsync mergedConnection=client;
    before=Count();
    var original=await client.ReadBytesAbsoluteMultiAsync(adjacent,token);
    Check(Since(before)[0].Split(' ').Length==13,"Legacy MultiRead changed");
    before=Count();
    var merged=await mergedConnection.ReadBytesAbsoluteMultiCoalescedAsync(adjacent,token:token);
    var mergedWire=Since(before);
    Check(mergedWire.Length==1 && mergedWire[0]=="peekAbsoluteMulti 0x0000000000001000 32 0x0000000000002000 4 0x0000000000002002 4 0x0000000000000800 8","Coalescing wire/order mismatch");
    Check(original.SequenceEqual(merged),"Coalesced result differs");
    before=Count();
    await mergedConnection.ReadBytesAbsoluteMultiCoalescedAsync(adjacent,maxMergedBytes:16,token:token);
    Check(Since(before)[0].Split(' ').Length==11,"Merge cap not respected");
    Console.WriteLine("MultiRead: 6 original ranges -> 4 merged ranges; overlaps, gaps, reverse order and cap preserved.");
    var pointers = new PointerReadRequest[] {new(8,new long[]{100,20,-4}),new(344,new long[]{200,32})};
    ISwitchConnectionAsync legacy = client;
    before=Count();
    var fallback=await legacy.PointerPeekMultiAsync(pointers,token:token);
    Check(Count()==before+2,"Fallback must use single-chain commands");
    before=Count();
    var native=await legacy.PointerPeekMultiAsync(pointers,useNativeBatch:true,token:token);
    Check(Count()==before+1,"Native pointer batch should use one command");
    Check(Since(before)[0]=="pointerPeekMulti 8 100 20 -4 * 344 200 32","Native wire syntax mismatch");
    Check(native.SequenceEqual(fallback) && native.SequenceEqual(Expected(100,8).Concat(Expected(200,344))),"Pointer batch data/order mismatch");
    before=Count();
    try { await legacy.PointerPeekMultiAsync(Enumerable.Repeat(pointers[0],41).ToArray(),true,token); throw new Exception("Invalid batch accepted"); }
    catch(ArgumentOutOfRangeException) { Check(Count()==before,"Invalid batch sent a command"); }
    Console.WriteLine("Pointer batch: native 1 command, legacy fallback 2 commands, data/order and invalid count passed.");
    // Read-only configuration must not alter the original write chunk policy.
    before=Count();
    await client.WriteBytesAbsoluteAsync(new byte[900],0x8000,token);
    await client.ReadBytesAbsoluteAsync(0x9000,8,token); // ordering barrier
    var writes=Since(before).Where(x=>x.StartsWith("pokeAbsolute ")).ToArray();
    Check(writes.Length==3,"Read override changed write segmentation");
    Check(writes.Select(x=>(x.Split(' ')[2].Length-2)/2).SequenceEqual(new[]{448,448,4}),"Write chunk length mismatch");
    try { await client.ReadBytesAbsoluteAsync(0xBAD1,8,token); throw new Exception("Short frame was accepted"); }
    catch(InvalidDataException) { Check(!client.IsTransportDesynchronized,"Complete short LF lost alignment"); }
    Check((await client.ReadBytesAbsoluteAsync(0x9000,8,token)).SequenceEqual(Expected(0x9000,8)),"Recovery after short frame failed");
    try { await client.ReadBytesAbsoluteAsync(0xBAD3,8,token); throw new Exception("Invalid HEX frame was accepted"); }
    catch(InvalidDataException) { Check(!client.IsTransportDesynchronized,"Complete invalid HEX frame lost alignment"); }
    Check((await client.ReadBytesAbsoluteAsync(0x9000,8,token)).SequenceEqual(Expected(0x9000,8)),"Recovery after malformed HEX failed");
    Check(!client.TcpNoDelay,"Default TCP_NODELAY changed");
    client.TcpNoDelay=true;
    Check(client.TcpNoDelay,"Opt-in TCP_NODELAY setting failed");
    before=Count();
    using(var cancelled=new CancellationTokenSource())
    {
        cancelled.Cancel();
        try { await client.ReadBytesAbsoluteAsync(0x9000,8,cancelled.Token); throw new Exception("Pre-cancelled read accepted"); }
        catch(OperationCanceledException) {}
    }
    Check(Count()==before && !client.IsTransportDesynchronized,"Pre-cancelled call sent data or poisoned stream");
    Check((await client.ReadBytesAbsoluteAsync(0x9000,8,CancellationToken.None)).SequenceEqual(Expected(0x9000,8)),"Non-cancelable deadline path failed");
    var parallel=await Task.WhenAll(Enumerable.Range(0,16).Select(k=>client.ReadBytesAbsoluteAsync(0x9100UL+(ulong)k,8,token)));
    for(int k=0;k<parallel.Length;k++) Check(parallel[k].SequenceEqual(Expected(0x9100UL+(ulong)k,8)),"Concurrent caller result mismatch");
    Console.WriteLine("TCP NODELAY opt-in, pre-cancel, non-cancelable caller and 16 concurrent callers passed.");
    client.ResponseTimeout=TimeSpan.FromMilliseconds(250);
    try { await client.ReadBytesAbsoluteAsync(0xBAD2,8,CancellationToken.None); throw new Exception("Incomplete frame accepted"); }
    catch(TimeoutException) { Check(client.IsTransportDesynchronized,"Incomplete frame did not poison transport"); }
    Check(args.Length==1,"Report output path required");
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[0]))!);
    await File.WriteAllTextAsync(args[0],JsonSerializer.Serialize(new {
        environment="localhost mock TCP, no Switch hardware", sdk=Environment.Version.ToString(),
        tests="read contents, count, ordering, multi, write isolation, short frame and timeout", results=rows
    },new JsonSerializerOptions{WriteIndented=true}),token);
    Console.WriteLine("Legacy TCP DLL regression and loopback benchmark passed.");
}
finally
{
    client.Disconnect();
    Check(client.TcpNoDelay,"TCP_NODELAY configuration lost after socket recreation");
    stop.Cancel();
    try { await server; } catch(OperationCanceledException) { }
}


// Actual sync DLL: fragmented response, final buffer slicing, complete short-frame recovery.
using var syncStop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
using var syncListener = new TcpListener(IPAddress.Loopback,0);
syncListener.Start();
var syncServer = Task.Run(async () =>
{
    using var peer = await syncListener.AcceptTcpClientAsync(syncStop.Token);
    using var stream = peer.GetStream();
    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
    while (await reader.ReadLineAsync(syncStop.Token) is string line)
    {
        var fields = line.Split(' ');
        ulong address = Address(fields[1]);
        int n = int.Parse(fields[2]);
        if (address == 0xBAD1) { await stream.WriteAsync(new byte[]{10},syncStop.Token); continue; }
        var raw = Encoding.ASCII.GetBytes(Convert.ToHexString(Expected(address,n))+"\n");
        for (int pos=0;pos<raw.Length;)
        {
            int count=Math.Min(31,raw.Length-pos);
            await stream.WriteAsync(raw.AsMemory(pos,count),syncStop.Token);
            pos+=count;
        }
    }
},syncStop.Token);
var synchronous = new SwitchSocketSync(new SwitchConnectionConfig{IP="127.0.0.1",Port=((IPEndPoint)syncListener.LocalEndpoint).Port,Protocol=SwitchProtocol.WiFi});
synchronous.Connect();
try
{
    Check(synchronous.MaximumTransferSize==448 && synchronous.ReadDelayMilliseconds is null,"Sync legacy default changed");
    synchronous.ApplyPerformanceProfile(PerformanceProfile.Fast,verifiedLargeReads:true);
    Check(synchronous.TcpNoDelay && synchronous.ReadTransferSizeOverride==32768 && synchronous.ReadDelayMilliseconds==0 && synchronous.MaximumTransferSize==448,"Sync Fast profile changed write defaults");
    Check(synchronous.ReadBytesAbsolute(0x1000,4096).SequenceEqual(Expected(0x1000,4096)),"Sync Fast profile large read failed");
    synchronous.ApplyPerformanceProfile(PerformanceProfile.Legacy);
    Check(!synchronous.TcpNoDelay && synchronous.ReadTransferSizeOverride is null && synchronous.ReadDelayMilliseconds is null,"Sync Legacy restore failed");
    synchronous.ReadDelayMilliseconds=0;
    Check(synchronous.ReadBytesAbsolute(0x1000,4096).SequenceEqual(Expected(0x1000,4096)),"Sync fragmented read mismatch");
    try { synchronous.ReadBytesAbsolute(0xBAD1,8); throw new Exception("Sync short response accepted"); }
    catch(InvalidDataException) {}
    Check(synchronous.ReadBytesAbsolute(0x2000,8).SequenceEqual(Expected(0x2000,8)),"Sync short response recovery failed");
    Console.WriteLine("Sync TCP fragmented read, 4096-byte segmentation and short-frame recovery passed.");
}
finally
{
    synchronous.Disconnect();
    syncStop.Cancel();
    try { await syncServer; } catch(OperationCanceledException) {}
}
