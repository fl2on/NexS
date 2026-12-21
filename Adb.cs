using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace NexS;

/// <summary>
/// A small ADB host over WinUSB, so a USB cable works without Android's tethering settings and
/// without adb.exe (our own code). Android's adbd advertises WinUSB through
/// MS OS descriptors, so Windows binds its inbox driver with no install. Only what NexS needs:
/// connect, RSA authentication, and streams to "tcp:" and "shell:" services on the phone.
/// </summary>
internal sealed class AdbDevice : IDisposable
{
    private static readonly Guid AdbInterface = new("F72FE0D4-CBCB-407D-8814-9ED673D0DD6B");
    private const uint Cnxn = 0x4e584e43, Auth = 0x48545541, Open = 0x4e45504f, Okay = 0x59414b4f, Clse = 0x45534c43, Wrte = 0x45545257;

    private readonly SafeFileHandle file;
    private readonly IntPtr usb;
    private readonly byte pipeIn, pipeOut;
    private readonly UsbWriteGate sendGate = new();
    private readonly ConcurrentDictionary<uint, AdbStream> streams = new();
    private uint nextId = 1;
    private int maxPayload = 4096;
    private bool checksums = true;
    private volatile bool closed;
    internal string Serial { get; }
    internal string Topology { get; private init; } = "";

    private AdbDevice(SafeFileHandle file, IntPtr usb, byte pipeIn, byte pipeOut, string serial)
    {
        this.file = file;
        this.usb = usb;
        this.pipeIn = pipeIn;
        this.pipeOut = pipeOut;
        Serial = serial;
    }

    internal bool Closed => closed;

