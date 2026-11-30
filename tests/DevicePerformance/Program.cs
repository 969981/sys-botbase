using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SysBot.Base;

if(args.Length==0 || args[0]=="--help")
{
    Console.WriteLine("DevicePerformance wifi IP PORT legacy|fast FIRMWARE_LABEL COUNT REPORT [HEX_ADDRESS SIZE [large]] [--metrics|--metrics-extended]");
    Console.WriteLine("DevicePerformance usb PORT legacy|fast FIRMWARE_LABEL COUNT REPORT [HEX_ADDRESS SIZE] [--usb-chunk=BYTES] [--metrics|--metrics-extended]");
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
bool extendedMetrics=args[^1]=="--metrics-extended";
bool metrics=extendedMetrics||args[^1]=="--metrics";
if(metrics) args=args[..^1];
int? usbChunk=null;
if(args.Length>0&&args[^1].StartsWith("--usb-chunk=",StringComparison.Ordinal))
{
    usbChunk=int.Parse(args[^1]["--usb-chunk=".Length..],CultureInfo.InvariantCulture);
    args=args[..^1];
}
if(args.Length==0) throw new ArgumentException("See --help.");
if(args[0]!="wifi" && args[0]!="usb") throw new ArgumentException("Expected wifi or usb.");
bool wifi=args[0]=="wifi";
if(wifi&&usbChunk.HasValue) throw new ArgumentException("--usb-chunk is USB-only.");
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
    int maxSize=wifi?32768:131072;
    if(size<1||size>maxSize || address.Value==0 || address.Value>ulong.MaxValue-(ulong)(size-1))
        throw new ArgumentOutOfRangeException(nameof(size),$"Use a known readable range of 1..{maxSize} bytes.");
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
    await Run(client,client.Connect,client.Disconnect,"wifi",profile,firmware,large,count,address,size,report,null,false,metrics,extendedMetrics);
}
else
{
    var client=new SwitchUSBAsync(port);
    client.ApplyPerformanceProfile(profile);
    client.ReadTransferSizeOverride=usbChunk;
    await Run(client,client.Connect,client.Disconnect,"usb",profile,firmware,false,count,address,size,report,null,false,metrics,extendedMetrics);
}

