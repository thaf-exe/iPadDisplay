using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using SharpGen.Runtime;

namespace IPadDisplay;

/// Finds the iPad, keeps the virtual display alive while it is connected, and prefers the cable.
sealed class Service(Settings settings)
{
    readonly ManualResetEvent _stop = new(false);
    readonly AutoResetEvent _wake = new(false);
    Thread? _thread;
    VirtualDisplay? _display;
    string _gpu = "";
    volatile Session? _session;

    public event Action<string>? Status;

    public void Start() { _thread = new Thread(Run) { IsBackground = true, Name = "service" }; _thread.Start(); }

    /// Applies changed settings by reconnecting.
    public void Restart() { _session?.Close(); _wake.Set(); }

    public void Stop() { _stop.Set(); _session?.Close(); _wake.Set(); _thread?.Join(8000); }

    void Run()
    {
        long lostAt = 0;
        string? lastError = null;
        Status?.Invoke("Waiting for iPad");
        while (!_stop.WaitOne(0))
        {
            Link? link = null;
            try { link = Connect(settings.Wifi); }
            catch (Exception e) when (e is IOException or SocketException or AggregateException) { Report(e.Message); }

            if (link != null)
            {
                try
                {
                    if (_display != null && (_display.Width != settings.Width || _display.Height != settings.Height || _gpu != settings.Gpu)) DropDisplay();
                    _display ??= new VirtualDisplay(settings.Width, settings.Height, _gpu = settings.Gpu);
                    using var s = _session = new Session(link, _display.Name, link.IsUsb ? settings.UsbMbps : settings.WifiMbps);
                    lastError = null;
                    Status?.Invoke(link.IsUsb ? "Connected by USB" : "Connected by Wi-Fi");
                    s.Run(() => !link.IsUsb && UsbReady());
                }
                catch (ObjectDisposedException) { } // closed on purpose while a send was in progress
                catch (Exception e) when (e is IOException or SocketException or SharpGenException) { Report(e.Message); }
                finally { _session = null; link.Dispose(); }
                lostAt = Environment.TickCount64;
                Status?.Invoke("Waiting for iPad");
            }
            // Keep the monitor briefly so switching cable to Wi-Fi does not shuffle the user's windows.
            if (_display != null && Environment.TickCount64 - lostAt > 10_000) DropDisplay();
            _wake.WaitOne(link != null ? 300 : 1500);
        }
        DropDisplay();

        void Report(string message)
        {
            if (message == lastError) return;
            Log.Info(lastError = message);
        }
    }

    void DropDisplay() { _display?.Dispose(); _display = null; }

    Link? Connect(bool wifi)
    {
        var direct = Environment.GetEnvironmentVariable("IPADDISPLAY_CONNECT"); // "usb:host:port" / "wifi:host:port", used by tests
        if (direct != null)
        {
            var p = direct.Split(':');
            var t = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try { t.Connect(p[1], int.Parse(p[2])); } catch (SocketException) { t.Dispose(); return null; }
            return Greet(t, p[0] == "usb");
        }
        if (UsbMux.TryConnect(Link.Port) is { } usb) return Greet(usb, true);
        if (wifi && settings.Devices.Count > 0 && Lan.TryConnect(settings) is { } lan) return Greet(lan, false);
        return null;
    }

    Link Greet(Socket s, bool usb)
    {
        var link = new Link(s, usb);
        try { link.Handshake(settings); return link; }
        catch { link.Dispose(); throw; }
    }

    static bool UsbReady()
    {
        // The probe is a bare connection the app sees open and close; it does not disturb the stream.
        try { using var s = UsbMux.TryConnect(Link.Port); return s != null; }
        catch (Exception e) when (e is IOException or SocketException) { return false; }
    }
}

/// One live connection: capture and encode on one thread, listen on another.
sealed class Session(Link link, string display, int mbps) : IDisposable
{
    const int MaxInFlight = 2; // one on the wire, one decoding; anything more is just added delay
    const double FrameMs = 1000.0 / 60;
    static readonly int[] RefineAfterMs = [50, 120, 250, 500];

