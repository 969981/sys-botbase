using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SysBot.Base;

if(args.Length==0 || args[0]=="--help")
{
    Console.WriteLine("DevicePerformance wifi IP PORT legacy|fast FIRMWARE_LABEL COUNT REPORT [HEX_ADDRESS SIZE [large]]");
    Console.WriteLine("DevicePerformance usb PORT legacy|fast FIRMWARE_LABEL COUNT REPORT [HEX_ADDRESS SIZE]");
    Console.WriteLine("DevicePerformance --self-test REPORT_DIRECTORY");
    Console.WriteLine("Default: getVersion only. Optional explicit readable address enables read-only memory benchmark; no writes or configuration commands. Stop other bot clients before running. FIRMWARE_LABEL is operator supplied, not detected.");
    return;
}
if(args[0]=="--self-test")
{
    if(args.Length!=2) throw new ArgumentException("Expected report directory.");
    await SelfTest(args[1]);
    return;
}
if(args[0]!="wifi" && args[0]!="usb") throw new ArgumentException("Expected wifi or usb.");
bool wifi=args[0]=="wifi";
int first=wifi?3:2;
if(args.Length<first+4 || args.Length>first+7) throw new ArgumentException("See --help.");
string? ip=wifi?args[1]:null;
if(wifi && !IPAddress.TryParse(ip,out _)) throw new ArgumentException("Use explicit device IP.");
int port=int.Parse(args[first-1],CultureInfo.InvariantCulture);
if(port<1 || port>65535) throw new ArgumentOutOfRangeException(nameof(port));
var profile=args[first] switch{"legacy"=>PerformanceProfile.Legacy,"fast"=>PerformanceProfile.Fast,_=>throw new ArgumentException("Expected legacy or fast.")};
string firmware=args[first+1];
int count=int.Parse(args[first+2],CultureInfo.InvariantCulture);
if(count<1||count>10000) throw new ArgumentOutOfRangeException(nameof(count));
string report=args[first+3];
ulong? address=null;
int size=0;
bool large=false;
if(args.Length>first+4)
{
    if(args.Length<first+6) throw new ArgumentException("Specify both address and size.");
    string hex=args[first+4];
    if(hex.StartsWith("0x",StringComparison.OrdinalIgnoreCase)) hex=hex[2..];
    address=ulong.Parse(hex,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture);
    size=int.Parse(args[first+5],CultureInfo.InvariantCulture);
    if(size<1||size>32768 || address.Value==0 || address.Value>ulong.MaxValue-(ulong)(size-1))
        throw new ArgumentOutOfRangeException(nameof(size),"Use a known readable range of 1..32768 bytes.");
    if(args.Length==first+7)
    {
        if(!wifi||profile!=PerformanceProfile.Fast||args[first+6]!="large") throw new ArgumentException("large requires Wi-Fi Fast and verified firmware support.");
        large=true;
    }
}
if(wifi)
{
    var client=SwitchSocketAsync.CreateInstance(new SwitchConnectionConfig{IP=ip!,Port=port,Protocol=SwitchProtocol.WiFi});
    client.ApplyPerformanceProfile(profile,large);
    client.ResponseTimeout=TimeSpan.FromSeconds(10);
    await Run(client,client.Connect,client.Disconnect,"wifi",profile,firmware,large,count,address,size,report,null,false);
}
else
{
    var client=new SwitchUSBAsync(port);
    client.ApplyPerformanceProfile(profile);
    await Run(client,client.Connect,client.Disconnect,"usb",profile,firmware,false,count,address,size,report,null,false);
}

