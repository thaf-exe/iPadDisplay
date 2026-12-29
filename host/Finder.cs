using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace IPadDisplay;

/// TCP to an app on the iPad through Apple's own USB service, so no driver of ours is involved.
static class UsbMux
{
    static readonly IPEndPoint Service = new(IPAddress.Loopback, 27015);

    static Socket Open()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        { NoDelay = true, ReceiveTimeout = 3000, SendTimeout = 3000 };
        try { s.Connect(Service); return s; } catch { s.Dispose(); throw; }
    }

    static XElement Request(Socket s, string body)
    {
        var xml = Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict>" + body +
            "<key>ClientVersionString</key><string>iPadDisplay</string><key>ProgName</key><string>iPadDisplay</string></dict></plist>");
        var packet = new byte[16 + xml.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, packet.Length);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), 1);  // plist protocol
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), 8);  // plist message
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(12), 1); // tag
        xml.CopyTo(packet, 16);
        s.Send(packet);

        // Read exactly one reply: after Connect the same socket carries the app's own bytes.
        var head = ReadExact(s, 16);
        int len = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (len is < 16 or > 1 << 20) throw new IOException("Bad reply from the Apple USB service.");
        var text = Encoding.UTF8.GetString(ReadExact(s, len - 16)).TrimEnd('\0', '\n');
        int doctype = text.IndexOf("<plist", StringComparison.Ordinal); // skip the DTD reference
        return XElement.Parse(text[doctype..]).Element("dict")!;
    }

    static byte[] ReadExact(Socket s, int n)
    {
        var b = new byte[n];
        for (int at = 0; at < n;)
        {
            int got = s.Receive(b, at, n - at, SocketFlags.None);
            if (got == 0) throw new IOException("The Apple USB service closed the connection.");
            at += got;
        }
        return b;
    }

    static XElement? Value(XElement dict, string key) =>
        dict.Elements("key").FirstOrDefault(k => k.Value == key)?.ElementsAfterSelf().FirstOrDefault();

    static List<int> Devices()
    {
        using var s = Open();
        var reply = Request(s, "<key>MessageType</key><string>ListDevices</string>");
        var list = new List<int>();
        foreach (var d in Value(reply, "DeviceList")?.Elements("dict") ?? [])
        {
            var props = Value(d, "Properties");
            if (props != null && Value(props, "ConnectionType")?.Value == "USB")
                list.Add(int.Parse(Value(d, "DeviceID")!.Value));
        }
        return list;
    }

    /// A socket to the iPad app, or null if no cabled device is running it.
    public static Socket? TryConnect(int port)
    {
        List<int> devices;
        try { devices = Devices(); }
        catch (SocketException) { return null; } // Apple Mobile Device Service missing or stopped
        foreach (int id in devices)
        {
            var s = Open();
            try
            {
                int swapped = BinaryPrimitives.ReverseEndianness((ushort)port);
                var reply = Request(s, $"<key>MessageType</key><string>Connect</string><key>DeviceID</key><integer>{id}</integer><key>PortNumber</key><integer>{swapped}</integer>");
                if (Value(reply, "Number")?.Value == "0") return s;
            }
            catch (Exception e) when (e is IOException or SocketException) { }
            s.Dispose();
        }
        return null;
    }
}

/// Finds the iPad app on the local network. The PC asks and the iPad answers, so Windows
/// Firewall sees only a reply to outgoing traffic and needs no exception.
static class Lan
{
    static readonly byte[] Query = "IPDD?"u8.ToArray();
    static readonly byte[] Answer = "IPDD!"u8.ToArray();

    public static Socket? TryConnect(Settings settings)
    {
        foreach (var ip in Discover(settings))
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                if (s.ConnectAsync(ip, Link.Port).Wait(1500) && s.Connected)
                {
                    if (settings.LastIp != ip.ToString()) { settings.LastIp = ip.ToString(); settings.Save(); }
                    return s;
                }
            }
            catch (AggregateException) { }
            s.Dispose();
        }
        return null;
    }

    static List<IPAddress> Discover(Settings settings)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        udp.Client.ReceiveTimeout = 400;
        udp.Client.IOControl(unchecked((int)0x9800000C), [0], null); // ignore ICMP port-unreachable resets
        var targets = new HashSet<IPAddress>();
        // Some access points drop broadcasts, so also ask the last known address directly.
        if (IPAddress.TryParse(settings.LastIp, out var last)) targets.Add(last);
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var a in nic.GetIPProperties().UnicastAddresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                uint ip = BinaryPrimitives.ReadUInt32BigEndian(a.Address.GetAddressBytes());
                uint mask = BinaryPrimitives.ReadUInt32BigEndian(a.IPv4Mask.GetAddressBytes());
                var b = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(b, ip | ~mask);
                targets.Add(new IPAddress(b));
            }
        }
        foreach (var t in targets)
            try { udp.Send(Query, new IPEndPoint(t, Link.Port)); } catch (SocketException) { }

        var found = new List<IPAddress>();
        long until = Environment.TickCount64 + 400;
        while (Environment.TickCount64 < until)
        {
            try
            {
                IPEndPoint? from = null;
                var r = udp.Receive(ref from);
                if (r.Length == 21 && r.AsSpan(0, 5).SequenceEqual(Answer) &&
                    settings.GetKey(r[5..]) != null && !found.Contains(from.Address))
                    found.Add(from.Address);
            }
            catch (SocketException) { break; }
        }
        return found;
    }
}
