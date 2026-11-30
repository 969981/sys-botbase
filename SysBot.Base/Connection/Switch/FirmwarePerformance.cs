using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Base;

/// <summary>One cumulative P1 firmware counter. MaxTicks is a since-boot maximum.</summary>
public sealed record FirmwarePerformanceCounter(string Stage, bool Enabled, ulong TickFrequency, ulong Count, ulong TotalTicks, ulong MaxTicks, ulong Bytes, ulong Errors)
{
    public static FirmwarePerformanceCounter Parse(string stage, ReadOnlySpan<byte> reply)
    {
        if (reply.Length == 0 || reply.Length > 192) throw new InvalidDataException("Invalid P1 frame length.");
        // Accept exactly one TCP LF or one USB NUL terminator; CRLF also accepted.
        if (reply[^1] != (byte)'\n' && reply[^1] != 0)
            throw new InvalidDataException("Missing P1 frame terminator.");
        bool tcp = reply[^1] == (byte)'\n';
        reply = reply[..^1];
        if (tcp && reply.Length > 0 && reply[^1] == (byte)'\r') reply = reply[..^1];
        foreach (byte b in reply)
            if (b < 32 || b > 126) throw new InvalidDataException("Non-ASCII P1 field.");
        string[] f = Encoding.ASCII.GetString(reply).Split(' ');
        if (f.Length != 9 || f[0] != "P1" || f[1] != stage || (f[2] != "0" && f[2] != "1"))
            throw new InvalidDataException("Unexpected P1 schema or stage.");
        ulong Number(int i)
        {
            if (!ulong.TryParse(f[i], NumberStyles.None, CultureInfo.InvariantCulture, out ulong v))
                throw new InvalidDataException("Invalid P1 counter.");
            return v;
        }
        var row = new FirmwarePerformanceCounter(stage,f[2]=="1",Number(3),Number(4),Number(5),Number(6),Number(7),Number(8));
        if (row.TickFrequency==0 || row.Errors>row.Count || row.MaxTicks>row.TotalTicks)
            throw new InvalidDataException("Inconsistent P1 counter.");
        return row;
    }
}

/// <summary>Counter differences; interval maximum cannot be recovered from cumulative maxima.</summary>
public sealed record FirmwarePerformanceDelta(string Stage, ulong Count, ulong TotalTicks, ulong Bytes, ulong Errors, double TotalMilliseconds, double? AverageMilliseconds, double SinceBootMaxMilliseconds)
{
    public static FirmwarePerformanceDelta Between(FirmwarePerformanceCounter before,FirmwarePerformanceCounter after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (before.Stage!=after.Stage || !before.Enabled || !after.Enabled ||
            before.TickFrequency==0 || before.TickFrequency!=after.TickFrequency ||
            after.Count<before.Count || after.TotalTicks<before.TotalTicks || after.MaxTicks<before.MaxTicks ||
            after.Bytes<before.Bytes || after.Errors<before.Errors)
            throw new InvalidDataException("Counter disabled, reset or incompatible.");
        if (after.Count==ulong.MaxValue || after.TotalTicks==ulong.MaxValue ||
            after.Bytes==ulong.MaxValue || after.Errors==ulong.MaxValue)
            throw new InvalidDataException("Saturated counter; interval is not reliable.");
        ulong count=after.Count-before.Count,ticks=after.TotalTicks-before.TotalTicks,errors=after.Errors-before.Errors;
        if(errors>count || (count==0 && ticks!=0)) throw new InvalidDataException("Inconsistent interval.");
        double ms=ticks*1000.0/after.TickFrequency;
        return new(after.Stage,count,ticks,after.Bytes-before.Bytes,errors,ms,count==0?null:ms/count,after.MaxTicks*1000.0/after.TickFrequency);
    }
}

public static class FirmwarePerformanceExtensions
{
    public static IReadOnlyList<string> Stages { get; } = Array.AsReadOnly(new[]{"command","rx","lock","attach","detach","metadata","read","hex","flush","usbtx","sleep"});

    /// <summary>Optional newer P1 stages. Not included in the original 11-stage snapshot.</summary>
    public static IReadOnlyList<string> ExtendedHexStages { get; } = Array.AsReadOnly(new[]{"hexencode","hexwrite"});

    /// <summary>Explicit opt-in for firmware known to support P1. Unsupported firmware may time out; reconnect after failure.</summary>
    public static async Task<FirmwarePerformanceCounter> GetFirmwarePerformanceAsync(this ISwitchConnectionAsync connection,string stage,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        bool valid=false;
        foreach(string s in Stages) if(s==stage){valid=true;break;}
        if(!valid) foreach(string s in ExtendedHexStages) if(s==stage){valid=true;break;}
        if(!valid) throw new ArgumentOutOfRangeException(nameof(stage));
        bool tcp=connection is SwitchSocketAsync;
        if(!tcp && connection is not SwitchUSBAsync) throw new NotSupportedException("Expected enhanced TCP or USB transport.");
        byte[] command=Encoding.ASCII.GetBytes("getPerfStats "+stage+(tcp?"\r\n":""));
        byte[] reply=await connection.ReadRaw(command,192,token).ConfigureAwait(false);
        return FirmwarePerformanceCounter.Parse(stage,reply);
    }

    /// <summary>Sequential, non-atomic snapshot. Query traffic can affect outer transport counters.</summary>
    public static Task<FirmwarePerformanceCounter[]> GetFirmwarePerformanceSnapshotAsync(this ISwitchConnectionAsync connection,CancellationToken token=default) =>
        SnapshotAsync(connection,false,token);

    /// <summary>Explicit newer-firmware 13-stage snapshot. Older P1 firmware supports only the original 11 stages.</summary>
    public static Task<FirmwarePerformanceCounter[]> GetExtendedFirmwarePerformanceSnapshotAsync(this ISwitchConnectionAsync connection,CancellationToken token=default) =>
        SnapshotAsync(connection,true,token);

    private static async Task<FirmwarePerformanceCounter[]> SnapshotAsync(ISwitchConnectionAsync connection,bool extended,CancellationToken token)
    {
        var result=new FirmwarePerformanceCounter[Stages.Count+(extended?ExtendedHexStages.Count:0)];
        for(int i=0;i<result.Length;i++)
        {
            string stage=i<Stages.Count?Stages[i]:ExtendedHexStages[i-Stages.Count];
            result[i]=await connection.GetFirmwarePerformanceAsync(stage,token).ConfigureAwait(false);
            if(!result[i].Enabled) throw new InvalidDataException("Firmware Metrics is disabled. Enable Metrics=true and reboot.");
            if(i>0 && result[i].TickFrequency!=result[0].TickFrequency) throw new InvalidDataException("Inconsistent firmware tick frequency.");
        }
        return result;
    }
}