    readonly AutoResetEvent _acked = new(false);
    readonly Dictionary<uint, long> _sentAt = [];
    volatile bool _closed, _wantKey;
    volatile TouchInjector? _touch;
    int _inFlight;
    uint _frame;
    readonly byte[] _head = new byte[12];

    // Rolling statistics for the log.
    int _nFrames; long _bytes; double _encodeMs, _rttMs, _decodeMs, _worstRtt; int _nAcks;

    public void Close() { _closed = true; link.Dispose(); }

    public void Run(Func<bool> betterLinkAvailable)
    {
        Log.Info($"iPad {link.PanelWidth}x{link.PanelHeight} connected over {(link.IsUsb ? "USB" : "Wi-Fi (encrypted)")}, {mbps} Mbit/s");
        var reader = new Thread(Listen) { IsBackground = true, Name = "listen", Priority = ThreadPriority.AboveNormal };
        reader.Start();
        var housekeeping = new Thread(() => Housekeep(betterLinkAvailable)) { IsBackground = true, Name = "housekeeping" };
        housekeeping.Start();
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
        try
        {
            int failures = 0;
            while (!_closed)
            {
                try { Stream(); failures = 0; }
                catch (SharpGenException e) when (!_closed)
                {
                    // Resolution change, lock screen, UAC prompt or GPU reset: rebuild and carry on.
                    if (failures++ == 0) Log.Info($"Capture interrupted, rebuilding ({e.ResultCode}).");
                    Thread.Sleep(Math.Min(1000, 100 * failures));
                }
            }
        }
        finally
        {
            Thread.CurrentThread.Priority = ThreadPriority.Normal;
            Close();
            reader.Join(3000);
            housekeeping.Join(3000);
        }
    }

    void Stream()
    {
        using var capture = new Capture(display);
        using var encoder = new Encoder(capture.Device, capture.AdapterLuid, capture.Width, capture.Height, mbps);
        using var touch = new TouchInjector(capture.Bounds);
        Log.Info($"Streaming {capture.Width}x{capture.Height} from {capture.AdapterName} with {encoder.Name}");
        _touch = touch;
        byte[]? sentSps = null, sentPps = null;
        bool dirty = false, haveImage = false;
        _wantKey = true;
        int refine = RefineAfterMs.Length;
        long lastChange = 0;
        var clock = Stopwatch.StartNew();
        double due = 0; // when the next frame may go, on `clock`
        try
        {
            while (!_closed)
            {
                bool full = Volatile.Read(ref _inFlight) >= MaxInFlight;
                // The iPad shows 60 frames a second; Windows can compose faster. A first change after
                // a pause still goes out at once.
                double early = due - clock.Elapsed.TotalMilliseconds;
                int wait;
                if (dirty && full) { _acked.WaitOne(4); wait = 0; }        // pick up newer pixels before encoding
                else if (dirty && early > 0) wait = (int)Math.Ceiling(early);
                else if (dirty || (_wantKey && haveImage)) wait = 0;
                else if (refine < RefineAfterMs.Length)
                    wait = (int)Math.Clamp(lastChange + RefineAfterMs[refine] - Environment.TickCount64, 0, 500);
                else wait = 500;

                if (capture.Wait(wait))
                {
                    dirty = haveImage = true;
                    refine = 0;
                    lastChange = Environment.TickCount64;
                }
                SendCursor(capture.Cursor);

                // After motion stops, spend a few more frames sharpening the still picture.
                bool sharpen = !dirty && refine < RefineAfterMs.Length && Environment.TickCount64 >= lastChange + RefineAfterMs[refine];
                if (!haveImage || !(dirty || sharpen || _wantKey) || Volatile.Read(ref _inFlight) >= MaxInFlight
                    || clock.Elapsed.TotalMilliseconds < due) continue;
                // Counting from the schedule, not from now, keeps jitter from lowering the average rate.
                due = Math.Max(due, clock.Elapsed.TotalMilliseconds - FrameMs) + FrameMs;
                if (sharpen) refine++;
                dirty = false;

                long t0 = Stopwatch.GetTimestamp();
                bool key = _wantKey;
                _wantKey = false;
                var data = encoder.Encode(capture.Convert(), key, out bool isKey);
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (data.Length == 0) continue;

                if (!ReferenceEquals(sentSps, encoder.Sps) || !ReferenceEquals(sentPps, encoder.Pps))
                {
                    (sentSps, sentPps) = (encoder.Sps, encoder.Pps);
                    link.Send(Msg.Codec, [
                        .. BitConverter.GetBytes((ushort)capture.Width), .. BitConverter.GetBytes((ushort)capture.Height),
                        .. BitConverter.GetBytes((ushort)sentSps.Length), .. BitConverter.GetBytes((ushort)sentPps.Length),
                        .. sentSps, .. sentPps]);
                }
                uint id = ++_frame;
                BinaryPrimitives.WriteUInt32LittleEndian(_head, id);
                _head[4] = (byte)(isKey ? 1 : 0);
                lock (_sentAt)
                {
                    _sentAt[id] = Stopwatch.GetTimestamp();
                    _nFrames++; _bytes += data.Length; _encodeMs += ms;
                }
                Interlocked.Increment(ref _inFlight);
                link.Send(Msg.Video, _head.AsSpan(0, 5), data);
            }
        }
        finally { _touch = null; }
    }

