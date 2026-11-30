using System;
using System.IO;

namespace SysBot.Base;

// Shared pure planner. It does not submit USB transfers or assume that
// a successful endpoint call filled its requested buffer.
internal static class UsbPayloadReadPlan
{
    internal static bool IsSupportedOverride(int size) =>
        size is 4096 or 8192 or 16384 or 32768 or 65536 or 131072;

    internal static int Next(int total,int offset,int cap)
    {
        if(total<0 || offset<0 || offset>total || cap<=0)
            throw new ArgumentOutOfRangeException(nameof(cap),"Invalid USB payload read plan.");
        return Math.Min(cap,total-offset);
    }

    internal static int Advance(int offset,int requested,int received)
    {
        if(requested<=0 || received<=0 || received>requested)
            throw new IOException($"Invalid USB payload progress: {received}/{requested}.");
        return checked(offset+received);
    }
}
