using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using static SysBot.Base.SwitchOffsetTypeUtil;

namespace SysBot.Base;

/// <summary>
/// Connection to a Nintendo Switch hosting the sys-module via a socket (Wi-Fi).
/// </summary>
/// <remarks>
/// Interactions are performed synchronously.
/// </remarks>
public sealed class SwitchSocketSync(IWirelessConnectionConfig cfg) : SwitchSocket(cfg), ISwitchConnectionSync
{
    private readonly object _transaction = new();

    // Null preserves the original per-response pacing.
    private int? _readDelayMilliseconds;
    private int? _readTransferSizeOverride;

    /// <summary>Optional read-only chunk size. Null retains MaximumTransferSize; writes are unchanged.</summary>
    public int? ReadTransferSizeOverride
    {
        get => _readTransferSizeOverride;
        set
        {
            if (value is < 1 or > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(value));
            _readTransferSizeOverride = value;
        }
    }

    public int? ReadDelayMilliseconds
    {
        get => _readDelayMilliseconds;
        set
        {
            if (value is < 0) throw new ArgumentOutOfRangeException(nameof(value));
            _readDelayMilliseconds = value;
        }
    }

    public override void Connect()
    {
        Log("Connecting to device...");
        IAsyncResult result = Connection.BeginConnect(Info.IP, Info.Port, null, null);
        bool success = result.AsyncWaitHandle.WaitOne(5000, true);
        if (!success || !Connection.Connected)
        {
            InitializeSocket();
            throw new Exception("Failed to connect to device.");
        }
        Connection.EndConnect(result);
        Log("Connected!");
        Label = Name;
    }

    public override void Disconnect()
    {
        Log("Disconnecting from device...");
        IAsyncResult result = Connection.BeginDisconnect(false, null, null);
        bool success = result.AsyncWaitHandle.WaitOne(5000, true);
        if (!success || Connection.Connected)
        {
            InitializeSocket();
            throw new Exception("Failed to disconnect from device.");
        }
        Connection.EndDisconnect(result);
        Log("Disconnected!");
        InitializeSocket();
    }

    public ulong GetHeapBase()
    {
        byte[] baseBytes = new byte[8];
        lock (_transaction) Exchange(SwitchCommand.GetHeapBase(), baseBytes);
        Array.Reverse(baseBytes, 0, 8);
        return BitConverter.ToUInt64(baseBytes, 0);
    }

    public ulong GetMainNsoBase()
    {
        byte[] baseBytes = new byte[8];
        lock (_transaction) Exchange(SwitchCommand.GetMainNsoBase(), baseBytes);
        Array.Reverse(baseBytes, 0, 8);
        return BitConverter.ToUInt64(baseBytes, 0);
    }

    public byte[] ReadBytes(uint offset, int length) => Read(Heap, offset, length);

    public byte[] ReadBytesAbsolute(ulong offset, int length) => Read(Absolute, offset, length);

    public byte[] ReadBytesMain(ulong offset, int length) => Read(Main, offset, length);

    public override void Reset()
    {
        if (Connected)
            Disconnect();
        else
            InitializeSocket();
        Connect();
    }

    public int Send(byte[] buffer)
    {
        lock (_transaction)
        {
            try
            {
                int offset = 0;
                while (offset < buffer.Length)
                {
                    int sent = Connection.Send(buffer.AsSpan(offset), SocketFlags.None);
                    if (sent <= 0) throw new IOException("Incomplete TCP command send.");
                    offset += sent;
                }
                return offset;
            }
            catch
            {
                Connection.Dispose();
                InitializeSocket();
                throw;
            }
        }
    }

    public void WriteBytes(ReadOnlySpan<byte> data, uint offset) => Write(Heap, data, offset);

    public void WriteBytesAbsolute(ReadOnlySpan<byte> data, ulong offset) => Write(Absolute, data, offset);

    public void WriteBytesMain(ReadOnlySpan<byte> data, ulong offset) => Write(Main, data, offset);

    private byte[] Read(ICommandBuilder b, ulong offset, int length)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        int chunk = ReadTransferSizeOverride ?? MaximumTransferSize;
        if (chunk <= 0) throw new InvalidOperationException("Invalid read chunk size.");
        var result = new byte[length];
        lock (_transaction)
        {
            for (int i = 0; i < length;)
            {
                int n = Math.Min(chunk, length - i);
                Exchange(b.Peek(checked(offset + (uint)i), n), result.AsSpan(i, n));
                i += n;
            }
        }
        return result;
    }

    private void Exchange(byte[] command, Span<byte> destination)
    {
        int size = checked(destination.Length * 2 + 1);
        int delay = ReadDelayMilliseconds ?? (MaximumTransferSize / DelayFactor + BaseDelay);
        if (delay < 0) throw new InvalidOperationException("Invalid read delay.");
        byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
        bool frameConsumed = false;
        Socket socket = Connection;
        int previousTimeout = socket.ReceiveTimeout;
        try
        {
            Send(command);
            if (delay != 0) Thread.Sleep(delay);
            // A finite response deadline prevents a malformed stream hanging forever.
            int timeout = previousTimeout > 0 ? previousTimeout : 15000;
            var watch = Stopwatch.StartNew();
            int received = 0;
            while (received < size)
            {
                long remaining = timeout - watch.ElapsedMilliseconds;
                if (remaining <= 0) throw new TimeoutException("Incomplete sys-botbase response.");
                socket.ReceiveTimeout = (int)remaining;
                int count = socket.Receive(buffer.AsSpan(received, size - received), SocketFlags.None);
                if (count <= 0) throw new IOException("TCP response ended early.");
                int lf = Array.IndexOf(buffer, (byte)'\n', received, count);
                received += count;
                if (lf < 0) continue;
                if (lf + 1 != received) throw new IOException("Unexpected bytes after TCP response LF.");
                frameConsumed = true;
                if (received != size) throw new InvalidDataException("Complete but short TCP response.");
                var status = Convert.FromHexString(buffer.AsSpan(0,size-1), destination, out int consumed, out int written);
                if (status != OperationStatus.Done || consumed != size - 1 || written != destination.Length)
                    throw new InvalidDataException("Malformed TCP HEX response.");
                return;
            }
            throw new IOException("TCP response missing LF.");
        }
        catch
        {
            if (!frameConsumed && ReferenceEquals(Connection,socket))
            {
                socket.Dispose();
                InitializeSocket();
            }
            throw;
        }
        finally
        {
            if (ReferenceEquals(Connection,socket)) socket.ReceiveTimeout = previousTimeout;
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private void Write(ICommandBuilder b, ReadOnlySpan<byte> data, ulong offset)
    {
        lock (_transaction) WriteCore(b, data, offset);
    }

    private void WriteCore(ICommandBuilder b, ReadOnlySpan<byte> data, ulong offset)
    {
        if (MaximumTransferSize <= 0) throw new InvalidOperationException("Invalid write chunk size.");
        if (data.Length <= MaximumTransferSize)
        {
            var cmd = b.Poke(offset, data);
            Send(cmd);
            return;
        }
        while (data.Length != 0)
        {
            var length = Math.Min(data.Length, MaximumTransferSize);
            var slice = data[..length];
            var cmd = b.Poke(offset, slice);
            Send(cmd);

            data = data[length..];
            offset += (uint)length;
            Thread.Sleep((MaximumTransferSize / DelayFactor) + BaseDelay);
        }
    }
}
