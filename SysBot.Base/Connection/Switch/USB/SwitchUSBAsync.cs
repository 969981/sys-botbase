using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static SysBot.Base.SwitchOffsetTypeUtil;

namespace SysBot.Base;

/// <summary>
/// Connection to a Nintendo Switch hosting the sys-module via USB.
/// </summary>
/// <remarks>
/// Interactions are performed asynchronously.
/// </remarks>
public sealed class SwitchUSBAsync(int Port) : SwitchUSB(Port), ISwitchConnectionAsync
{
    public Task<string> GetBotbaseVersion(CancellationToken token)
    {
        return Task.Run(() =>
        {
            byte[] baseBytes = ExchangeUSB(SwitchCommand.GetBotbaseVersion(false));
            return Encoding.UTF8.GetString(baseBytes).Trim('\0');
        }, token);
    }

    public Task<string> GetGameInfo(string info, CancellationToken token)
    {
        return Task.Run(() =>
        {
            byte[] baseBytes = ExchangeUSB(SwitchCommand.GetGameInfo(info, false));
            return Encoding.UTF8.GetString(baseBytes).Trim('\0');
        }, token);
    }

    public Task<ulong> GetHeapBaseAsync(CancellationToken token)
    {
        return Task.Run(() =>
        {
            byte[] baseBytes = ExchangeUSB(SwitchCommand.GetHeapBase(false));
            return BitConverter.ToUInt64(baseBytes, 0);
        }, token);
    }

    public Task<ulong> GetMainNsoBaseAsync(CancellationToken token)
    {
        return Task.Run(() =>
        {
            byte[] baseBytes = ExchangeUSB(SwitchCommand.GetMainNsoBase(false));
            return BitConverter.ToUInt64(baseBytes, 0);
        }, token);
    }

    public Task<string> GetTitleID(CancellationToken token)
    {
        return Task.Run(() =>
        {
            byte[] baseBytes = ExchangeUSB(SwitchCommand.GetTitleID(false));
            return BitConverter.ToUInt64(baseBytes, 0).ToString("X16").Trim();
        }, token);
    }

    public Task<bool> IsProgramRunning(ulong pid, CancellationToken token)
    {
        return Task.Run(() =>
        {
            byte[] baseBytes = ExchangeUSB(SwitchCommand.IsProgramRunning(pid, false));
            return baseBytes.Length == 1 && BitConverter.ToBoolean(baseBytes, 0);
        }, token);
    }

    public Task<byte[]> PixelPeek(CancellationToken token)
    {
        return Task.Run(() =>
        {
            return ExchangeUSB(SwitchCommand.PixelPeek(false));
        }, token);
    }

    public Task<ulong> PointerAll(IEnumerable<long> jumps, CancellationToken token)
    {
        return Task.Run(() =>
        {
            byte[] baseBytes = ExchangeUSB(SwitchCommand.PointerAll(jumps, false));
            return BitConverter.ToUInt64(baseBytes, 0);
        }, token);
    }

    public Task<byte[]> PointerPeek(int size, IEnumerable<long> jumps, CancellationToken token)
    {
        return Task.Run(() =>
        {
            return RequireLength(ExchangeUSB(SwitchCommand.PointerPeek(jumps, size, false)), size);
        }, token);
    }

    public Task<byte[]> PointerPeekMultiAsync(IReadOnlyList<PointerReadRequest> requests, CancellationToken token = default)
    {
        var batch = PointerReadBatch.Build(requests, false);
        if (batch.Length == 0) return Task.FromResult(Array.Empty<byte>());
        return Task.Run(() => RequireLength(ExchangeUSB(batch.Command), batch.Length), token);
    }

    public Task PointerPoke(byte[] data, IEnumerable<long> jumps, CancellationToken token)
    {
        return Task.Run(() => Send(SwitchCommand.PointerPoke(jumps, data, false)), token);
    }

    public Task<ulong> PointerRelative(IEnumerable<long> jumps, CancellationToken token)
    {
        return Task.Run(() =>
        {
            byte[] baseBytes = ExchangeUSB(SwitchCommand.PointerRelative(jumps, false));
            return BitConverter.ToUInt64(baseBytes, 0);
        }, token);
    }

    public Task<byte[]> ReadBytesAbsoluteAsync(ulong offset, int length, CancellationToken token) => Task.Run(() => Read(Absolute, offset, length), token);

    public Task<byte[]> ReadBytesAbsoluteMultiAsync(IReadOnlyDictionary<ulong, int> offsetSizes, CancellationToken token) => Task.Run(() => ReadMulti(Absolute, offsetSizes), token);

    public Task<byte[]> ReadBytesAsync(uint offset, int length, CancellationToken token) => Task.Run(() => Read(Heap, offset, length), token);

    public Task<byte[]> ReadBytesMainAsync(ulong offset, int length, CancellationToken token) => Task.Run(() => Read(Main, offset, length), token);

    public Task<byte[]> ReadBytesMainMultiAsync(IReadOnlyDictionary<ulong, int> offsetSizes, CancellationToken token) => Task.Run(() => ReadMulti(Main, offsetSizes), token);

    public Task<byte[]> ReadBytesMultiAsync(IReadOnlyDictionary<ulong, int> offsetSizes, CancellationToken token) => Task.Run(() => ReadMulti(Heap, offsetSizes), token);

    public Task<byte[]> ReadRaw(byte[] command, int length, CancellationToken token)
    {
        return Task.Run(() =>
        {
            return ExchangeUSB(command);
        }, token);
    }

    public ValueTask<int> SendAsync(byte[] data, CancellationToken token)
    {
        Debug.Assert(data.Length < MaximumTransferSize);
        var res = Task.Run(() => Send(data), token);
        return new ValueTask<int>(res);
    }

    public Task SendRaw(byte[] command, CancellationToken token)
    {
        return Task.Run(() => Send(command), token);
    }

    public Task WriteBytesAbsoluteAsync(byte[] data, ulong offset, CancellationToken token) => Task.Run(() => Write(Absolute, data, offset), token);

    public Task WriteBytesAsync(byte[] data, uint offset, CancellationToken token) => Task.Run(() => Write(Heap, data, offset), token);

    public Task WriteBytesMainAsync(byte[] data, ulong offset, CancellationToken token) => Task.Run(() => Write(Main, data, offset), token);
}
