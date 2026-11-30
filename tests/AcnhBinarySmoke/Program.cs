using SysBot.Base;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using System.Reflection;
var target = typeof(RegionScreenshotComparer).Assembly;
Console.WriteLine(target.FullName);
Console.WriteLine(target.Location);
var comparer = new RegionScreenshotComparer(0,0,1,1,new Rgba32(10,20,30,255),2);
using var image = new Image<Rgba32>(1,1);
image[0,0]=new Rgba32(10,20,30,255);
using var stream = new MemoryStream();
image.SaveAsPng(stream);
var screenshot = new SwitchScreenshot(stream.ToArray());
try {
    if (!comparer.Compare(screenshot)) throw new Exception("Screenshot ABI smoke failed");
} finally { screenshot.SwitchImage.Dispose(); }
Action<string,string> callback=(message,identity)=>{};
LogUtil.Forwarders.Add(callback);
try { LogUtil.LogInfo("ABI smoke", "test"); }
finally { LogUtil.Forwarders.Remove(callback); }
Console.WriteLine("Legacy consumer ABI smoke passed (screenshot and delegate logging; no bot startup or hardware).");
