using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static SysBot.Base.SwitchOffsetTypeUtil;

namespace SysBot.Base;

/// <summary>
/// Connection to a Nintendo Switch hosting the sys-module via a socket (Wi-Fi).
/// </summary>
/// <remarks>
/// Interactions are performed asynchronously.
/// </remarks>
/// <summary>A single sys-botbase absolute poke, not a contiguous or whole-slot write.</summary>
public readonly record struct SwitchSparseAbsolutePoke(ulong Address, byte[] Data);

public sealed class SwitchSocketAsync : SwitchSocket, ISwitchConnectionAsync
{
    // sys-botbase uses one untagged request/response stream per Wi-Fi socket.
    // An overlapping peek and getTitleID can steal each other's responses.
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private volatile bool _transportDesynchronized;
    public bool IsTransportDesynchronized => _transportDesynchronized;
    public event Action? TransportFaulted;
    private TimeSpan _responseTimeout;
    private string? _firstTransportFailure;
    // Legacy per-command response sizes are hints, not protocol frame limits.
    private const int MaxTextResponseBytes = 256;
    // A dense Candidate batch can enqueue many unacknowledged pokeAbsolute
    // commands before its first identity/readback barrier. A 10s text response
    // cap caused getTitleID to time out after all 60 writes had been sent.
    // Keep a bounded deadline and fail closed on timeout; never re-send on
    // the same untagged socket after an ambiguous response.
    public static readonly TimeSpan DefaultResponseTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Identity handshake replies (botbase version, title ID, game version, build ID)
    /// are single short lines that a healthy sys-botbase answers in milliseconds.
    /// A connect that waits the data-transfer timeout for one of them looks like a
    /// hang, so the connect path narrows the per-command timeout to this value and
    /// restores <see cref="DefaultResponseTimeout"/> once identity is verified.
    /// </summary>
    public static readonly TimeSpan HandshakeResponseTimeout = TimeSpan.FromSeconds(3);
    /// <summary>
    /// Upper bound for a graceful socket close. A pending overlapped receive (left
    /// behind by a cancelled scan read) can make <c>BeginDisconnect</c> block
    /// indefinitely, so the close runs on a worker and is bounded by this value.
    /// </summary>
    internal static readonly TimeSpan GracefulDisconnectTimeout = TimeSpan.FromSeconds(5);
    private const int MaxPixelResponseBytes = 16 * 1024 * 1024;
    private const int DiagnosticPrefixBytes = 32;
    // Upstream sys-botbase input buffer: 344 * 32 * 2 = 22016 characters.
    private const int SafeWiFiWriteChunkBytes = 0x1000;

    private int? _readTransferSizeOverride;
    private int? _readInterChunkDelayMilliseconds;

    /// <summary>Optional read-only chunk limit for verified firmware. Null preserves MaximumTransferSize.</summary>
    public int? ReadTransferSizeOverride
    {
        get => _readTransferSizeOverride;
        set
        {
            if (value is < 1 or > 1024 * 1024)
                throw new ArgumentOutOfRangeException(nameof(value));
            _readTransferSizeOverride = value;
        }
    }

    /// <summary>Optional delay between read chunks. Null preserves legacy pacing including its final delay.
    /// An explicit value applies only between chunks; writes are unaffected.</summary>
    public int? ReadInterChunkDelayMilliseconds
    {
        get => _readInterChunkDelayMilliseconds;
        set
        {
            if (value is < 0)
                throw new ArgumentOutOfRangeException(nameof(value));
            _readInterChunkDelayMilliseconds = value;
        }
    }

    private static string DescribeCommand(byte[] command)
    {
        int eol = Array.IndexOf(command, (byte)'\n');
        return Encoding.ASCII.GetString(command.AsSpan(0, Math.Min(eol < 0 ? command.Length : eol, 64))).TrimEnd('\r');
    }

    private static string ResponsePrefixHex(ReadOnlySpan<byte> data)
        => Convert.ToHexString(data[..Math.Min(data.Length, DiagnosticPrefixBytes)]);