static async Task Run(ISwitchConnectionAsync client,Action connect,Action disconnect,string transport,PerformanceProfile profile,string firmware,bool large,int count,ulong? address,int size,string path,byte[]? expected,bool simulated)
{
    int warmup=Math.Min(count,20);
    var samples=new long[count];
    int completed=0;
    long allocation=0;
    double elapsed=0;
    string? version=null;
    Exception? failure=null;
    bool attempted=false;
    using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(20));
    ConsoleCancelEventHandler cancel=(_,e)=>{e.Cancel=true;stop.Cancel();};
    Console.CancelKeyPress+=cancel;
    async Task Probe()
    {
        stop.Token.ThrowIfCancellationRequested();
        if(address is ulong a)
        {
            var data=await client.ReadBytesAbsoluteAsync(a,size,stop.Token);
            if(data.Length!=size) throw new IOException("Read response length mismatch.");
            if(expected is not null && !data.AsSpan().SequenceEqual(expected)) throw new IOException("Fixture payload mismatch.");
        }
        else
        {
            string actual=(await client.GetBotbaseVersion(stop.Token)).Trim();
            if(actual!=version) throw new IOException("Version response changed.");
        }
    }
    try
    {
        attempted=true;
        connect();
        version=(await client.GetBotbaseVersion(stop.Token)).Trim();
        if(string.IsNullOrWhiteSpace(version)||version.Any(char.IsControl)) throw new IOException("Invalid version response.");
        for(int i=0;i<warmup;i++) await Probe();
        long beginAlloc=GC.GetTotalAllocatedBytes(true);
        long begin=Stopwatch.GetTimestamp();
        try
        {
            for(int i=0;i<count;i++)
            {
                long start=Stopwatch.GetTimestamp();
                await Probe();
                samples[i]=Stopwatch.GetTimestamp()-start;
                completed++;
            }
        }
        finally
        {
            elapsed=Stopwatch.GetElapsedTime(begin).TotalSeconds;
            allocation=GC.GetTotalAllocatedBytes(true)-beginAlloc;
        }
    }
    catch(Exception ex){failure=ex;}
    finally
    {
        if(attempted) try{disconnect();}catch(Exception ex){failure??=ex;}
        Console.CancelKeyPress-=cancel;
    }
    Array.Sort(samples,0,completed);
    double? Percentile(double p)=>completed==0?null:samples[Math.Max(0,(int)Math.Ceiling(p*completed)-1)]*1000.0/Stopwatch.Frequency;
    var result=new{
        scope=simulated?"local fixture; not hardware":"operator-run device probe; no device CPU/temperature measurements",
        transport,hostProfile=profile.ToString(),firmwareLabel=firmware,firmwareLabelVerified=false,
        version,largeReads=large,operation=address.HasValue?"read-memory":"getVersion",readBytes=address.HasValue?size:0,
        requested=count,completed,warmup,errors=failure is null?0:1,error=failure?.Message,elapsedSeconds=elapsed,
        operationsPerSecond=elapsed>0?completed/elapsed:0,
        payloadMiBPerSecond=address.HasValue&&elapsed>0?(long)completed*size/1048576.0/elapsed:0,
        p50Ms=Percentile(.5),p95Ms=Percentile(.95),p99Ms=Percentile(.99),maxMs=Percentile(1),
        processAllocatedBytes=allocation,byteVerification=address.HasValue?(expected is null?"length-only; live memory may change":"fixture exact bytes"):"stable version",
        sdk=Environment.Version.ToString(),os=Environment.OSVersion.ToString(),
        assembly=typeof(SwitchSocketAsync).Assembly.FullName,utc=DateTimeOffset.UtcNow
    };
    path=Path.GetFullPath(path); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    await File.WriteAllTextAsync(path,JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
    Console.WriteLine($"Device probe {transport}/{profile}/{result.operation}: {completed}/{count}, errors={result.errors}; P50/P95/P99 {result.p50Ms:F3}/{result.p95Ms:F3}/{result.p99Ms:F3} ms; {result.operationsPerSecond:F1} ops/s.");
    if(failure is not null) throw new IOException("Device probe failed; report saved.",failure);
}

static async Task SelfTest(string dir)
{
    foreach(var test in new[]{("version-legacy",PerformanceProfile.Legacy,false,false),("read-fast",PerformanceProfile.Fast,true,false),("read-fast-large",PerformanceProfile.Fast,true,true)})
    {
        const ulong address=0x10000;
        const int size=32768,count=3;
        byte[] expected=Enumerable.Range(0,size).Select(i=>(byte)(i%251)).ToArray();
        using var listener=new TcpListener(IPAddress.Loopback,0);
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        listener.Start();
        int commands=0;
        int maxChunk=0;
        var server=Task.Run(async()=>{
            using var peer=await listener.AcceptTcpClientAsync(stop.Token);
            peer.NoDelay=true;
            using var stream=peer.GetStream();
            using var reader=new StreamReader(stream,Encoding.ASCII,false,4096,true);
            while(await reader.ReadLineAsync(stop.Token) is string line)
            {
                if(line=="getVersion")
                {
                    await stream.WriteAsync("2.5\n"u8.ToArray(),stop.Token);
                    continue;
                }
                var fields=line.Split(' ');
                if(fields.Length!=3||fields[0]!="peekAbsolute") throw new IOException("Unexpected probe command.");
                ulong a=ulong.Parse(fields[1][2..],NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture);
                int n=int.Parse(fields[2],CultureInfo.InvariantCulture);
                if(a<address||a-address>size||n<1||n>size-(int)(a-address))throw new IOException("Invalid fixture read.");
                maxChunk=Math.Max(maxChunk,n);commands++;
                var frame=Encoding.ASCII.GetBytes(Convert.ToHexString(expected.AsSpan((int)(a-address),n))+"\n");
                await stream.WriteAsync(frame,stop.Token);
            }
        });
        var client=SwitchSocketAsync.CreateInstance(new SwitchConnectionConfig{IP="127.0.0.1",Port=((IPEndPoint)listener.LocalEndpoint).Port,Protocol=SwitchProtocol.WiFi});
        client.ApplyPerformanceProfile(test.Item2,test.Item4);
        try
        {
            await Run(client,client.Connect,client.Disconnect,"wifi",test.Item2,"fixture",test.Item4,count,test.Item3?address:null,test.Item3?size:0,Path.Combine(dir,test.Item1+".json"),test.Item3?expected:null,true);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
            int expectedCommands=test.Item3?2*count*(test.Item4?1:74):0;
            if(commands!=expectedCommands||maxChunk!=(test.Item3?(test.Item4?32768:448):0))throw new IOException("Fixture chunk policy mismatch.");
        }
        finally{stop.Cancel();}
    }
    Console.WriteLine("DevicePerformance self-test: version-only, safe chunks, verified large read passed (host only).");
}