static async Task Run(ISwitchConnectionAsync client,Action connect,Action disconnect,string transport,PerformanceProfile profile,string firmware,bool large,int count,ulong? address,int size,string path,byte[]? expected,bool simulated,bool metrics,bool extendedMetrics)
{
    int warmup=Math.Min(count,20);
    var samples=new long[count];
    int completed=0;
    long allocation=0;
    double elapsed=0;
    string? version=null;
    Exception? failure=null;
    bool attempted=false;
    FirmwarePerformanceCounter[]? metricsBefore=null,metricsAfter=null;
    FirmwarePerformanceDelta[]? metricsDelta=null;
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
        if(metrics) metricsBefore=await (extendedMetrics?client.GetExtendedFirmwarePerformanceSnapshotAsync(stop.Token):client.GetFirmwarePerformanceSnapshotAsync(stop.Token));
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
        if(metrics && metricsBefore is not null)
        {
            metricsAfter=await (extendedMetrics?client.GetExtendedFirmwarePerformanceSnapshotAsync(stop.Token):client.GetFirmwarePerformanceSnapshotAsync(stop.Token));
            metricsDelta=metricsBefore.Zip(metricsAfter,FirmwarePerformanceDelta.Between).ToArray();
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
        usbPayloadChunkOverride=client is SwitchUSB usbClient?usbClient.ReadTransferSizeOverride:null,
        version,largeReads=large,operation=address.HasValue?"read-memory":"getVersion",readBytes=address.HasValue?size:0,
        requested=count,completed,warmup,errors=failure is null?0:1,error=failure?.Message,elapsedSeconds=elapsed,
        operationsPerSecond=elapsed>0?completed/elapsed:0,
        payloadMiBPerSecond=address.HasValue&&elapsed>0?(long)completed*size/1048576.0/elapsed:0,
        p50Ms=Percentile(.5),p95Ms=Percentile(.95),p99Ms=Percentile(.99),maxMs=Percentile(1),
        processAllocatedBytes=allocation,byteVerification=address.HasValue?(expected is null?"length-only; live memory may change":"fixture exact bytes"):"stable version",
        firmwareMetricsRequested=metrics,firmwareExtendedMetricsRequested=extendedMetrics,firmwareMetricsBefore=metricsBefore,firmwareMetricsAfter=metricsAfter,firmwareMetricsDelta=metricsDelta,
        firmwareMetricsScope=metrics?"Sequential snapshots; diagnostic traffic perturbs rx/lock/flush/sleep. Stages overlap. Since-boot maximum is not interval maximum.":null,
        sdk=Environment.Version.ToString(),os=Environment.OSVersion.ToString(),
        assembly=typeof(SwitchSocketAsync).Assembly.FullName,utc=DateTimeOffset.UtcNow
    };
    path=Path.GetFullPath(path); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    await File.WriteAllTextAsync(path,JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
    Console.WriteLine($"Device probe {transport}/{profile}/{result.operation}: {completed}/{count}, errors={result.errors}; P50/P95/P99 {result.p50Ms:F3}/{result.p95Ms:F3}/{result.p99Ms:F3} ms; {result.operationsPerSecond:F1} ops/s.");
    if(metricsDelta is not null) foreach(var d in metricsDelta) Console.WriteLine($"Firmware {d.Stage}: {d.Count} calls, {d.TotalMilliseconds:F3} ms total, {d.AverageMilliseconds:F6} ms/call, errors={d.Errors}.");
    if(failure is not null) throw new IOException("Device probe failed; report saved.",failure);
}

static async Task SelfTest(string dir)
{
    var before=FirmwarePerformanceCounter.Parse("read","P1 read 1 1000 4 20 10 64 1\n"u8);
    var after=FirmwarePerformanceCounter.Parse("read","P1 read 1 1000 6 50 20 128 1\0"u8);
    var delta=FirmwarePerformanceDelta.Between(before,after);
    if(delta.Count!=2||delta.TotalMilliseconds!=30||delta.AverageMilliseconds!=15||delta.Bytes!=64||delta.Errors!=0||delta.SinceBootMaxMilliseconds!=20)
        throw new IOException("P1 delta mismatch.");
    foreach(string bad in new[]{"P2 read 1 1000 4 20 10 64 1\n","P1 other 1 1000 4 20 10 64 1\n","P1 read 1 0 4 20 10 64 1\n","P1 read 1 1000 -4 20 10 64 1\n","P1 read 1 1000 4 20 10 64 5\n","P1 read 1 1000 4 20 10 64 1","P1 read 1 1000 4 20 10 64 1\nextra\n"})
    {
        try{FirmwarePerformanceCounter.Parse("read",Encoding.ASCII.GetBytes(bad));throw new Exception("Malformed P1 accepted.");}
        catch(InvalidDataException){}
    }
    try{FirmwarePerformanceDelta.Between(after,before);throw new Exception("Counter reset accepted.");}catch(InvalidDataException){}
    try{FirmwarePerformanceDelta.Between(before,after with {Enabled=false});throw new Exception("Disabled counter accepted.");}catch(InvalidDataException){}
    try{FirmwarePerformanceDelta.Between(before,after with {Count=ulong.MaxValue});throw new Exception("Saturated counter accepted.");}catch(InvalidDataException){}
    foreach(var test in new[]{("version-legacy",PerformanceProfile.Legacy,false,false,false,false),("read-fast",PerformanceProfile.Fast,true,false,false,false),("read-fast-large",PerformanceProfile.Fast,true,true,false,false),("read-fast-metrics",PerformanceProfile.Fast,true,true,true,false),("read-fast-extended",PerformanceProfile.Fast,true,true,true,true)})
    {
        const ulong address=0x10000;
        const int size=32768,count=3;
        byte[] expected=Enumerable.Range(0,size).Select(i=>(byte)(i%251)).ToArray();
        using var listener=new TcpListener(IPAddress.Loopback,0);
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        listener.Start();
        int commands=0;
        int maxChunk=0,queries=0;
        long bytes=0;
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
                if(line.StartsWith("getPerfStats ",StringComparison.Ordinal))
                {
                    string stage=line["getPerfStats ".Length..];
                    if(!test.Item5||(!FirmwarePerformanceExtensions.Stages.Contains(stage)&&!(test.Item6&&FirmwarePerformanceExtensions.ExtendedHexStages.Contains(stage)))) throw new IOException("Unexpected metrics query.");
                    queries++;
                    int c=stage=="read"||stage=="command"||stage=="hexencode"||stage=="hexwrite"?commands:0;
                    long b=stage=="read"||stage=="hexencode"?bytes:stage=="hexwrite"?bytes*2:0;
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"P1 {stage} 1 1000 {c} {c*2L} {(c>0?2:0)} {b} 0\n"),stop.Token);
                    continue;
                }
                var fields=line.Split(' ');
                if(fields.Length!=3||fields[0]!="peekAbsolute") throw new IOException("Unexpected probe command.");
                ulong a=ulong.Parse(fields[1][2..],NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture);
                int n=int.Parse(fields[2],CultureInfo.InvariantCulture);
                if(a<address||a-address>size||n<1||n>size-(int)(a-address))throw new IOException("Invalid fixture read.");
                maxChunk=Math.Max(maxChunk,n);commands++;bytes+=n;
                var frame=Encoding.ASCII.GetBytes(Convert.ToHexString(expected.AsSpan((int)(a-address),n))+"\n");
                await stream.WriteAsync(frame,stop.Token);
            }
        });
        var client=SwitchSocketAsync.CreateInstance(new SwitchConnectionConfig{IP="127.0.0.1",Port=((IPEndPoint)listener.LocalEndpoint).Port,Protocol=SwitchProtocol.WiFi});
        client.ApplyPerformanceProfile(test.Item2,test.Item4);
        try
        {
            await Run(client,client.Connect,client.Disconnect,"wifi",test.Item2,"fixture",test.Item4,count,test.Item3?address:null,test.Item3?size:0,Path.Combine(dir,test.Item1+".json"),test.Item3?expected:null,true,test.Item5,test.Item6);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
            int expectedCommands=test.Item3?2*count*(test.Item4?1:74):0;
            if(commands!=expectedCommands||maxChunk!=(test.Item3?(test.Item4?32768:448):0))throw new IOException("Fixture chunk policy mismatch.");
            if(queries!=(test.Item6?26:test.Item5?22:0)) throw new IOException("Unexpected metric query count.");
            if(test.Item5)
            {
                using var report=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir,test.Item1+".json")));
                var read=report.RootElement.GetProperty("firmwareMetricsDelta").EnumerateArray().Single(x=>x.GetProperty("Stage").GetString()=="read");
                if(read.GetProperty("Count").GetUInt64()!=count||read.GetProperty("Bytes").GetUInt64()!=count*size||read.GetProperty("TotalMilliseconds").GetDouble()!=count*2)throw new IOException("Measured delta report mismatch.");
                var rows=report.RootElement.GetProperty("firmwareMetricsDelta");
                if(rows.GetArrayLength()!=(test.Item6?13:11))throw new IOException("Snapshot schema mismatch.");
                if(test.Item6) {
                    var write=rows.EnumerateArray().Single(x=>x.GetProperty("Stage").GetString()=="hexwrite");
                    if(write.GetProperty("Bytes").GetUInt64()!=2UL*count*size)throw new IOException("Extended ASCII byte count mismatch.");
                }
            }
        }
        finally{stop.Cancel();}
    }
    Console.WriteLine("DevicePerformance self-test: version-only, safe chunks, verified large read, P1 parsing and snapshot deltas passed (host only).");
}
