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
    /// Set when the preferred chip's encoder failed; flips again if the other one fails too.
    bool _useOther;
    volatile Session? _session;
    readonly CameraHub _cameras = new(settings);

    public event Action<string>? Status;

    public void Start() { _thread = new Thread(Run) { IsBackground = true, Name = "service" }; _thread.Start(); }

    /// Applies changed settings by reconnecting.
    public void Restart() { _useOther = false; _session?.Close(); _wake.Set(); }

    public void Stop() { _stop.Set(); _session?.Close(); _wake.Set(); _thread?.Join(8000); }

    void Run()
    {
        long lostAt = 0;
        string? lastError = null;
        int failures = 0;
        Status?.Invoke("Waiting for iPad");
        while (!_stop.WaitOne(0))
        {
            Link? link = null;
            long began = Environment.TickCount64;
            string? problem = null;
            try { link = Connect(settings.Wifi); }
            catch (Exception e) { Report(e.Message); }

            if (link != null)
            {
                try
                {
                    if (_display != null && (!_display.Attached || _display.Width != settings.Width || _display.Height != settings.Height || _gpu != settings.Gpu)) DropDisplay();
                    _display ??= new VirtualDisplay(settings.Width, settings.Height, settings.Hz, ((_gpu = settings.Gpu) == "NVIDIA") ^ _useOther);
                    using var s = _session = new Session(link, _display.Name, link.IsUsb ? settings.UsbMbps : settings.WifiMbps, settings.IpadDecoder, _cameras);
                    Status?.Invoke(link.IsUsb ? "Connected by USB" : "Connected by Wi-Fi");
                    s.Run(() => !link.IsUsb && UsbReady());
                }
                catch (ObjectDisposedException) { } // closed on purpose while a send was in progress
                catch (EncoderUnavailableException e)
                {
                    Report(problem = e.Message);
                    // Either chip can drive the display, so change over rather than fail.
                    _useOther = !_useOther;
                    Log.Info("Trying the other graphics chip.");
                    DropDisplay();
                }
                // Nothing that goes wrong with one connection may end the program; the loop tries again.
                catch (Exception e) { Report(e is IOException or SocketException or SharpGenException ? e.Message : e.ToString()); problem = e.Message; }
                finally { _session = null; link.Dispose(); }
                lostAt = Environment.TickCount64;
                // Retry quickly after a drop, but slow down if every attempt fails at once.
                failures = problem != null && lostAt - began < 10_000 ? failures + 1 : 0;
                if (failures == 0) lastError = null; // worth reporting again
                Status?.Invoke(failures > 1 ? "Problem: " + problem : "Waiting for iPad");
            }
            // Keep the monitor briefly so switching cable to Wi-Fi does not shuffle the user's windows.
            if (_display != null && Environment.TickCount64 - lostAt > 10_000) DropDisplay();
            if (link == null && Environment.TickCount64 - lostAt > 10_000) _cameras.Hide();
            _wake.WaitOne(link != null ? Math.Min(300 << Math.Min(failures, 5), 5000) : 1500);
        }
        DropDisplay();
        _cameras.Dispose();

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
        if (Environment.GetEnvironmentVariable("IPADDISPLAY_CONNECT") != null) return false; // tests choose their own link
        // The probe is a bare connection the app sees open and close; it does not disturb the stream.
        try { using var s = UsbMux.TryConnect(Link.Port); return s != null; }
        catch (Exception e) when (e is IOException or SocketException) { return false; }
    }
}

/// One live connection: capture and encode on one thread, listen on another.
sealed class Session(Link link, string display, int mbps, byte decoder, CameraHub cameras) : IDisposable
{
    const int MaxInFlight = 2; // one on the wire, one decoding; anything more is just added delay
    const double FrameMs = 1000.0 / 60;
    const int SharpEnough = 16 * 1024;
    static readonly int[] RefineAfterMs = [50, 120, 250, 500];

    readonly AutoResetEvent _acked = new(false);
    readonly Dictionary<uint, long> _sentAt = [];
    volatile bool _closed, _wantKey;
    volatile TouchInjector? _touch;
    CameraProbe? _camera;
    int _inFlight;
    volatile int _lastSize;
    int _biggest;
    uint _frame;
    readonly byte[] _head = new byte[12];
    readonly Stopwatch _sinceCursor = Stopwatch.StartNew();

    // Rolling statistics for the log.
    int _nFrames; long _bytes; double _encodeMs, _rttMs, _decodeMs, _worstRtt; int _nAcks;

    public void Close() { _closed = true; link.Dispose(); }

