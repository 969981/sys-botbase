using System.Diagnostics;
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
    client.ResponseTimeout=TimeSpan.FromMilliseconds(250);
    try { await client.ReadBytesAbsoluteAsync(0xBAD2,8,token); throw new Exception("Incomplete frame accepted"); }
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
    stop.Cancel();
    try { await server; } catch(OperationCanceledException) { }
}
