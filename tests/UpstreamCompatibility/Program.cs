using System.Net;
using System.Net.Sockets;
using System.Text;
using SysBot.Base;

static void Check(bool success, string message) { if (!success) throw new Exception(message); }
static byte[] Data(int size) => Enumerable.Range(0,size).Select(i=>(byte)(i%251)).ToArray();
using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(45));
var token=cts.Token;
using var listener=new TcpListener(IPAddress.Loopback,0);
listener.Start();

var multi = new Dictionary<ulong,int>{{0x100,8},{0x200,16}};
var jumps = new long[]{256,32,-4};
var cases = new (byte[] Command, string Wire, int Length)[]
{
    (SwitchCommand.Peek(0x100,8),"peek 0x00000100 8",8),
    (SwitchCommand.PeekMain(0x100,8),"peekMain 0x0000000000000100 8",8),
    (SwitchCommand.PeekAbsolute(0x100,8),"peekAbsolute 0x0000000000000100 8",8),
    (SwitchCommand.PeekMulti(multi),"peekMulti 0x0000000000000100 8 0x0000000000000200 16",24),
    (SwitchCommand.PeekMainMulti(multi),"peekMainMulti 0x0000000000000100 8 0x0000000000000200 16",24),
    (SwitchCommand.PeekAbsoluteMulti(multi),"peekAbsoluteMulti 0x0000000000000100 8 0x0000000000000200 16",24),
    (SwitchCommand.PointerPeek(jumps,8),"pointerPeek 8 256 32 -4",8)
};
foreach(var entry in cases)
    Check(Encoding.ASCII.GetString(entry.Command)==entry.Wire+"\r\n","Command builder mismatch "+entry.Wire);
Check(Encoding.ASCII.GetString(SwitchCommand.PeekAbsoluteMulti(multi,false))==cases[5].Wire,"USB command syntax mismatch");

var server=Task.Run(async ()=>{
    using var socket=await listener.AcceptTcpClientAsync(token);
    socket.NoDelay=true;
    using var stream=socket.GetStream();
    using var reader=new StreamReader(stream,Encoding.ASCII,false,1024,true);
    foreach(var entry in cases)
    {
        var line=await reader.ReadLineAsync(token);
        Check(line==entry.Wire,"Unexpected command: "+line+" expected "+entry.Wire);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Convert.ToHexString(Data(entry.Length))+"\n"),token);
    }
    // Keep connection open until caller completes disconnect.
    await reader.ReadLineAsync(token);
},token);
var client=SwitchSocketAsync.CreateInstance(new SwitchConnectionConfig{IP="127.0.0.1",Port=((IPEndPoint)listener.LocalEndpoint).Port,Protocol=SwitchProtocol.WiFi});
client.Connect();
try
{
    var results=new[]{
        await client.ReadBytesAsync(0x100,8,token),
        await client.ReadBytesMainAsync(0x100,8,token),
        await client.ReadBytesAbsoluteAsync(0x100,8,token),
        await client.ReadBytesMultiAsync(multi,token),
        await client.ReadBytesMainMultiAsync(multi,token),
        await client.ReadBytesAbsoluteMultiAsync(multi,token),
        await client.PointerPeek(8,jumps,token)
    };
    for(int i=0;i<cases.Length;i++)
        Check(results[i].SequenceEqual(Data(cases[i].Length)), "Read content mismatch "+cases[i].Wire);
    Console.WriteLine($"Shared command bytes: {cases.Length} TCP + 1 USB syntax passed; real DLL TCP reads: {results.Length} passed.");
    Console.WriteLine("Scope: localhost fixture; no Switch or USB native I/O, no whole-application compatibility claim.");
}
finally
{
    client.Disconnect();
    cts.Cancel();
    try { await server; } catch(OperationCanceledException) {}
}
