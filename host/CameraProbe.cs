using System.Buffers.Binary;
using System.Diagnostics;

namespace IPadDisplay;

/// Measures the iPad's camera stream. IPADDISPLAY_CAMERA = "front|back,width,height,fps,Mbit/s[,file.h264]"
sealed class CameraProbe
{
    readonly Link _link;
    readonly FileStream? _file;
    readonly Stopwatch _window = Stopwatch.StartNew();
    readonly List<double> _age = [], _gap = [];
    long _bytes, _last;
    int _biggest;

    CameraProbe(Link link, string spec)
    {
        _link = link;
        var p = spec.Split(',');
        var m = new byte[10];
        m[0] = (byte)(p[0] == "front" ? 1 : 2);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1), ushort.Parse(p[1]));
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(3), ushort.Parse(p[2]));
        m[5] = byte.Parse(p[3]);
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(6), uint.Parse(p[4]) * 1_000_000);
        if (p.Length > 5) _file = new FileStream(p[5], FileMode.Create);
        link.Send(Msg.Camera, m);
    }

    public static CameraProbe? FromEnvironment(Link link) =>
        Environment.GetEnvironmentVariable("IPADDISPLAY_CAMERA") is { Length: > 0 } s ? new(link, s) : null;

    public void Handle(Msg type, byte[] body)
    {
        if (type == Msg.CameraStatus && body.Length >= 2)
            Log.Info($"Camera {body[0]}: {body[1] switch { 0 => "off", 1 => "on", 2 => "permission denied on the iPad", _ => "failed" }}");
        else if (type == Msg.CameraFormat && body.Length >= 9)
        {
            int sps = BitConverter.ToUInt16(body, 5), pps = BitConverter.ToUInt16(body, 7);
            if (body.Length < 9 + sps + pps) return;
            Log.Info($"Camera sends {BitConverter.ToUInt16(body, 1)}x{BitConverter.ToUInt16(body, 3)}");
            Unit(body.AsSpan(9, sps));
            Unit(body.AsSpan(9 + sps, pps));
        }
        else if (type == Msg.CameraFrame && body.Length > 5)
        {
            for (int at = 5; at + 4 <= body.Length;)
            {
                int n = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(at));
                if (n <= 0 || at + 4 + n > body.Length) break;
                Unit(body.AsSpan(at + 4, n));
                at += 4 + n;
            }
            long now = Stopwatch.GetTimestamp();
            if (_last != 0) _gap.Add(Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds);
            _last = now;
            _age.Add(BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(1)) / 1000.0);
            _bytes += body.Length;
            _biggest = Math.Max(_biggest, body.Length);
            if (_window.Elapsed.TotalSeconds < 5) return;
            _age.Sort(); _gap.Sort();
            Log.Info($"camera {_age.Count / _window.Elapsed.TotalSeconds:0.0} per second, {_bytes * 8 / _window.Elapsed.TotalSeconds / 1e6:0.0} Mbit/s, " +
                     $"capture to sent median {_age[_age.Count / 2]:0} ms p95 {_age[(int)(_age.Count * .95)]:0}, worst gap {_gap[^1]:0} ms, biggest {_biggest / 1024} KB");
            _age.Clear(); _gap.Clear(); _bytes = 0; _biggest = 0;
            _window.Restart();
        }
    }

    void Unit(ReadOnlySpan<byte> nal)
    {
        if (_file == null) return;
        _file.Write([0, 0, 0, 1]);
        _file.Write(nal);
        _file.Flush();
    }
}