    public void Run(Func<bool> betterLinkAvailable)
    {
        Log.Info($"iPad {link.PanelWidth}x{link.PanelHeight} connected over {(link.IsUsb ? "USB" : "Wi-Fi (encrypted)")}, {mbps} Mbit/s");
        link.Send(Msg.Config, [decoder]);
        _camera = CameraProbe.FromEnvironment(link);
        if (_camera == null) cameras.Attach(link);
        _ = timeBeginPeriod(1); // precise timers cost power, so only while connected
        var reader = new Thread(Listen) { IsBackground = true, Name = "listen", Priority = ThreadPriority.AboveNormal };
        reader.Start();
        var housekeeping = new Thread(() => Housekeep(betterLinkAvailable)) { IsBackground = true, Name = "housekeeping" };
        housekeeping.Start();
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
        using var dots = new TouchDots();
        try
        {
            int failures = 0;
            long missingSince = 0;
            while (!_closed)
            {
                long began = Environment.TickCount64;
                try { Stream(); failures = 0; }
                catch (DisplayMissingException) when (!_closed)
                {
                    if (missingSince == 0 || began - missingSince > 10_000) missingSince = began;
                    if (Environment.TickCount64 - missingSince > 5000) throw;
                    Thread.Sleep(100);
                }
                catch (SharpGenException e) when (!_closed)
                {
                    // Resolution change, lock screen, UAC prompt or GPU reset: rebuild and carry on.
                    if (Environment.TickCount64 - began > 5000) failures = 0;
                    if (failures++ == 0) Log.Info($"Capture interrupted, rebuilding ({e.ResultCode}).");
                    Thread.Sleep(Math.Min(1000, 100 * failures));
                }
            }
        }
        finally
        {
            Thread.CurrentThread.Priority = ThreadPriority.Normal;
            _ = timeEndPeriod(1);
            cameras.Detach(link);
            Close();
            reader.Join(3000);
            housekeeping.Join(3000);
        }
    }

    void Stream()
    {
        using var capture = new Capture(display, link.PanelWidth, link.PanelHeight);
        using var encoder = new Encoder(capture.Device, capture.AdapterLuid, capture.EncodedWidth, capture.EncodedHeight, mbps);
        using var touch = new TouchInjector(display, capture.Bounds);
        string size = $"{capture.Width}x{capture.Height}";
        if (capture.EncodedWidth != capture.Width) size += $" (sent as {capture.EncodedWidth}x{capture.EncodedHeight})";
        Log.Info($"Streaming {size} from {capture.AdapterName} with {encoder.Name}");
        _touch = touch;
        bool dirty = false, haveImage = false;
        _wantKey = true;
        int refine = RefineAfterMs.Length;
        long lastChange = 0;
        // Encoding is awaited on its own thread so the pointer, and the next frame, never wait for it.
        using var sender = new Sender(this, link, encoder, capture.Width, capture.Height);
        var clock = Stopwatch.StartNew();
        double due = 0; // when the next frame may go, on `clock`
        try
        {
            while (!_closed)
            {
                sender.ThrowIfFailed();
                bool full = Volatile.Read(ref _inFlight) >= MaxInFlight;
                // The iPad shows 60 frames a second; Windows can compose faster. A first change after
                // a pause still goes out at once.
                double early = due - clock.Elapsed.TotalMilliseconds;
                int wait;
                // Waiting for a screen change holds a lock the encoder needs, so while a frame is being
                // encoded only peek. The pointer still gets through every couple of milliseconds.
                if (sender.Busy) { sender.Done.WaitOne(2); wait = 0; }
                else if (dirty && full) { _acked.WaitOne(4); wait = 0; }        // pick up newer pixels before encoding
                // Windows may compose 240 times a second; fetching pictures that cannot be sent is waste.
                else if (dirty && early > 1) { _acked.WaitOne((int)Math.Min(early, 6)); wait = 0; }
                else if (dirty && early > 0) wait = 1;
                else if (dirty || (_wantKey && haveImage)) wait = 0;
                else if (refine < RefineAfterMs.Length)
                    wait = (int)Math.Clamp(lastChange + RefineAfterMs[refine] - Environment.TickCount64, 0, 500);
                else wait = 500;
                if (capture.Cursor.Moved) wait = Math.Min(wait, 4); // held back below; do not leave it stale

                if (capture.Wait(wait))
                {
                    dirty = haveImage = true;
                    refine = 0;
                    lastChange = Environment.TickCount64;
                }
                SendCursor(capture.Cursor);

                // A small last frame means the picture is already sharp: more would only cost the iPad work.
                if (!dirty && !sender.Busy && _lastSize < SharpEnough) refine = RefineAfterMs.Length;
                // After motion stops, spend a few more frames sharpening the still picture.
                bool sharpen = !dirty && refine < RefineAfterMs.Length && Environment.TickCount64 >= lastChange + RefineAfterMs[refine];
                if (!haveImage || !(dirty || sharpen || _wantKey) || Volatile.Read(ref _inFlight) >= MaxInFlight
                    || clock.Elapsed.TotalMilliseconds < due) continue;
                // Counting from the schedule, not from now, keeps jitter from lowering the average rate.
                due = Math.Max(due, clock.Elapsed.TotalMilliseconds - FrameMs) + FrameMs;
                if (sharpen) refine++;
                dirty = false;

                bool key = _wantKey;
                _wantKey = false;
                Interlocked.Increment(ref _inFlight);
                sender.Submitted(Stopwatch.GetTimestamp());
                encoder.Submit(capture.Convert(), key);
                sender.Go();
            }
        }
        finally { _touch = null; }
    }

