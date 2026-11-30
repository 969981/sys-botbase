using LibUsbDotNet;
using LibUsbDotNet.LibUsb;
using LibUsbDotNet.Main;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace SysBot.Base;

/// <summary>Legacy USB transport using LibUsbDotNet 3.x; public byte[] API retained.</summary>
public abstract class SwitchUSB : IConsoleConnection
{
    private static readonly Lazy<UsbContext> Context = new(() => new UsbContext());
    private readonly object _sync = new();
    private readonly int Port;
    private IUsbDevice? device;
    private UsbEndpointReader? reader;
    private UsbEndpointWriter? writer;
    private const int MaxResponseBytes = 64 * 1024 * 1024;
    private int _readDelayMilliseconds = 1;
    private int _readTransferSizeOverride;

    /// <summary>Artificial pacing before USB header and each payload read.
    /// Default 1 preserves legacy timing. Zero removes sleeps, not I/O deadlines.
    /// Enable zero only after validating the physical USB connection.</summary>
    public int ReadDelayMilliseconds
    {
        get => Volatile.Read(ref _readDelayMilliseconds);
        set
        {
            if (value is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(value));
            Volatile.Write(ref _readDelayMilliseconds, value);
        }
    }

    /// <summary>Experimental host USB payload request cap. Null preserves
    /// LibUsbDotNet's default. Explicit sizes are 4/8/16/32/64/128 KiB.
    /// Set while idle and validate on the physical device. No firmware negotiation.</summary>
    public int? ReadTransferSizeOverride
    {
        get { int size=Volatile.Read(ref _readTransferSizeOverride); return size==0?null:size; }
        set
        {
            if(value.HasValue&&!UsbPayloadReadPlan.IsSupportedOverride(value.Value))
                throw new ArgumentOutOfRangeException(nameof(value));
            Volatile.Write(ref _readTransferSizeOverride,value??0);
        }
    }

    protected SwitchUSB(int port)
    {
        Port = port;
        Name = Label = $"USB-{port}";
    }

    public int BaseDelay { get; set; } = 1;
    public bool Connected { get; protected set; }
    public int DelayFactor { get; set; } = 1000;
    public string Label { get; set; }
    public int MaximumTransferSize { get; set; } = 0x1C0;
    public string Name { get; }

    public void Connect()
    {
        lock (_sync)
        {
            Disconnect();
            device = TryFindUSB() ?? throw new Exception("USB device not found. Check libusb driver and physical port.");
            try
            {
                if (device.IsOpen) device.Close();
                device.Open();
                device.SetConfiguration(1);
                if (!device.ClaimInterface(0))
                {
                    device.ReleaseInterface(0);
                    if (!device.ClaimInterface(0)) throw new IOException("USB interface claim failed.");
                }
                reader = device.OpenEndpointReader(ReadEndpointID.Ep01);
                writer = device.OpenEndpointWriter(WriteEndpointID.Ep01);
                Connected = true;
            }
            catch { Disconnect(); throw; }
        }
    }

    public void Disconnect()
    {
        lock (_sync)
        {
            var old = device;
            Connected = false;
            reader = null;
            writer = null;
            device = null;
            if (old is null) return;
            try
            {
                if (old.IsOpen)
                {
                    try { old.ReleaseInterface(0); }
                    finally { old.Close(); }
                }
            }
            finally { old.Dispose(); }
        }
    }

    public void Log(string message) => LogInfo(message);
    public void LogError(string message) => LogUtil.LogErrorCore(Label, message);
    public void LogInfo(string message) => LogUtil.LogInfoCore(Label, message);

