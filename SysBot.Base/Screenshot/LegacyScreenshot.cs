using System;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace SysBot.Base;

/// <summary>Encoded Switch screenshot. Ownership belongs to the caller.</summary>
public class SwitchScreenshot : IDisposable
{
    public Image<Rgba32> SwitchImage { get; private set; }

    public SwitchScreenshot(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        // Identify dimensions before allocating decoded pixels. The transport also bounds the frame.
        if (data.Length == 0 || data.Length > 32 * 1024 * 1024)
            throw new ArgumentException("Invalid screenshot size.", nameof(data));
        var info = Image.Identify(data);
        if (info is null || info.Width <= 0 || info.Height <= 0 ||
            info.Width > 4096 || info.Height > 4096)
            throw new ArgumentException("Invalid screenshot dimensions.", nameof(data));
        SwitchImage = Image.Load<Rgba32>(data);
    }

    public void Dispose() => SwitchImage.Dispose();
}

public interface IScreenshotComparer
{
    bool Compare(SwitchScreenshot screen);
    int CompareRange(SwitchScreenshot screen);
}

public class RegionScreenshotComparer : IScreenshotComparer
{
    public readonly int X;
    public readonly int Y;
    public readonly int XSize;
    public readonly int YSize;
    public readonly Rgba32 ExpectedColor;
    public int DeadZone { get; set; }

    public RegionScreenshotComparer(int x, int y, int xSize, int ySize, Rgba32 expectedColor, int deadZone = 15)
    {
        X = x;
        Y = y;
        XSize = xSize;
        YSize = ySize;
        ExpectedColor = expectedColor;
        DeadZone = deadZone;
    }

    public Rgba32 GetColorOfRect(SwitchScreenshot screen)
    {
        ArgumentNullException.ThrowIfNull(screen);
        var image = screen.SwitchImage;
        if (X < 0 || Y < 0 || XSize <= 0 || YSize <= 0 ||
            X > image.Width - XSize || Y > image.Height - YSize)
            throw new ArgumentOutOfRangeException(nameof(screen), "Screenshot region is outside the image.");
        long r = 0, g = 0, b = 0;
        long count = (long)XSize * YSize;
        for (int x = X; x < X + XSize; x++)
        for (int y = Y; y < Y + YSize; y++)
        {
            var pixel = image[x, y];
            r += pixel.R;
            g += pixel.G;
            b += pixel.B;
        }
        return new Rgba32((byte)(r / count), (byte)(g / count), (byte)(b / count));
    }

    public bool Compare(SwitchScreenshot screen)
    {
        var actual = GetColorOfRect(screen);
        return InRange(actual.R, ExpectedColor.R) &&
               InRange(actual.G, ExpectedColor.G) &&
               InRange(actual.B, ExpectedColor.B);
    }

    private bool InRange(byte actual, byte expected) =>
        actual >= Math.Max((long)expected - DeadZone, 0) &&
        actual <= Math.Min((long)expected + DeadZone, 255);

    public int CompareRange(SwitchScreenshot screen)
    {
        var actual = GetColorOfRect(screen);
        return Math.Abs(ExpectedColor.R - actual.R) +
               Math.Abs(ExpectedColor.G - actual.G) +
               Math.Abs(ExpectedColor.B - actual.B);
    }
}

public class MultiRangeCompare<T> where T : IScreenshotComparer
{
    public readonly T[] Comparers;
    public MultiRangeCompare(T[] comparers) => Comparers = comparers ?? throw new ArgumentNullException(nameof(comparers));

    public bool Compare(SwitchScreenshot screen)
    {
        foreach (var comparer in Comparers)
            if (!comparer.Compare(screen))
                return false;
        return true;
    }
}
