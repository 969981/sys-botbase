using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Base;

/// <summary>Explicit opt-in for stable memory. Existing MultiRead methods are unchanged.</summary>
public static class MemoryReadExtensions
{
    /// <summary>
    /// Merge only consecutive entries whose absolute address ranges exactly touch.
    /// No sorting, gap reads, overlap deduplication, or caching. Output remains in
    /// caller enumeration order. Coalescing changes observation timing of live data.
    /// </summary>
    public static async Task<byte[]> ReadBytesAbsoluteMultiCoalescedAsync(
        this ISwitchConnectionAsync connection, IReadOnlyDictionary<ulong, int> offsetSizes,
        int maxMergedBytes = 32768, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(offsetSizes);
        if (maxMergedBytes is < 1 or > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maxMergedBytes));
        token.ThrowIfCancellationRequested();
        var planned = new Dictionary<ulong, int>();
        ulong start = 0;
        int length = 0, total = 0;
        foreach (var (address, size) in offsetSizes)
        {
            if (size <= 0 || (ulong)size > ulong.MaxValue - address)
                throw new ArgumentOutOfRangeException(nameof(offsetSizes), "Invalid memory range.");
            total = checked(total + size);
            if (length != 0 && start + (ulong)length == address && length <= maxMergedBytes && size <= maxMergedBytes - length)
            {
                length += size;
                continue;
            }
            if (length != 0) planned.Add(start, length);
            start = address;
            length = size;
        }
        if (length != 0) planned.Add(start, length);
        if (total == 0) return Array.Empty<byte>();
        // Same existing legacy command, same payload size. Limit the serialized
        // TCP form conservatively; USB is permitted the same safe subset.
        if (SwitchCommand.PeekAbsoluteMulti(planned).Length > 22016)
            throw new ArgumentException("Coalesced command exceeds legacy TCP buffer.", nameof(offsetSizes));
        var result = await connection.ReadBytesAbsoluteMultiAsync(planned, token).ConfigureAwait(false);
        if (result.Length != total) throw new InvalidDataException("Incomplete coalesced MultiRead.");
        return result;
    }
}