    sealed class Sender : IDisposable
    {
        readonly Session _s; readonly Link _link; readonly Encoder _encoder; readonly int _w, _h;
        readonly System.Collections.Concurrent.ConcurrentQueue<long> _started = new();
        readonly SemaphoreSlim _go = new(0);
        readonly Thread _thread;
        readonly byte[] _head = new byte[5];
        volatile bool _stop;
        volatile Exception? _error;

        public Sender(Session s, Link link, Encoder encoder, int w, int h)
        {
            (_s, _link, _encoder, _w, _h) = (s, link, encoder, w, h);
            _thread = new Thread(Run) { IsBackground = true, Name = "sender", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public readonly AutoResetEvent Done = new(false);
        public bool Busy => !_started.IsEmpty;
        public void Submitted(long at) => _started.Enqueue(at);
        public void Go() => _go.Release();
        public void ThrowIfFailed() { if (_error is { } e) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e); }

        void Run()
        {
            byte[]? sps = null, pps = null;
            try
            {
                while (true)
                {
                    _go.Wait();
                    if (_stop) return;
                    var data = _encoder.Take(out bool isKey);
                    _started.TryDequeue(out long t0);
                    Done.Set();
                    double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    if (data.Length == 0) { Interlocked.Decrement(ref _s._inFlight); continue; }
                    if (!ReferenceEquals(sps, _encoder.Sps) || !ReferenceEquals(pps, _encoder.Pps))
                    {
                        (sps, pps) = (_encoder.Sps, _encoder.Pps);
                        _link.Send(Msg.Codec, [
                            .. BitConverter.GetBytes((ushort)_w), .. BitConverter.GetBytes((ushort)_h),
                            .. BitConverter.GetBytes((ushort)sps.Length), .. BitConverter.GetBytes((ushort)pps.Length),
                            .. sps, .. pps]);
                    }
                    uint id = ++_s._frame;
                    BinaryPrimitives.WriteUInt32LittleEndian(_head, id);
                    _head[4] = (byte)(isKey ? 1 : 0);
                    _s._lastSize = data.Length;
                    lock (_s._sentAt)
                    {
                        _s._sentAt[id] = Stopwatch.GetTimestamp();
                        _s._nFrames++; _s._bytes += data.Length; _s._encodeMs += ms; _s._biggest = Math.Max(_s._biggest, data.Length);
                    }
                    _link.Send(Msg.Video, _head, data);
                }
            }
            catch (Exception e) { _error = e; _s._acked.Set(); }
        }

        public void Dispose()
        {
            _stop = true;
            _go.Release();
            _thread.Join(2500);
            // Frames that never left will never be acknowledged.
            Interlocked.Add(ref _s._inFlight, -_started.Count);
            _go.Dispose();
            Done.Dispose();
        }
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
        // Twice per iPad refresh is enough, and spares it a layer update for every mouse report.
        if (c.Moved && _sinceCursor.ElapsedMilliseconds >= 7)
        {
            _sinceCursor.Restart();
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
                    case Msg.CameraFormat or Msg.CameraFrame or Msg.CameraStatus: if (_camera != null) _camera.Handle(type, body); else cameras.Handle(type, body); break;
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
                // Connected but no longer showing frames: the picture would stay frozen for good.
                double oldest;
                lock (_sentAt) oldest = _sentAt.Count == 0 ? 0 : Stopwatch.GetElapsedTime(_sentAt.Values.Min()).TotalMilliseconds;
                if (oldest > 3000) { Log.Info("The iPad stopped showing frames; reconnecting."); Close(); return; }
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
                         $"send+decode {_rttMs / _nAcks:0.0} ms (worst {_worstRtt:0}), iPad decode {_decodeMs / _nAcks:0.0} ms, biggest frame {_biggest / 1024} KB");
            _nFrames = _nAcks = _biggest = 0; _bytes = 0; _encodeMs = _rttMs = _decodeMs = _worstRtt = 0;
        }
    }

    public void Dispose() { Close(); _acked.Dispose(); }

    [System.Runtime.InteropServices.DllImport("winmm")] static extern int timeBeginPeriod(int ms);
    [System.Runtime.InteropServices.DllImport("winmm")] static extern int timeEndPeriod(int ms);
}