    /// <summary>Lists the device paths of phones with USB debugging on.</summary>
    internal static List<string> Paths()
    {
        var found = new List<string>();
        var guid = AdbInterface;
        var set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, 0x12); // PRESENT | DEVICEINTERFACE
        if (set == new IntPtr(-1)) return found;
        try
        {
            var data = new SpDeviceInterfaceData { Size = Marshal.SizeOf<SpDeviceInterfaceData>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data); i++)
            {
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int size, IntPtr.Zero);
                var detail = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6); // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W
                    if (SetupDiGetDeviceInterfaceDetail(set, ref data, detail, size, out _, IntPtr.Zero))
                        found.Add(Marshal.PtrToStringUni(detail + 4)!);
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return found;
    }

    /// <summary>Opens the phone's ADB interface. Throws IOException if another program (adb.exe) holds it.</summary>
    internal static AdbDevice OpenDevice(string path)
    {
        var file = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000080, IntPtr.Zero); // RW, share RW, OPEN_EXISTING, OVERLAPPED
        if (file.IsInvalid) throw new IOException(UiLang.Pick("Otra aplicación está usando el USB del móvil (por ejemplo adb).", "Another app is using your phone's USB connection (such as adb)."), Marshal.GetHRForLastWin32Error());
        if (!WinUsb_Initialize(file, out var usb))
        {
            file.Dispose();
            throw new IOException(UiLang.Pick("WinUSB no pudo abrir el móvil.", "WinUSB couldn't access your phone."));
        }
        byte input = 0, output = 0;
        if (WinUsb_QueryInterfaceSettings(usb, 0, out var iface))
        {
            for (byte i = 0; i < iface.NumEndpoints; i++)
            {
                if (!WinUsb_QueryPipe(usb, 0, i, out var pipe) || pipe.PipeType != 2) continue; // bulk
                if ((pipe.PipeId & 0x80) != 0) input = pipe.PipeId;
                else output = pipe.PipeId;
            }
        }
        if (input == 0 || output == 0)
        {
            WinUsb_Free(usb);
            file.Dispose();
            throw new IOException(UiLang.Pick("El móvil no expone ADB.", "ADB is unavailable on your phone."));
        }
        byte on = 1;
        WinUsb_SetPipePolicy(usb, output, 1, 1, ref on); // SHORT_PACKET_TERMINATE: zero-length packets end exact-size writes
        byte off = 0;
        // AUTO_SUSPEND is on by default: after 5 s idle WinUSB suspends the port and the next packet pays
        // the wake-up (measured 5 ms -> up to 28 ms). A tethering cable should never sleep.
        WinUsb_SetPowerPolicy(usb, 0x81, 1, ref off);
        string serial = path.Split('#') is { Length: > 2 } parts ? parts[2] : path;
        return new AdbDevice(file, usb, input, output, serial) { Topology = UsbTopology.Describe(path) };
    }

    /// <summary>CNXN and RSA authentication. onPrompt runs when the phone shows "Allow USB debugging?".</summary>
    internal async Task ConnectAsync(RSA key, Action onPrompt, CancellationToken token)
    {
        await Task.Run(() =>
        {
            // 64 KB frames, not 256 KB: a game packet never waits behind a big download chunk on the cable
            // (256 KB is ~7 ms on USB 2.0, 64 KB under 2 ms). One frame in flight per stream still fills USB.
            Send(Cnxn, 0x01000001, 64 * 1024, Encoding.ASCII.GetBytes("host::NexS\0"));
            bool signed = false;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var (command, arg0, arg1, payload) = Receive();
                if (command == Cnxn)
                {
                    maxPayload = (int)Math.Clamp(arg1, 4096u, 64 * 1024u);
                    checksums = arg0 < 0x01000001; // adbd from Android 9 on ignores them: skip the per-byte sum
                    return;
                }
                if (command != Auth || arg0 != 1) continue;
                if (!signed)
                {
                    signed = true; // known key: the phone accepts the signature silently
                    Send(Auth, 2, 0, key.SignHash(payload, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1));
                }
                else
                {
                    onPrompt(); // unknown key: offer it, the phone asks the user
                    Send(Auth, 3, 0, PublicKey(key));
                }
            }
        }, token);
        _ = Task.Factory.StartNew(ReadLoop, TaskCreationOptions.LongRunning);
    }

    internal async Task<AdbStream> OpenAsync(string destination, CancellationToken token)
    {
        if (closed) throw new IOException(UiLang.Pick("USB desconectado.", "USB disconnected."));
        var stream = new AdbStream(this, Interlocked.Increment(ref nextId));
        streams[stream.LocalId] = stream;
        Send(Open, stream.LocalId, 0, Encoding.ASCII.GetBytes(destination + "\0"));
        using var reg = token.Register(() => stream.Fail());
        if (!await stream.Opened.Task.ConfigureAwait(false))
        {
            streams.TryRemove(stream.LocalId, out _);
            throw new IOException(UiLang.Pick("El móvil rechazó ", "Phone rejected ") + destination);
        }
        return stream;
    }

    /// <summary>Runs a shell command on the phone and returns its output.</summary>
    internal async Task<string> ShellAsync(string command, CancellationToken token)
    {
        await using var stream = await OpenAsync("shell:" + command, token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(token).ConfigureAwait(false);
    }

    private void ReadLoop()
    {
        try
        {
            while (!closed)
            {
                var (command, arg0, arg1, payload) = Receive();
                if (!streams.TryGetValue(arg1, out var stream)) continue;
                switch (command)
                {
                    case Okay:
                        stream.RemoteId = arg0;
                        if (!stream.Opened.TrySetResult(true)) stream.WriteReady.Release();
                        break;
                    case Wrte:
                        stream.ReceiveData(payload);
                        break;
                    case Clse:
                        streams.TryRemove(arg1, out _);
                        stream.Fail();
                        break;
                }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
        finally { Dispose(); }
    }

    internal int MaxPayload => maxPayload;

    internal void Send(uint command, uint arg0, uint arg1, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[24];
        uint sum = 0;
        if (checksums) foreach (var b in payload) sum += b;
        BitConverter.TryWriteBytes(header[0..], command);
        BitConverter.TryWriteBytes(header[4..], arg0);
        BitConverter.TryWriteBytes(header[8..], arg1);
        BitConverter.TryWriteBytes(header[12..], payload.Length);
        BitConverter.TryWriteBytes(header[16..], sum);
        BitConverter.TryWriteBytes(header[20..], command ^ 0xffffffff);
        sendGate.Enter(payload.Length);
        try
        {
            if (closed) throw new IOException(UiLang.Pick("USB desconectado.", "USB disconnected."));
            Write(header);
            if (payload.Length > 0) Write(payload);
        }
        finally { sendGate.Exit(); }
    }

    internal void Forget(uint id) => streams.TryRemove(id, out _);

    private unsafe void Write(ReadOnlySpan<byte> data)
    {
        fixed (byte* pointer = data)
            if (!WinUsb_WritePipe(usb, pipeOut, pointer, data.Length, out int written, IntPtr.Zero) || written != data.Length)
                throw new IOException(UiLang.Pick("USB desconectado.", "USB disconnected."));
    }

    private (uint, uint, uint, byte[]) Receive()
    {
        Span<byte> header = stackalloc byte[24];
        ReadExact(header);
        uint command = BitConverter.ToUInt32(header);
        int length = BitConverter.ToInt32(header[12..]);
        if (BitConverter.ToUInt32(header[20..]) != (command ^ 0xffffffff) || length < 0 || length > 1 << 20)
            throw new IOException(UiLang.Pick("Mensaje ADB no válido.", "Invalid ADB message."));
        byte[] payload = length == 0 ? [] : new byte[length];
        ReadExact(payload);
        return (command, BitConverter.ToUInt32(header[4..]), BitConverter.ToUInt32(header[8..]), payload);
    }

    // WinUSB completes each synchronous read before we release the pointer.
    // A short read continues in place, without allocating a second buffer.
    private unsafe void ReadExact(Span<byte> remaining)
    {
        int empty = 0;
        while (!remaining.IsEmpty)
        {
            int read;
            fixed (byte* buffer = remaining)
            {
                if (!WinUsb_ReadPipe(usb, pipeIn, buffer, remaining.Length, out read, IntPtr.Zero) || closed)
                    throw new IOException(UiLang.Pick("USB desconectado.", "USB disconnected."));
            }
            empty = read == 0 ? empty + 1 : 0;
            if (empty > 8 || (uint)read > (uint)remaining.Length)
                throw new IOException(UiLang.Pick("Lectura USB interrumpida.", "USB read interrupted."));
            remaining = remaining[read..];
        }
    }

    /// <summary>Android's key format: mincrypt RSAPublicKey struct, base64, then " name".</summary>
    private static byte[] PublicKey(RSA key)
    {
        var p = key.ExportParameters(false);
        var n = new BigInteger(p.Modulus, isUnsigned: true, isBigEndian: true);
        int words = p.Modulus!.Length / 4;
        var r32 = BigInteger.One << 32;
        var n0 = n % r32;
        var n0inv = (uint)((r32 - BigInteger.ModPow(n0, (BigInteger)(1L << 31) - 1, r32)) % r32); // -1/n0 mod 2^32 (n0 odd: n0^(2^31-1) = n0^-1)
        var rr = BigInteger.ModPow(2, words * 32 * 2, n);
        using var data = new MemoryStream();
        using var w = new BinaryWriter(data);
        w.Write(words);
        w.Write(n0inv);
        foreach (var value in new[] { n, rr })
        {
            var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: false);
            Array.Resize(ref bytes, words * 4);
            w.Write(bytes);
        }
        w.Write(65537);
        return Encoding.ASCII.GetBytes(Convert.ToBase64String(data.ToArray()) + $" NexS@{Environment.MachineName}\0");
    }

    /// <summary>The PC's ADB key, kept in the user's profile and protected with DPAPI.</summary>
    internal static RSA LoadKey()
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NexS");
        string file = Path.Combine(folder, "adbkey.bin");
        var key = RSA.Create();
        try
        {
            key.ImportPkcs8PrivateKey(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser), out _);
            return key;
        }
        catch (Exception error) when (error is IOException or CryptographicException or UnauthorizedAccessException)
        {
            key.Dispose();
            key = RSA.Create(2048);
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(file, ProtectedData.Protect(key.ExportPkcs8PrivateKey(), null, DataProtectionScope.CurrentUser));
            return key;
        }
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        foreach (var stream in streams.Values) stream.Fail();
        streams.Clear();
        WinUsb_AbortPipe(usb, pipeIn);
        WinUsb_Free(usb);
        file.Dispose();
    }

    // ---- interop ----
    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct UsbInterfaceDescriptor { public byte Length, Type, Number, Alternate, NumEndpoints, Class, SubClass, Protocol, Name; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PipeInformation { public int PipeType; public byte PipeId; public ushort MaximumPacketSize; public byte Interval; }

    [DllImport("setupapi.dll", SetLastError = true)] private static extern IntPtr SetupDiGetClassDevs(ref Guid guid, IntPtr enumerator, IntPtr parent, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid guid, uint index, ref SpDeviceInterfaceData data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SpDeviceInterfaceData data, IntPtr detail, int size, out int required, IntPtr info);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_Initialize(SafeFileHandle file, out IntPtr handle);
    [DllImport("winusb.dll")] private static extern bool WinUsb_Free(IntPtr handle);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_QueryInterfaceSettings(IntPtr handle, byte alternate, out UsbInterfaceDescriptor descriptor);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_QueryPipe(IntPtr handle, byte alternate, byte index, out PipeInformation pipe);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_SetPowerPolicy(IntPtr handle, uint policy, uint length, ref byte value);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_SetPipePolicy(IntPtr handle, byte pipe, uint policy, uint length, ref byte value);
    [DllImport("winusb.dll", SetLastError = true)] private static extern unsafe bool WinUsb_ReadPipe(IntPtr handle, byte pipe, byte* buffer, int length, out int transferred, IntPtr overlapped);
    [DllImport("winusb.dll", SetLastError = true)] private static extern unsafe bool WinUsb_WritePipe(IntPtr handle, byte pipe, byte* buffer, int length, out int transferred, IntPtr overlapped);
    [DllImport("winusb.dll")] private static extern bool WinUsb_AbortPipe(IntPtr handle, byte pipe);
}

