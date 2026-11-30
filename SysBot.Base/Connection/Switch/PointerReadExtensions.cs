using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Base;

/// <summary>One pointer chain, including its final non-dereferenced offset.</summary>
public sealed record PointerReadRequest(int Size, IReadOnlyList<long> Jumps);

internal static class PointerReadBatch
{
    internal static (byte[] Command, int Length) Build(IReadOnlyList<PointerReadRequest> requests, bool crlf)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count > 40) throw new ArgumentOutOfRangeException(nameof(requests));
        if (requests.Count == 0) return (Array.Empty<byte>(), 0);
        int length = 0;
        var text = new StringBuilder("pointerPeekMulti");
        for (int i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            if (request is null || request.Size <= 0 || request.Jumps is null || request.Jumps.Count < 2 || request.Jumps.Count > 64)
                throw new ArgumentException("Invalid pointer read request.", nameof(requests));
            length = checked(length + request.Size);
            if (length > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(requests), "Batch exceeds 1 MiB.");
            if (i != 0) text.Append(" *");
            text.Append(' ').Append(request.Size.ToString(CultureInfo.InvariantCulture));
            foreach (long jump in request.Jumps) text.Append(' ').Append(jump.ToString(CultureInfo.InvariantCulture));
        }
        if (crlf) text.Append("\r\n");
        if (text.Length > 22016) throw new ArgumentException("Batch command exceeds legacy TCP buffer.", nameof(requests));
        return (Encoding.ASCII.GetBytes(text.ToString()), length);
    }
}

/// <summary>Opt-in extension, leaving the legacy interface and its implementations unchanged.</summary>
public static class PointerReadExtensions
{
    public static async Task<byte[]> PointerPeekMultiAsync(this ISwitchConnectionAsync connection,
        IReadOnlyList<PointerReadRequest> requests, bool useNativeBatch = false, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var batch = PointerReadBatch.Build(requests, true);
        token.ThrowIfCancellationRequested();
        if (batch.Length == 0) return Array.Empty<byte>();
        // Native batch must be explicitly selected for known compatible firmware.
        if (useNativeBatch && connection is SwitchSocketAsync wifi)
            return await wifi.PointerPeekMultiAsync(requests, token).ConfigureAwait(false);
        if (useNativeBatch && connection is SwitchUSBAsync usb)
            return await usb.PointerPeekMultiAsync(requests, token).ConfigureAwait(false);
        var output = new byte[batch.Length];
        int offset = 0;
        foreach (var request in requests)
        {
            var data = await connection.PointerPeek(request.Size, request.Jumps, token).ConfigureAwait(false);
            if (data.Length != request.Size) throw new System.IO.InvalidDataException("Incomplete pointer result.");
            data.CopyTo(output, offset);
            offset += data.Length;
        }
        return output;
    }
}