    private void RequireSynchronizedTransport()
    {
        if (_transportDesynchronized)
            throw new IOException(
                "sys-botbase Wi-Fi response stream is out of sync; disconnect and reconnect before writing." +
                (_firstTransportFailure is null ? string.Empty : " First failure: " + _firstTransportFailure));
    }

    private void MarkTransportDesynchronized(string firstFailure)
    {
        if (_transportDesynchronized) return;
        _firstTransportFailure = firstFailure;
        _transportDesynchronized = true;
        // Diagnostics subscribers must never replace the original transport error.
        try { TransportFaulted?.Invoke(); }
        catch (Exception ex) { LogError("Transport fault observer failed: " + ex.GetType().Name); }
    }

    // Keep separate deadlines for send and reply. A non-cancelable caller
    // does not require a linked-token registration. Never reuse a CTS across requests.
    private CancellationTokenSource CreatePhaseDeadline(CancellationToken token)
    {
        if (!token.CanBeCanceled)
            return new CancellationTokenSource(_responseTimeout);
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(_responseTimeout);
        return source;
    }

    private async Task SendCommandCoreAsync(byte[] command, CancellationToken token)
    {
        using var deadline = CreatePhaseDeadline(token);
        int sent = 0;
        try
        {
        while (sent < command.Length)
        {
            int count = await Connection.SendAsync(command.AsMemory(sent), SocketFlags.None, deadline.Token)
                .ConfigureAwait(false);
            if (count <= 0)
                throw new IOException("sys-botbase socket closed during command transmission.");
            sent += count;
        }
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"sys-botbase command send timeout; sentBytes={sent}/{command.Length}.", ex);
        }
    }

    private async Task ReadExactCoreAsync(Memory<byte> destination, CancellationToken token)
    {
        int received = 0;
        while (received < destination.Length)
        {
            int count = await Connection.ReceiveAsync(destination[received..], SocketFlags.None, token)
                .ConfigureAwait(false);
            if (count <= 0)
                throw new IOException(
                    $"sys-botbase response terminated early ({received}/{destination.Length}).");
            received += count;
        }
    }

    // A text command produces exactly one newline-terminated response.
    // The command gate guarantees no other command may be sent until this
    // frame is consumed. Receive a full available fragment instead of making
    // up to 65 one-byte Socket.ReceiveAsync calls per BuildID.
    private async Task<byte[]> ReadLineCoreAsync(int maxLength, string commandName, CancellationToken token)
    {
        byte[] response = new byte[maxLength];
        int received = 0;
        try
        {
            while (received < maxLength)
            {
                int start = received;
                int count = await Connection.ReceiveAsync(
                    response.AsMemory(received, maxLength - received),
                    SocketFlags.None, token).ConfigureAwait(false);
                if (count <= 0)
                    throw new IOException("sys-botbase text response terminated early.");
                received += count;
                int eol = Array.IndexOf(response, (byte)'\n', start, count);
                if (eol >= 0)
                {
                    // Fail closed if a server unexpectedly sends multiple frames.
                    if (eol != received - 1)
                        throw new IOException("Unexpected trailing bytes after sys-botbase response newline.");
                    return response.AsSpan(0, received).ToArray();
                }
            }
            throw new IOException("sys-botbase text response exceeded its permitted line length.");
        }
        catch (IOException ex)
        {
            throw new IOException(
                $"sys-botbase text command={commandName}; maxBytes={maxLength}; receivedBytes={received}; " +
                $"prefixHex={ResponsePrefixHex(response.AsSpan(0, received))}; {ex.Message}", ex);
        }
        catch (OperationCanceledException)
        {
            LogError($"sys-botbase text timeout/cancel command={commandName}; " +
                $"maxBytes={maxLength}; receivedBytes={received}; " +
                $"prefixHex={ResponsePrefixHex(response.AsSpan(0, received))}");
            throw;
        }
    }

    private SwitchSocketAsync(IWirelessConnectionConfig cfg, TimeSpan responseTimeout) : base(cfg)
    {
        ResponseTimeout = responseTimeout;
    }

    /// <summary>
    /// Per-command response deadline. Data transfers keep <see cref="DefaultResponseTimeout"/>;
    /// the connect handshake narrows it so a silent console fails fast instead of
    /// consuming the whole connection budget on one command.
    /// </summary>
    public TimeSpan ResponseTimeout
    {
        get => _responseTimeout;
        set
        {
            if (value <= TimeSpan.Zero || value > TimeSpan.FromMinutes(10))
                throw new ArgumentOutOfRangeException(nameof(value));
            _responseTimeout = value;
        }
    }

    public static SwitchSocketAsync CreateInstance(IWirelessConnectionConfig cfg)
    {
        return new SwitchSocketAsync(cfg, DefaultResponseTimeout);
    }

    public static SwitchSocketAsync CreateInstance(IWirelessConnectionConfig cfg, TimeSpan responseTimeout) =>
        new SwitchSocketAsync(cfg, responseTimeout);

    public override void Connect()
    {
        if (!_transportDesynchronized && IsConnectionAlive())
        {
            Log("Already connected prior, skipping initial connection.");
            return;
        }

        // Never reuse an ambiguous stream even if Socket.Connected is true.
        Connection.Dispose();
        InitializeSocket();
        Log("Connecting to device...");
        try
        {
            IAsyncResult result = Connection.BeginConnect(Info.IP, Info.Port, null, null);
            using var completion = result.AsyncWaitHandle;
            if (!completion.WaitOne(5000, true))
                throw new TimeoutException("Failed to connect to device within 5 seconds.");
            Connection.EndConnect(result);
            if (!Connection.Connected)
                throw new IOException("Failed to connect to device.");
        }
        catch
        {
            Connection.Dispose();
            InitializeSocket();
            throw;
        }
        _firstTransportFailure = null;
        _transportDesynchronized = false;
        Log("Connected!");
        Label = Name;
    }

    public override void Disconnect()
    {
        Log("Disconnecting from device...");
        var socket = Connection;
        try
        {
            if (!_transportDesynchronized && IsConnectionAlive())
            {
                // A cancelled background read can leave an overlapped receive pending.
                // BeginDisconnect then waits on that I/O forever, and because the call
                // blocks synchronously the WaitOne cap below is never reached: the
                // session hangs on "Disconnecting from device..." (observed when
                // disconnecting mid box-scan). Run the graceful close on a worker and
                // bound the whole operation; Dispose() in the finally always aborts it.
                var graceful = Task.Run(() =>
                {
                    IAsyncResult result = socket.BeginDisconnect(false, null, null);
                    using var completion = result.AsyncWaitHandle;
                    if (!completion.WaitOne(GracefulDisconnectTimeout, true))
                        throw new TimeoutException(
                            $"Failed to disconnect from device within {GracefulDisconnectTimeout.TotalSeconds:0}s.");
                    socket.EndDisconnect(result);
                    if (socket.Connected)
                        throw new IOException("Failed to disconnect from device.");
                });
                if (!graceful.Wait(GracefulDisconnectTimeout + TimeSpan.FromSeconds(1)))
                    throw new TimeoutException("Graceful disconnect stalled; forcing socket teardown.");
                graceful.GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            // Teardown is best-effort: the socket is discarded below regardless, so a
            // failed or stalled graceful close must not fail the disconnect request.
            Log($"Disconnect was not graceful: {ex.Message}");
        }
        finally
        {
            // Even a failed graceful disconnect discards the old socket.
            socket.Dispose();
            Connection.Dispose();
            InitializeSocket();
        }
    }

    public async Task<string> GetBotbaseVersion(CancellationToken token)
    {
        // Allows up to 9 characters for version, and trims extra '\0' if unused.
        var bytes = await ReadRaw(SwitchCommand.GetBotbaseVersion(), 10, token).ConfigureAwait(false);
        return Encoding.ASCII.GetString(bytes).Trim('\0', '\r', '\n', ' ');
    }

    public async Task<string> GetGameInfo(string info, CancellationToken token)
    {
        var bytes = await ReadRaw(SwitchCommand.GetGameInfo(info), 17, token).ConfigureAwait(false);
        return Encoding.ASCII.GetString(bytes).Trim('\0', '\r', '\n', ' ');
    }

    public async Task<ulong> GetHeapBaseAsync(CancellationToken token)
    {
        var baseBytes = await ReadBytesFromCmdAsync(SwitchCommand.GetHeapBase(), sizeof(ulong), token).ConfigureAwait(false);
        Array.Reverse(baseBytes, 0, 8);
        return BitConverter.ToUInt64(baseBytes, 0);
    }

    public async Task<ulong> GetMainNsoBaseAsync(CancellationToken token)
    {
        byte[] baseBytes = await ReadBytesFromCmdAsync(SwitchCommand.GetMainNsoBase(), sizeof(ulong), token).ConfigureAwait(false);
        Array.Reverse(baseBytes, 0, 8);
        return BitConverter.ToUInt64(baseBytes, 0);
    }

    public async Task<string> GetTitleID(CancellationToken token)
    {
        var bytes = await ReadRaw(SwitchCommand.GetTitleID(), 17, token).ConfigureAwait(false);
        return Encoding.ASCII.GetString(bytes).Trim('\0', '\r', '\n', ' ');
    }

    public async Task<bool> IsProgramRunning(ulong pid, CancellationToken token)
    {
        var bytes = await ReadRaw(SwitchCommand.IsProgramRunning(pid), 17, token).ConfigureAwait(false);
        return ulong.TryParse(Encoding.ASCII.GetString(bytes).Trim(), out var value) && value == 1;
    }

    public async Task<byte[]> PixelPeek(CancellationToken token)
    {
        await _commandGate.WaitAsync(token).ConfigureAwait(false);
        // Cancellation before transmission is harmless, not a broken frame.
        if (token.IsCancellationRequested)
        {
            _commandGate.Release();
            token.ThrowIfCancellationRequested();
        }
        try
        {
            RequireSynchronizedTransport();
            await SendCommandCoreAsync(SwitchCommand.PixelPeek(), token).ConfigureAwait(false);
            await Task.Delay((Connection.ReceiveBufferSize / DelayFactor) + BaseDelay, token)
                .ConfigureAwait(false);
            byte[] data = await FlexRead(token).ConfigureAwait(false);
            if (data.Length == 0 || data[^1] != (byte)'\n')
                throw new IOException("Incomplete sys-botbase PixelPeek response.");
            return Decoder.ConvertHexByteStringToBytes(data);
        }
        catch (Exception ex)
        {
            MarkTransportDesynchronized($"command failure={ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally { _commandGate.Release(); }
    }

    public async Task<ulong> PointerAll(IEnumerable<long> jumps, CancellationToken token)
    {
        var offsetBytes = await ReadBytesFromCmdAsync(SwitchCommand.PointerAll(jumps), sizeof(ulong), token).ConfigureAwait(false);
        Array.Reverse(offsetBytes, 0, 8);
        return BitConverter.ToUInt64(offsetBytes, 0);
    }

    public Task<byte[]> PointerPeekMultiAsync(IReadOnlyList<PointerReadRequest> requests, CancellationToken token = default)
    {
        var batch = PointerReadBatch.Build(requests, true);
        return ReadBytesFromCmdAsync(batch.Command, batch.Length, token);
    }

    public Task<byte[]> PointerPeek(int size, IEnumerable<long> jumps, CancellationToken token)
    {
        return ReadBytesFromCmdAsync(SwitchCommand.PointerPeek(jumps, size), size, token);
    }

    public async Task PointerPoke(byte[] data, IEnumerable<long> jumps, CancellationToken token)
    {
        await SendAsync(SwitchCommand.PointerPoke(jumps, data), token).ConfigureAwait(false);
    }

    public async Task<ulong> PointerRelative(IEnumerable<long> jumps, CancellationToken token)
    {
        var offsetBytes = await ReadBytesFromCmdAsync(SwitchCommand.PointerRelative(jumps), sizeof(ulong), token).ConfigureAwait(false);
        Array.Reverse(offsetBytes, 0, 8);
        return BitConverter.ToUInt64(offsetBytes, 0);
    }

    public Task<byte[]> ReadBytesAbsoluteAsync(ulong offset, int length, CancellationToken token) => Read(Absolute, offset, length, token);

    public Task<byte[]> ReadBytesAbsoluteMultiAsync(IReadOnlyDictionary<ulong, int> offsetSizes, CancellationToken token) => ReadMulti(Absolute, offsetSizes, token);

    public Task<byte[]> ReadBytesAsync(uint offset, int length, CancellationToken token) => Read(Heap, offset, length, token);

    public Task<byte[]> ReadBytesMainAsync(ulong offset, int length, CancellationToken token) => Read(Main, offset, length, token);

    public Task<byte[]> ReadBytesMainMultiAsync(IReadOnlyDictionary<ulong, int> offsetSizes, CancellationToken token) => ReadMulti(Main, offsetSizes, token);

    public Task<byte[]> ReadBytesMultiAsync(IReadOnlyDictionary<ulong, int> offsetSizes, CancellationToken token) => ReadMulti(Heap, offsetSizes, token);

    public Task<byte[]> ReadRaw(byte[] command, int length, CancellationToken token) =>
        ReadRawBounded(command, length, MaxTextResponseBytes, token);

    // Explicit experimental-firmware diagnostic. Keep the ordinary text limit unchanged.
    public Task<byte[]> GetReadPerfLineAsync(CancellationToken token) =>
        ReadRawBounded(System.Text.Encoding.ASCII.GetBytes("getReadPerf\r\n"), 1024, 1024, token);

    private async Task<byte[]> ReadRawBounded(byte[] command, int length, int maxLength, CancellationToken token)
    {
        if (length <= 0 || length > maxLength)
            throw new ArgumentOutOfRangeException(nameof(length));
        string commandName = DescribeCommand(command);
        await _commandGate.WaitAsync(token).ConfigureAwait(false);
        // Cancellation before transmission is harmless, not a broken frame.
        if (token.IsCancellationRequested)
        {
            _commandGate.Release();
            token.ThrowIfCancellationRequested();
        }
        try
        {
            RequireSynchronizedTransport();
            await SendCommandCoreAsync(command, token).ConfigureAwait(false);
            // Read the complete newline-delimited reply, not only the legacy hint size.
            using var responseTimeout = CreatePhaseDeadline(token);
            byte[] reply;
            try
            {
                reply = await ReadLineCoreAsync(maxLength, commandName, responseTimeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
                when (!token.IsCancellationRequested && responseTimeout.IsCancellationRequested)
            {
                // A transport-local timeout is not an explicit user cancellation.
                // The untagged TCP response stream must be discarded before reuse.
                throw new TimeoutException(
                    $"sys-botbase response timeout ({_responseTimeout.TotalSeconds}s): command={commandName}; " +
                    "socket response stream may be desynchronized; reconnect before further I/O.",
                    ex);
            }
            LogInfo($"sys-botbase text command={commandName}; hintBytes={length}; " +
                $"maxBytes={maxLength}; receivedBytes={reply.Length}; " +
                $"prefixHex={ResponsePrefixHex(reply)}");
            return reply;
        }
        catch (Exception ex)
        {
            // Preserve the FIRST broken frame, not the later 'out of sync' symptom.
            MarkTransportDesynchronized(
                $"text command={commandName}; failure={ex.GetType().Name}: {ex.Message}");
            LogError($"sys-botbase text command={commandName}; hintBytes={length}; " +
                $"maxBytes={maxLength}; failure={ex.Message}");
            throw;
        }
        finally { _commandGate.Release(); }
    }

    public override void Reset()
    {
        // Explicit caller-owned reset only. Never replay an operation here.
        try { Disconnect(); }
        catch (Exception ex) { LogError("Graceful disconnect failed: " + ex.GetType().Name); }
        Connect();
    }

    /// <summary> Serialize direct button and other no-response commands. </summary>
    public async ValueTask<int> SendAsync(byte[] buffer, CancellationToken token)
    {
        await _commandGate.WaitAsync(token).ConfigureAwait(false);
        // Cancellation before transmission is harmless, not a broken frame.
        if (token.IsCancellationRequested)
        {
            _commandGate.Release();
            token.ThrowIfCancellationRequested();
        }
        try
        {
            RequireSynchronizedTransport();
            await SendCommandCoreAsync(buffer, token).ConfigureAwait(false);
            return buffer.Length;
        }
        catch (Exception ex)
        {
            MarkTransportDesynchronized($"command failure={ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally { _commandGate.Release(); }
    }

    public async Task SendRaw(byte[] command, CancellationToken token)
    {
        await SendAsync(command, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Transmit exactly three independent, newline-terminated pokeAbsolute commands
    /// in one serialized WiFi send. The stock sys-botbase parses/executes each
    /// newline separately. This does NOT turn three protected sparse regions
    /// into an unsafe contiguous memory write, nor imply completion/ACK.
    /// An independently verified readback is mandatory before MRK.
    /// </summary>
    public async Task SendSparseAbsolutePokesAsync(
        IReadOnlyList<SwitchSparseAbsolutePoke> writes, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(writes);
        if (writes.Count != 3)
            throw new ArgumentException("A sparse object-commit transaction requires exactly three independent pokes.", nameof(writes));

        byte[][] lines = new byte[writes.Count][];
        int total = 0;
        ulong priorEnd = 0;
        for (int i = 0; i < writes.Count; i++)
        {
            var w = writes[i];
            ArgumentNullException.ThrowIfNull(w.Data);
            if (w.Data.Length <= 0 || w.Data.Length > SafeWiFiWriteChunkBytes)
                throw new ArgumentOutOfRangeException(nameof(writes), "Every sparse poke must be within the safe single-line size.");
            if (w.Address > ulong.MaxValue - (ulong)w.Data.Length ||
                (i != 0 && w.Address < priorEnd))
                throw new ArgumentException("Sparse poke addresses must be ordered, disjoint and non-overflowing.", nameof(writes));
            priorEnd = w.Address + (ulong)w.Data.Length;
            byte[] cmd = Absolute.Poke(w.Address, w.Data);
            if (cmd.Length == 0 || cmd[^1] != (byte)'\n' || cmd.Length >= 22016)
                throw new InvalidDataException("Malformed sys-botbase pokeAbsolute line.");
            lines[i] = cmd;
            total = checked(total + cmd.Length);
        }
        if (total > 4 * 1024)
            throw new ArgumentOutOfRangeException(nameof(writes), "One sparse slot must fit in a bounded 4KiB send.");

        byte[] frame = new byte[total];
        int offset = 0;
        foreach (byte[] line in lines)
        {
            line.CopyTo(frame, offset);
            offset += line.Length;
        }

        await _commandGate.WaitAsync(token).ConfigureAwait(false);
        // Cancellation before transmission is harmless, not a broken frame.
        if (token.IsCancellationRequested)
        {
            _commandGate.Release();
            token.ThrowIfCancellationRequested();
        }
        try
        {
            RequireSynchronizedTransport();
            await SendCommandCoreAsync(frame, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MarkTransportDesynchronized($"command failure={ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally { _commandGate.Release(); }
    }

    public Task WriteBytesAbsoluteAsync(byte[] data, ulong offset, CancellationToken token) => Write(Absolute, data, offset, token);

    public Task WriteBytesAsync(byte[] data, uint offset, CancellationToken token) => Write(Heap, data, offset, token);

    public Task WriteBytesMainAsync(byte[] data, ulong offset, CancellationToken token) => Write(Main, data, offset, token);

    private static void DecodeInto(ReadOnlySpan<byte> hex, Span<byte> destination)
    {
        var status = Convert.FromHexString(hex, destination, out int consumed, out int written);
        if (status != OperationStatus.Done || consumed != hex.Length || written != destination.Length)
            throw new InvalidDataException($"Malformed sys-botbase HEX response; status={status}; consumed={consumed}/{hex.Length}; written={written}/{destination.Length}; frameConsumed=true.");
    }

    private static byte[] GetPoke(ICommandBuilder b, byte[] data, ulong offset, int i, int length)
    {
        var slice = data.AsSpan(i, length);
        return b.Poke(offset + (uint)i, slice);
    }

    private async Task<byte[]> FlexRead(CancellationToken token)
    {
        using var deadline = CreatePhaseDeadline(token);
        using var response = new MemoryStream();
        byte[] chunk = new byte[8192];
        try
        {
            while (response.Length < MaxPixelResponseBytes)
            {
                int limit = (int)Math.Min(chunk.Length, MaxPixelResponseBytes - response.Length);
                int received = await Connection.ReceiveAsync(chunk.AsMemory(0, limit),
                    SocketFlags.None, deadline.Token).ConfigureAwait(false);
                if (received <= 0) throw new IOException("PixelPeek response terminated early.");
                int lf = Array.IndexOf(chunk, (byte)'\n', 0, received);
                if (lf >= 0 && lf != received - 1)
                    throw new IOException("Unexpected trailing bytes after PixelPeek response.");
                response.Write(chunk, 0, received);
                if (lf >= 0) return response.ToArray();
            }
            throw new IOException("PixelPeek response exceeded its size limit.");
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("PixelPeek response timed out.", ex);
        }
    }

    private Task<byte[]> Read(ICommandBuilder b, ulong offset, int length, CancellationToken token)
    {
        int chunkSize = ReadTransferSizeOverride ?? MaximumTransferSize;
        int? delayOverride = ReadInterChunkDelayMilliseconds;
        // Preserve task-based error reporting for existing async callers.
        if (length < 0)
            return Task.FromException<byte[]>(new ArgumentOutOfRangeException(nameof(length)));
        if (chunkSize <= 0)
            return Task.FromException<byte[]>(new InvalidOperationException("Invalid sys-botbase Wi-Fi read chunk size."));
        if (length <= chunkSize)
        {
            try { return ReadBytesFromCmdAsync(b.Peek(offset, length), length, token); }
            catch (Exception ex) { return Task.FromException<byte[]>(ex); }
        }
        return ReadSegmentedAsync(b, offset, length, chunkSize, delayOverride, token);
    }

    private async Task<byte[]> ReadSegmentedAsync(ICommandBuilder b, ulong offset, int length, int chunkSize, int? delayOverride, CancellationToken token)
    {
        int delay = delayOverride ?? ((MaximumTransferSize / DelayFactor) + BaseDelay);
        byte[] result = new byte[length];
        int i = 0;
        while (i < length)
        {
            int len = Math.Min(chunkSize, length - i);
            var cmd = b.Peek(checked(offset + (uint)i), len);
            await ReadBytesIntoAsync(cmd, result.AsMemory(i, len), token).ConfigureAwait(false);
            i += len;
            if (delayOverride is null || i < length)
                await Task.Delay(delay, token).ConfigureAwait(false);
        }
        return result;
    }

    private async Task<byte[]> ReadBytesFromCmdAsync(byte[] cmd, int length, CancellationToken token)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0) return Array.Empty<byte>();
        _ = checked(length * 2 + 1);
        var result = new byte[length];
        await ReadBytesIntoAsync(cmd, result, token).ConfigureAwait(false);
        return result;
    }

    private async Task ReadBytesIntoAsync(byte[] cmd, Memory<byte> destination, CancellationToken token)
    {
        int length = destination.Length;
        int size = checked(length * 2 + 1); // ASCII hex + newline
        // Format diagnostic text only on the exceptional path.

        await _commandGate.WaitAsync(token).ConfigureAwait(false);
        // Cancellation before transmission is harmless, not a broken frame.
        if (token.IsCancellationRequested)
        {
            _commandGate.Release();
            token.ThrowIfCancellationRequested();
        }
        byte[]? buffer = null;
        bool completeFrameConsumed = false;
        int received = 0;
        try
        {
            buffer = ArrayPool<byte>.Shared.Rent(size);
            RequireSynchronizedTransport();
            await SendCommandCoreAsync(cmd, token).ConfigureAwait(false);

            using var responseTimeout = CreatePhaseDeadline(token);
            try
            {
                while (received < size)
                {
                    int start = received;
                    int count = await Connection.ReceiveAsync(
                        buffer.AsMemory(received, size - received),
                        SocketFlags.None,
                        responseTimeout.Token).ConfigureAwait(false);
                    if (count <= 0)
                        throw new IOException(
                            $"sys-botbase binary response terminated early ({received}/{size}).");

                    int lf = Array.IndexOf(buffer, (byte)'\n', start, count);
                    if (lf >= 0)
                    {
                        int frameLength = lf + 1;
                        int trailingBytes = received + count - frameLength;
                        if (trailingBytes != 0)
                            throw new IOException(
                                $"sys-botbase binary response has {trailingBytes} unexpected byte(s) after LF.");

                        received = frameLength;
                        completeFrameConsumed = true;
                        if (frameLength != size)
                            throw new InvalidDataException(
                                $"sys-botbase returned a complete but short response frame: " +
                                $"command={DescribeCommand(cmd)}; expectedBytes={size}; receivedBytes={frameLength}; " +
                                $"prefixHex={ResponsePrefixHex(buffer.AsSpan(0, received))}. " +
                                "The LF boundary was consumed; the TCP stream remains synchronized.");

                        DecodeInto(buffer.AsSpan(0, size - 1), destination.Span);
                        return;
                    }

                    received += count;
                }

                throw new IOException(
                    $"Malformed sys-botbase hex response (missing LF): command={DescribeCommand(cmd)}; " +
                    $"expectedBytes={size}; receivedBytes={received}; " +
                    $"prefixHex={ResponsePrefixHex(buffer.AsSpan(0, received))}.");
            }
            catch (OperationCanceledException ex)
                when (!token.IsCancellationRequested && responseTimeout.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"sys-botbase binary response timeout ({_responseTimeout.TotalSeconds}s): " +
                    $"command={DescribeCommand(cmd)}; expectedBytes={size}; receivedBytes={received}; " +
                    "the incomplete TCP frame was discarded; reconnect before further I/O.",
                    ex);
            }
        }
        catch (Exception ex)
        {
            // A short LF-terminated reply is a complete command frame: report the
            // failed memory read but preserve stream alignment. Partial/canceled/
            // malformed framing is ambiguous and permanently poisons this socket.
            if (!completeFrameConsumed)
                MarkTransportDesynchronized(
                    $"binary command={DescribeCommand(cmd)}; receivedBytes={received}/{size}; " +
                    $"failure={ex.GetType().Name}: {ex.Message}");
            string prefix = buffer is null || received == 0
                ? string.Empty
                : ResponsePrefixHex(buffer.AsSpan(0, Math.Min(received, size)));
            LogError(
                $"sys-botbase binary command={DescribeCommand(cmd)}; expectedBytes={size}; " +
                $"receivedBytes={received}; frameConsumed={completeFrameConsumed}; " +
                $"prefixHex={prefix}; failure={ex.Message}");
            throw;
        }
        finally
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            _commandGate.Release();
        }
    }

    private Task<byte[]> ReadMulti(
        ICommandBuilder b,
        IReadOnlyDictionary<ulong, int> offsetSizes,
        CancellationToken token)
    {
        var totalSize = offsetSizes.Values.Sum();
        var cmd = b.PeekMulti(offsetSizes);
        return ReadBytesFromCmdAsync(cmd, totalSize, token);
    }


    private async Task Write(ICommandBuilder b, byte[] data, ulong offset, CancellationToken token)
    {
        // MaximumTransferSize may be 0x5FA0 for reads; outgoing hex pokes must be smaller.
        int writeChunkSize = Math.Min(MaximumTransferSize, SafeWiFiWriteChunkBytes);
        if (writeChunkSize <= 0)
            throw new InvalidOperationException("Invalid sys-botbase Wi-Fi write chunk size.");
        await _commandGate.WaitAsync(token).ConfigureAwait(false);
        // Cancellation before transmission is harmless, not a broken frame.
        if (token.IsCancellationRequested)
        {
            _commandGate.Release();
            token.ThrowIfCancellationRequested();
        }
        try
        {
            RequireSynchronizedTransport();
            if (data.Length <= writeChunkSize)
            {
                await SendCommandCoreAsync(b.Poke(offset, data), token).ConfigureAwait(false);
                return;
            }

            for (int i = 0; i < data.Length; i += writeChunkSize)
            {
                int length = Math.Min(writeChunkSize, data.Length - i);
                await SendCommandCoreAsync(GetPoke(b, data, offset, i, length), token)
                    .ConfigureAwait(false);
                await Task.Delay((writeChunkSize / DelayFactor) + BaseDelay, token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            MarkTransportDesynchronized($"command failure={ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally { _commandGate.Release(); }
    }

}