/// <summary>One ADB stream as a .NET Stream; SslStream runs on top of it.</summary>
internal sealed class AdbStream(AdbDevice device, uint localId) : Stream
{
    internal readonly uint LocalId = localId;
    internal uint RemoteId;
    internal readonly TaskCompletionSource<bool> Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly SemaphoreSlim WriteReady = new(0);
    // ADB multiplexes by stream ID. Withhold only this stream's next OKAY
    // when its consumer is behind. Never block the shared USB reader.
    private readonly Channel<byte[]> Incoming = Channel.CreateBounded<byte[]>(64);
    private readonly object window = new();
    private int buffered, chunks;
    private bool paused;

    internal void ReceiveData(byte[] bytes)
    {
        lock (window)
        {
            if (failed) return;
            if (paused) throw new IOException(UiLang.Pick("ADB excedió la ventana del flujo.", "ADB exceeded the flow window."));
            if (bytes.Length > 0)
            {
                if (!Incoming.Writer.TryWrite(bytes)) return;
                buffered += bytes.Length;
                chunks++;
            }
            paused = buffered >= 512 * 1024 || chunks >= 64;
            if (paused) return;
        }
        device.Send(0x59414b4f, LocalId, RemoteId, []);
    }

    private void Consumed(int count, bool complete)
    {
        lock (window)
        {
            buffered -= count;
            if (complete) chunks--;
            if (failed || !paused || buffered > 256 * 1024 || chunks > 32) return;
            paused = false;
        }
        device.Send(0x59414b4f, LocalId, RemoteId, []);
    }
    private ReadOnlyMemory<byte> pending;
    private volatile bool failed;