    public int Read(byte[] buffer)
    {
        lock (_sync)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return ReadBulkIntoUSB(buffer);
        }
    }
    public void Reset() { Disconnect(); Connect(); }
    public int Send(byte[] buffer) { lock (_sync) return SendInternal(buffer); }

    public void WriteSmall(ICommandBuilder b, ReadOnlySpan<byte> data, ulong offset)
    {
        lock (_sync)
        {
            SendInternal(b.Poke(offset, data, false));
            Thread.Sleep(1);
        }
    }

    // One transaction lock for command header, payload and complete reply.
    protected byte[] ExchangeUSB(byte[] command)
    {
        lock (_sync)
        {
            SendInternal(command);
            return ReadBulkUSB();
        }
    }

    protected byte[] PixelPeekUSB() => ReadBulkUSB();

    protected byte[] Read(ICommandBuilder b, ulong offset, int length)
    {
        if (length < 0 || length > MaxResponseBytes) throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0) return Array.Empty<byte>();
        return RequireLength(ExchangeUSB(b.Peek(offset, length, false)), length);
    }
    protected static byte[] RequireLength(byte[] response, int length)
    {
        if (response.Length != length)
            throw new InvalidDataException($"USB response length {response.Length}, expected {length}.");
        return response;
    }

    private static int ReadResponseHeader(UsbEndpointReader endpoint,int readDelay)
    {
        if (readDelay != 0) Thread.Sleep(readDelay);
        Span<byte> header=stackalloc byte[4];
        var ec=endpoint.Read(header,5000,out int received);
        if(ec!=Error.Success||received!=header.Length)
            throw new IOException($"USB header failed: {ec}, {received}/4.");
        int size=BinaryPrimitives.ReadInt32LittleEndian(header);
        if(size<0||size>MaxResponseBytes) throw new IOException("Invalid USB response length.");
        return size;
    }

    private static void ReadResponsePayload(UsbEndpointReader endpoint,Span<byte> buffer,int readDelay,int cap)
    {
        int offset=0;
        while(offset<buffer.Length)
        {
            if(readDelay!=0) Thread.Sleep(readDelay);
            int want=UsbPayloadReadPlan.Next(buffer.Length,offset,cap);
            var ec=endpoint.Read(buffer,offset,want,5000,out int n);
            if(ec!=Error.Success)
                throw new IOException($"USB payload failed: {ec}, {n}/{want}.");
            offset=UsbPayloadReadPlan.Advance(offset,want,n);
        }
    }

    protected byte[] ReadBulkUSB()
    {
        lock(_sync)
        {
            try
            {
                int delay=ReadDelayMilliseconds;
                int cap=ReadTransferSizeOverride??UsbEndpointReader.DefReadBufferSize;
                var endpoint=reader??throw new IOException("USB device not connected.");
                int size=ReadResponseHeader(endpoint,delay);
                var buffer=new byte[size];
                ReadResponsePayload(endpoint,buffer,delay,cap);
                return buffer;
            }
            catch { Disconnect(); throw; }
        }
    }

    private int ReadBulkIntoUSB(byte[] destination)
    {
        // Caller holds the transaction lock. On a short destination the
        // unread payload cannot be reused as a header, so disconnect.
        try
        {
            int delay=ReadDelayMilliseconds;
                int cap=ReadTransferSizeOverride??UsbEndpointReader.DefReadBufferSize;
            var endpoint=reader??throw new IOException("USB device not connected.");
            int size=ReadResponseHeader(endpoint,delay);
            if(size>destination.Length) throw new IOException("USB response exceeds destination; reconnect required.");
            ReadResponsePayload(endpoint,destination.AsSpan(0,size),delay,cap);
            return size;
        }
        catch { Disconnect(); throw; }
    }

    protected byte[] ReadMulti(ICommandBuilder b, IReadOnlyDictionary<ulong, int> offsetSizes)
    {
        int length = 0;
        foreach (var n in offsetSizes.Values)
        {
            if (n < 0) throw new ArgumentOutOfRangeException(nameof(offsetSizes));
            length = checked(length + n);
        }
        if (length > MaxResponseBytes) throw new ArgumentOutOfRangeException(nameof(offsetSizes));
        if (length == 0) return Array.Empty<byte>();
        return RequireLength(ExchangeUSB(b.PeekMulti(offsetSizes, false)), length);
    }

    protected void Write(ICommandBuilder b, ReadOnlySpan<byte> data, ulong offset)
    {
        lock (_sync)
        {
            if (MaximumTransferSize <= 0) throw new InvalidOperationException("Invalid write chunk size.");
            if (data.Length <= MaximumTransferSize) { WriteSmall(b, data, offset); return; }
            while (!data.IsEmpty)
            {
                int length = Math.Min(data.Length, MaximumTransferSize);
                WriteSmall(b, data[..length], offset);
                data = data[length..];
                offset += (uint)length;
                Thread.Sleep(MaximumTransferSize / DelayFactor + BaseDelay);
            }
        }
    }

    private int SendInternal(ReadOnlySpan<byte> buffer)
    {
        try
        {
            var endpoint = writer ?? throw new IOException("USB device not connected.");
            // Preserve legacy length = command bytes + 2, payload omits CRLF.
            Span<byte> header = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, checked((uint)buffer.Length + 2));
            var ec = endpoint.Write(header, 2000, out int n);
            if (ec != Error.Success || n != 4) throw new IOException($"USB command header failed: {ec}, {n}/4.");
            ec = endpoint.Write(buffer, 2000, out n);
            if (ec != Error.Success || n != buffer.Length) throw new IOException($"USB command failed: {ec}, {n}/{buffer.Length}.");
            return n;
        }
        catch { Disconnect(); throw; }
    }

    private IUsbDevice? TryFindUSB()
    {
        var context = Context.Value;
        lock (context)
        {
            using var devices = context.FindAll(new UsbDeviceFinder { Vid = 0x057E, Pid = 0x3000 });
            IUsbDevice? match = null;
            try
            {
                foreach (var candidate in devices)
                {
                    // 3.x exposes topology rather than the 2.x Windows registry Address.
                    var ports = candidate.LocationId.PortNumbers;
                    if (ports.Count == 0 || ports[^1] != Port) continue;
                    if (match != null) throw new IOException("Ambiguous USB physical port. Select an unambiguous port.");
                    match = candidate.Clone();
                }
                var selected = match;
                match = null;
                return selected;
            }
            finally { match?.Dispose(); }
        }
    }
}
