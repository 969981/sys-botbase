using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SysBot.Base;
using var img = new Image<Rgba32>(3,2);
img[1,0]=new Rgba32(10,20,30,10);
img[2,0]=new Rgba32(13,23,33,100);
using var stream=new MemoryStream();
img.SaveAsPng(stream);
using var screen=new SwitchScreenshot(stream.ToArray());
var compare=new RegionScreenshotComparer(1,0,2,1,new Rgba32(13,21,29,1),2);
if(compare.GetColorOfRect(screen)!=new Rgba32(11,21,31,255)||!compare.Compare(screen)||compare.CompareRange(screen)!=4) throw new Exception("Legacy screenshot semantics mismatch");
compare.DeadZone=1;
if(compare.Compare(screen)||new MultiRangeCompare<RegionScreenshotComparer>(new[]{compare}).Compare(screen)) throw new Exception("Tolerance mismatch");
try { new RegionScreenshotComparer(2,0,2,1,default).Compare(screen); throw new Exception("Invalid region accepted"); } catch(ArgumentOutOfRangeException){}
Console.WriteLine("ACNH screenshot API smoke passed.");

string? observedMessage=null, observedIdentity=null;
Action<string,string> handler=(message,identity)=>{observedMessage=message;observedIdentity=identity;};
LogUtil.Forwarders.Add(handler);
try {
    LogUtil.LogInfo("test-message","test-identity");
    if(observedMessage!="test-message"||observedIdentity!="test-identity") throw new Exception("Legacy logging argument order mismatch");
    LogUtil.LogError("test-error","test-identity");
    if(observedMessage!="test-error"||observedIdentity!="test-identity") throw new Exception("Legacy error logging mismatch");
} finally { LogUtil.Forwarders.Remove(handler); }
Console.WriteLine("ACNH legacy delegate logging smoke passed.");
