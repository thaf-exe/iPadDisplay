using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace IPadDisplay;

/// Message types. Keep in step with ipad/Sources/Protocol.h and PROTOCOL.md.
enum Msg : byte
{
    // iPad -> host, before anything else
    Hello = 0x01,
    // host -> iPad handshake
    Pair = 0x02, Auth = 0x03,
    // iPad -> host handshake
    AuthOk = 0x04,
    // host -> iPad
    Codec = 0x10, Video = 0x11, CursorPos = 0x12, CursorShape = 0x13, Ping = 0x14, Config = 0x15,
    Camera = 0x16, CameraKeyframe = 0x17,
    // iPad -> host
    Ack = 0x80, Touch = 0x81, KeyframeRequest = 0x82, Pong = 0x83,
    CameraFormat = 0x84, CameraFrame = 0x85, CameraStatus = 0x86,
}

/// One framed connection to the iPad. USB is plaintext (already a trusted, paired cable);
/// Wi-Fi is mutually authenticated and encrypted with a key exchanged over USB.
sealed class Link : IDisposable
{
    public const int Port = 7700;
    const int Version = 1;
    const int MaxIncoming = 4 << 20; // a camera key frame is by far the largest message
    static readonly byte[] Magic = "IPDD"u8.ToArray();

    readonly Socket _socket;
    readonly NetworkStream _stream;
    readonly object _sendLock = new();
    Aes? _sendAes, _recvAes;
    byte[]? _sendMac, _recvMac;
    ulong _sendSeq, _recvSeq;
    byte[] _out = new byte[1 << 18];

    public bool IsUsb { get; }
    public int PanelWidth { get; private set; }
    public int PanelHeight { get; private set; }
    public byte[] DeviceId { get; private set; } = [];

    public Link(Socket socket, bool usb)
    {
        IsUsb = usb;
        _socket = socket;
        socket.NoDelay = true;
        socket.SendTimeout = 4000;
        socket.ReceiveTimeout = 5000; // the iPad answers a ping every second
        _stream = new NetworkStream(socket, ownsSocket: true);
    }

    public void Handshake(Settings settings)
    {
        var (type, hello) = Receive();
        if (type != Msg.Hello || hello.Length < 57 || !hello.AsSpan(0, 4).SequenceEqual(Magic))
            throw new IOException("Not an iPad Display app.");
        if (hello[4] != Version)
            throw new IOException($"The iPad app speaks protocol {hello[4]}, this host speaks {Version}. Update both.");
        PanelWidth = BinaryPrimitives.ReadUInt16LittleEndian(hello.AsSpan(5));
        PanelHeight = BinaryPrimitives.ReadUInt16LittleEndian(hello.AsSpan(7));
        DeviceId = hello.AsSpan(9, 16).ToArray();
        var nonceD = hello.AsSpan(25, 32).ToArray();

        if (IsUsb)
        {
            var key = settings.GetKey(DeviceId);
            if (key == null)
            {
                key = RandomNumberGenerator.GetBytes(32);
                settings.SetKey(DeviceId, key);
            }
            Send(Msg.Pair, [.. settings.HostId, .. key]);
            return;
        }

        var psk = settings.GetKey(DeviceId)
            ?? throw new IOException("This iPad has not been paired. Connect it by USB once.");
        var nonceH = RandomNumberGenerator.GetBytes(32);
        Send(Msg.Auth, [.. settings.HostId, .. nonceH, .. Mac(psk, "host", nonceD, nonceH)]);
        (type, var proof) = Receive();
        if (type != Msg.AuthOk || !CryptographicOperations.FixedTimeEquals(proof, Mac(psk, "ipad", nonceD, nonceH)))
            throw new IOException("The iPad failed authentication. Pair again over USB.");

        _sendAes = NewAes(Mac(psk, "h2d-enc", nonceD, nonceH));
        _recvAes = NewAes(Mac(psk, "d2h-enc", nonceD, nonceH));
        _sendMac = Mac(psk, "h2d-mac", nonceD, nonceH);
        _recvMac = Mac(psk, "d2h-mac", nonceD, nonceH);
    }

    static Aes NewAes(byte[] key) { var a = Aes.Create(); a.Key = key; return a; }

    internal static byte[] Mac(byte[] key, string label, byte[] nonceD, byte[] nonceH) =>
        HMACSHA256.HashData(key, (byte[])[.. Encoding.ASCII.GetBytes(label), .. nonceD, .. nonceH]);

    public void Send(Msg type, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b = default)
    {
        lock (_sendLock)
        {
            int plain = 1 + a.Length + b.Length;
            // Layout: len | body, or len | iv(16) | ciphertext | mac(16)
            int worst = 4 + 16 + plain + 16 + 16;
            if (_out.Length < worst) _out = new byte[worst + worst / 2];
            int at = _sendAes == null ? 4 : 20;
            _out[at] = (byte)type;
            a.CopyTo(_out.AsSpan(at + 1));
            b.CopyTo(_out.AsSpan(at + 1 + a.Length));
            int body = plain;
            if (_sendAes != null)
            {
                var iv = _out.AsSpan(4, 16);
                RandomNumberGenerator.Fill(iv);
                // In-place CBC is supported when source and destination start at the same address.
                int ct = _sendAes.EncryptCbc(_out.AsSpan(20, plain), iv, _out.AsSpan(20), PaddingMode.PKCS7);
                RecordMac(_sendMac!, _sendSeq++, _out.AsSpan(4, 16 + ct), _out.AsSpan(20 + ct, 16));
                body = 16 + ct + 16;
            }
            BinaryPrimitives.WriteInt32LittleEndian(_out, body);
            _stream.Write(_out, 0, 4 + body);
        }
    }

    public (Msg, byte[]) Receive()
    {
        Span<byte> head = stackalloc byte[4];
        _stream.ReadExactly(head);
        int len = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (len < 1 || len > MaxIncoming) throw new IOException("Bad message length.");
        var body = new byte[len];
        _stream.ReadExactly(body);
        if (_recvAes != null)
        {
            if (len < 48) throw new IOException("Short encrypted record.");
            Span<byte> mac = stackalloc byte[16];
            RecordMac(_recvMac!, _recvSeq++, body.AsSpan(0, len - 16), mac);
            if (!CryptographicOperations.FixedTimeEquals(mac, body.AsSpan(len - 16)))
                throw new IOException("Record failed authentication.");
            body = _recvAes.DecryptCbc(body.AsSpan(16, len - 32), body.AsSpan(0, 16));
            if (body.Length < 1) throw new IOException("Empty record.");
        }
        return ((Msg)body[0], body[1..]);
    }

    /// The sequence number stops recorded traffic from being replayed or reordered.
    static void RecordMac(byte[] key, ulong seq, ReadOnlySpan<byte> data, Span<byte> dest16)
    {
        using var h = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        Span<byte> s = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(s, seq);
        h.AppendData(s);
        h.AppendData(data);
        Span<byte> full = stackalloc byte[32];
        h.GetHashAndReset(full);
        full[..16].CopyTo(dest16);
    }

    public void Dispose() { try { _socket.Shutdown(SocketShutdown.Both); } catch { } _stream.Dispose(); }
}