    void SendCursor(CursorState c)
    {
        if (c.Reshaped)
        {
            c.Reshaped = false;
            BinaryPrimitives.WriteUInt16LittleEndian(_head, (ushort)c.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(_head.AsSpan(2), (ushort)c.Height);
            link.Send(Msg.CursorShape, _head.AsSpan(0, 4), c.Pixels);
        }
        if (c.Moved)
        {
            c.Moved = false;
            BinaryPrimitives.WriteInt16LittleEndian(_head, (short)c.DrawX);
            BinaryPrimitives.WriteInt16LittleEndian(_head.AsSpan(2), (short)c.DrawY);
            _head[4] = (byte)(c.Visible ? 1 : 0);
            link.Send(Msg.CursorPos, _head.AsSpan(0, 5));
        }
    }

    void Listen()
    {
        try
        {
            while (!_closed)
            {
                var (type, body) = link.Receive();
                switch (type)
                {
                    case Msg.Ack when body.Length >= 8:
                        lock (_sentAt)
                            if (_sentAt.Remove(BinaryPrimitives.ReadUInt32LittleEndian(body), out long sent))
                            {
                                double rtt = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                                _nAcks++; _rttMs += rtt; _worstRtt = Math.Max(_worstRtt, rtt);
                                _decodeMs += BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4)) / 1000.0;
                                Interlocked.Decrement(ref _inFlight);
                            }
                        _acked.Set();
                        break;
                    case Msg.Touch: _touch?.Handle(body); break;
                    case Msg.KeyframeRequest: _wantKey = true; break;
                }
            }
        }
        catch (Exception e)
        {
            if (!_closed) Log.Info($"iPad disconnected: {e.Message}");
        }
        _closed = true;
        _acked.Set();
    }

    void Housekeep(Func<bool> betterLinkAvailable)
    {
        try
        {
            for (int tick = 1; !_closed; tick++)
            {
                Thread.Sleep(1000);
                if (_closed) return;
                link.Send(Msg.Ping, []);
                if (tick % 3 == 0 && betterLinkAvailable()) { Log.Info("USB cable available, switching to it."); Close(); return; }
                if (tick % 5 == 0) LogStats();
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { Close(); }
    }

    void LogStats()
    {
        lock (_sentAt)
        {
            if (_nFrames > 0 && _nAcks > 0)
                Log.Info($"{_nFrames / 5.0:0.0} fps, {_bytes * 8 / 5e6:0.0} Mbit/s, encode {_encodeMs / _nFrames:0.0} ms, " +
                         $"send+decode {_rttMs / _nAcks:0.0} ms (worst {_worstRtt:0}), iPad decode {_decodeMs / _nAcks:0.0} ms");
            _nFrames = _nAcks = 0; _bytes = 0; _encodeMs = _rttMs = _decodeMs = _worstRtt = 0;
        }
    }

    public void Dispose() => Close();
}
