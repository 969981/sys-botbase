using System.Buffers.Binary;

namespace UsbAsyncPrototype;

// Test-only contract: each endpoint task must settle AFTER the native transfer
// has stopped accessing the supplied Memory. Never wrap it in WaitAsync(token).
// The adapter owns native submission/cleanup; this class owns one legacy frame.
// This is NOT a production/native endpoint adapter.
internal sealed class FrameSession(
    Func<Memory<byte>, int, Task<int>> write,
    Func<Memory<byte>, int, Task<int>> read,
    int payloadCap = 4096)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private int broken;
    internal bool Broken => Volatile.Read(ref broken) != 0;
    private const int MaxResponse = 64 * 1024 * 1024;

    internal async Task<byte[]> ExchangeAsync(byte[] command, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Length == 0 || payloadCap <= 0)
            throw new ArgumentOutOfRangeException(nameof(command));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Broken) throw new IOException("USB frame session invalid; reconnect required.");
            token.ThrowIfCancellationRequested();
            // Own a stable command snapshot for the duration of the transfer.
            var payload = (byte[])command.Clone();
            var header = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, checked((uint)payload.Length + 2));
            try
            {
                await ExactWrite(header, token).ConfigureAwait(false);
                await ExactWrite(payload, token).ConfigureAwait(false);
                var responseHeader = new byte[4];
                int n = await read(responseHeader, 5000).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (n != 4) throw new IOException("Short USB response header.");
                int length = BinaryPrimitives.ReadInt32LittleEndian(responseHeader);
                if (length < 0 || length > MaxResponse)
                    throw new IOException("Invalid USB response length.");
                var result = new byte[length];
                int offset = 0;
                while (offset < length)
                {
                    int want = Math.Min(payloadCap, length - offset);
                    n = await read(result.AsMemory(offset, want), 5000).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (n <= 0 || n > want) throw new IOException("Invalid USB payload progress.");
                    offset += n;
                }
                return result;
            }
            catch
            {
                // No replay or next command after a partial/cancelled transaction.
                Volatile.Write(ref broken, 1);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task ExactWrite(Memory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int n = await write(data, 2000).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (n != data.Length) throw new IOException("Incomplete USB command transfer.");
    }
}
