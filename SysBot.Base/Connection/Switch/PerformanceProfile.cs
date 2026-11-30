using System;

namespace SysBot.Base;

/// <summary>Opt-in local transport configuration; not a new wire protocol or firmware negotiation.</summary>
public enum PerformanceProfile { Legacy, Fast }

/// <summary>Apply while idle. Large reads require explicit confirmation of the firmware's capability.</summary>
public static class PerformanceProfileExtensions
{
    public const int FastReadChunkBytes = 32 * 1024;

    private static bool IsFast(PerformanceProfile profile) => profile switch
    {
        PerformanceProfile.Legacy => false,
        PerformanceProfile.Fast => true,
        _ => throw new ArgumentOutOfRangeException(nameof(profile)),
    };

    /// <summary>Does not send commands to the console or change MaximumTransferSize/write pacing.</summary>
    public static void ApplyPerformanceProfile(this SwitchSocketAsync socket, PerformanceProfile profile, bool verifiedLargeReads = false)
    {
        ArgumentNullException.ThrowIfNull(socket);
        bool fast = IsFast(profile);
        socket.TcpNoDelay = fast;
        socket.ReadInterChunkDelayMilliseconds = fast ? 0 : null;
        socket.ReadTransferSizeOverride = fast && verifiedLargeReads ? FastReadChunkBytes : null;
    }

    public static void ApplyPerformanceProfile(this SwitchSocketSync socket, PerformanceProfile profile, bool verifiedLargeReads = false)
    {
        ArgumentNullException.ThrowIfNull(socket);
        bool fast = IsFast(profile);
        socket.TcpNoDelay = fast;
        socket.ReadDelayMilliseconds = fast ? 0 : null;
        socket.ReadTransferSizeOverride = fast && verifiedLargeReads ? FastReadChunkBytes : null;
    }

    /// <summary>USB only changes host read pacing; firmware profile is separately configured.</summary>
    public static void ApplyPerformanceProfile(this SwitchUSB socket, PerformanceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(socket);
        socket.ReadDelayMilliseconds = IsFast(profile) ? 0 : 1;
    }
}