    internal void Fail()
    {
        failed = true;
        Opened.TrySetResult(false);
        Incoming.Writer.TryComplete();
        WriteReady.Release();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (buffer.IsEmpty) return 0;
        if (pending.IsEmpty)
        {
            if (!await Incoming.Reader.WaitToReadAsync(token).ConfigureAwait(false)) return 0;
            Incoming.Reader.TryRead(out var next);
            pending = next;
        }
        int count = Math.Min(buffer.Length, pending.Length);
        pending.Span[..count].CopyTo(buffer.Span);
        pending = pending[count..];
        Consumed(count, pending.IsEmpty);
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        while (!buffer.IsEmpty)
        {
            if (failed) throw new IOException(UiLang.Pick("Stream USB cerrado.", "USB stream closed."));
            int count = Math.Min(buffer.Length, device.MaxPayload);
            device.Send(0x45545257, LocalId, RemoteId, buffer.Span[..count]);
            buffer = buffer[count..];
            await WriteReady.WaitAsync(token).ConfigureAwait(false); // the phone's OKAY: one write in flight per stream
            if (failed) throw new IOException(UiLang.Pick("Stream USB cerrado.", "USB stream closed."));
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override void Flush() { }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !failed)
        {
            failed = true;
            try { device.Send(0x45534c43, LocalId, RemoteId, []); } catch (IOException) { }
            device.Forget(LocalId);
            Incoming.Writer.TryComplete();
            WriteReady.Release();
        }
        base.Dispose(disposing);
    }
}
