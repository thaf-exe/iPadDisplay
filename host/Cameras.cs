using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace IPadDisplay;

/// Offers the iPad's cameras to Windows apps. The iPad's camera runs only while an app has one open:
/// Windows then loads our component (camera/camera.cpp), which connects to a pipe served here.
sealed class CameraHub : IDisposable
{
    static readonly string[] Names = ["iPad Front", "iPad Back"];
    static readonly string[] Ids = ["{A1E2D7B4-6C1F-4B52-9E0B-3D5A7C90F001}", "{A1E2D7B4-6C1F-4B52-9E0B-3D5A7C90F002}"];

    // Tests use their own channel and stay out of Windows' camera list, so they can never reach the
    // camera of a copy that is in real use.
    static readonly bool Testing = Environment.GetEnvironmentVariable("IPADDISPLAY_HOME") != null;
    static readonly string PipeName = Testing ? "iPadDisplay.tester" : "iPadDisplay.camera";

    readonly Settings _settings;
    readonly object _lock = new();
    readonly List<Client> _clients = [];
    readonly BlockingCollection<(Msg, byte[])> _incoming = new(16);
    readonly CancellationTokenSource _stop = new();
    readonly List<nint> _cameras = [];
    readonly System.Threading.Timer _off;
    Link? _link;
    (int camera, int w, int h) _asked;
    bool _started, _lostSync;

    public CameraHub(Settings settings)
    {
        _settings = settings;
        _off = new(_ => { lock (_lock) if (_clients.Count == 0) Ask(default); });
    }

    // ---- connection to the iPad ---------------------------------------------------------------

    public void Attach(Link link)
    {
        if (!_settings.Cameras) { Hide(); return; }
        bool first;
        lock (_lock)
        {
            _link = link;
            _asked = default;
            Choose(); // an app may have kept the camera open across a reconnect
            first = !_started;
            _started = true;
        }
        Background("camera-list", Show); // takes a moment, and the display should not wait for it
        if (!first) return;
        for (int i = 1; i <= 2; i++) { int camera = i; Background($"camera-pipe-{i}", () => Serve(camera)); }
        Background("camera-decode", Decode);
    }

    public void Detach(Link link) { lock (_lock) if (_link == link) _link = null; }

    static void Background(string name, ThreadStart run) => new Thread(run) { IsBackground = true, Name = name }.Start();

    /// Listener thread, which also carries touch: only hand over.
    public void Handle(Msg type, byte[] body)
    {
        if (type == Msg.CameraStatus && body.Length >= 2)
        {
            if (body[1] > 1) Log.Info(body[1] == 2
                ? "The iPad refused camera access. Allow it on the iPad: Settings > Privacy > Camera > PC Display."
                : "The iPad's camera could not start.");
            return;
        }
        if (!_incoming.TryAdd((type, body))) _lostSync = true; // decoding fell behind; resume at a key frame
    }

    // ---- apps ---------------------------------------------------------------------------------

    /// One app's connection, which wants one camera at one size.
    sealed class Client(NamedPipeServerStream pipe, int camera, int w, int h)
    {
        public readonly NamedPipeServerStream Pipe = pipe;
        public readonly int Camera = camera, W = w, H = h;
        public readonly byte[] Buffer = new byte[16 + w * h * 3 / 2];
        public Task Writing = Task.CompletedTask;
    }

    /// Only this user and Windows' camera service may connect: these are pictures of a room.
    static PipeSecurity Access()
    {
        var s = new PipeSecurity();
        s.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        s.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return s;
    }

    void Serve(int camera)
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create($"{PipeName}.{camera}", PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 4 << 20, Access());
                pipe.WaitForConnectionAsync(_stop.Token).GetAwaiter().GetResult();
                var want = new byte[8];
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    limit.CancelAfter(2000);
                    pipe.ReadExactlyAsync(want, limit.Token).AsTask().GetAwaiter().GetResult();
                }
                int w = BitConverter.ToInt32(want), h = BitConverter.ToInt32(want, 4);
                if ((w, h) is not ((1280, 720) or (1920, 1080))) throw new IOException("Unexpected picture size.");
                var client = new Client(pipe, camera, w, h);
                pipe = null;
                lock (_lock) { _clients.Add(client); Choose(); }
                Log.Info($"{Names[camera - 1]} opened at {w}x{h}");
                _ = Watch(client);
            }
            catch (OperationCanceledException) { pipe?.Dispose(); }
            catch (IOException e) { pipe?.Dispose(); Log.Info($"Camera pipe: {e.Message}"); _stop.Token.WaitHandle.WaitOne(500); }
        }
    }

    /// The component never sends anything more, so the read ends exactly when the app lets go.
    async Task Watch(Client c)
    {
        try { _ = await c.Pipe.ReadAsync(new byte[1], _stop.Token); } catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        Remove(c);
    }

    void Remove(Client c)
    {
        lock (_lock)
        {
            if (!_clients.Remove(c)) return;
            Choose();
        }
        c.Pipe.Dispose();
        Log.Info($"{Names[c.Camera - 1]} closed");
    }

    /// The iPad runs one camera at a time, so the app that opened one last decides.
    void Choose()
    {
        if (_clients.Count > 0) Ask((_clients[^1].Camera, _clients[^1].W, _clients[^1].H));
        else _off.Change(700, Timeout.Infinite); // apps often close and reopen while starting up
    }

    void Ask((int camera, int w, int h) want)
    {
        if (want == _asked || _link is not { } link) return;
        _asked = want;
        if (want.camera == 0) _incoming.TryAdd((Msg.Camera, [])); // lets the decoder go
        var m = new byte[10];
        m[0] = (byte)want.camera;
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1), (ushort)want.w);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(3), (ushort)want.h);
        m[5] = 30;
        int mbps = want.h > 720 ? _settings.CameraMbps * 3 / 2 : _settings.CameraMbps;
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(6), (uint)mbps * 1_000_000);
        try { link.Send(Msg.Camera, m); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    // ---- pictures -----------------------------------------------------------------------------

    void Decode()
    {
        CameraDecoder? decoder = null;
        byte[] sets = [];
        int camera = 0;
        bool waitForKey = true;
        try
        {
            foreach (var (type, body) in _incoming.GetConsumingEnumerable(_stop.Token))
                try
                {
                    if (type == Msg.Camera) { decoder?.Dispose(); decoder = null; waitForKey = true; continue; }
                    if (type == Msg.CameraFormat && body.Length >= 9)
                    {
                        int w = BitConverter.ToUInt16(body, 1), h = BitConverter.ToUInt16(body, 3);
                        int sps = BitConverter.ToUInt16(body, 5), pps = BitConverter.ToUInt16(body, 7);
                        if (body.Length < 9 + sps + pps) continue;
                        camera = body[0];
                        byte[] start = [0, 0, 0, 1];
                        sets = [.. start, .. body.AsSpan(9, sps), .. start, .. body.AsSpan(9 + sps, pps)];
                        if (decoder == null || decoder.Width != w || decoder.Height != h)
                        {
                            decoder?.Dispose();
                            decoder = new CameraDecoder(w, h, (p, stride, rows) => Deliver(camera, w, h, p, stride, rows));
                        }
                        continue;
                    }
                    if (type != Msg.CameraFrame || body.Length < 10 || decoder == null) continue;
                    bool key = body[0] != 0;
                    if (_lostSync) { _lostSync = false; waitForKey = true; lock (_lock) try { _link?.Send(Msg.CameraKeyframe, []); } catch (IOException) { } catch (ObjectDisposedException) { } }
                    if (waitForKey && !key) continue;
                    waitForKey = false;
                    // Lengths become start codes in place: both are four bytes.
                    for (int at = 5; at + 4 <= body.Length;)
                    {
                        int n = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(at));
                        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(at), 1);
                        if (n <= 0 || n > body.Length - at - 4) break;
                        at += 4 + n;
                    }
                    decoder.Decode(key ? sets : [], body.AsSpan(5));
                }
                catch (SharpGenException e)
                {
                    Log.Info($"Camera decoding restarted: {e.Message}");
                    decoder?.Dispose();
                    decoder = null; // the next key frame brings the format again
                    _lostSync = true;
                    lock (_lock) try { _link?.Send(Msg.CameraKeyframe, []); } catch (IOException) { } catch (ObjectDisposedException) { }
                }
        }
        catch (OperationCanceledException) { }
        decoder?.Dispose();
    }

    unsafe void Deliver(int camera, int w, int h, nint picture, int stride, int rows)
    {
        lock (_lock)
            foreach (var c in _clients)
            {
                // An app that is still busy with the last picture simply misses this one.
                if (c.Camera != camera || c.W != w || c.H != h || !c.Writing.IsCompleted) continue;
                var b = c.Buffer.AsSpan();
                BinaryPrimitives.WriteUInt32LittleEndian(b, 0x43445049);
                BinaryPrimitives.WriteInt32LittleEndian(b[4..], w);
                BinaryPrimitives.WriteInt32LittleEndian(b[8..], h);
                BinaryPrimitives.WriteInt32LittleEndian(b[12..], w * h * 3 / 2);
                bool mirror = camera == 1 && _settings.MirrorFront;
                for (int y = 0; y < h * 3 / 2; y++)
                {
                    var row = b.Slice(16 + y * w, w);
                    new ReadOnlySpan<byte>((void*)(picture + (nint)stride * (y < h ? y : y - h + rows)), w).CopyTo(row);
                    if (!mirror) continue;
                    if (y < h) row.Reverse();
                    else MemoryMarshal.Cast<byte, ushort>(row).Reverse(); // colour comes in pairs that stay together
                }
                c.Writing = Write(c);
            }
    }

    static async Task Write(Client c)
    {
        try { await c.Pipe.WriteAsync(c.Buffer).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { } // Watch notices
    }

    // ---- Windows' list of cameras ---------------------------------------------------------------

    static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "iPad Display");
    static string Bundled => Path.Combine(AppContext.BaseDirectory, "iPadCamera.dll");
    static string Key(int i) => $@"SOFTWARE\Classes\CLSID\{Ids[i]}";

    public static bool Installed()
    {
        for (int i = 0; i < 2; i++)
        {
            using var k = Registry.LocalMachine.OpenSubKey(Key(i) + @"\InprocServer32");
            if (k?.GetValue(null) is not string path || !File.Exists(path)) return false;
            if (File.Exists(Bundled) && !File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(Bundled))) return false; // outdated
        }
        return true;
    }

    /// Needs administrator rights. The component is loaded by a system service, so it must live where
    /// ordinary programs cannot replace it.
    public static bool Install()
    {
        if (!File.Exists(Bundled)) return false;
        Directory.CreateDirectory(InstallDir);
        var to = Path.Combine(InstallDir, "iPadCamera.dll");
        foreach (var old in Directory.GetFiles(InstallDir, "*.old")) try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (File.Exists(to)) File.Move(to, $"{to}.{DateTime.Now.Ticks}.old"); // works even while it is loaded
        File.Copy(Bundled, to);
        for (int i = 0; i < 2; i++)
        {
            using var c = Registry.LocalMachine.CreateSubKey(Key(i));
            c.SetValue(null, Names[i]);
            using var k = c.CreateSubKey("InprocServer32");
            k.SetValue(null, to);
            k.SetValue("ThreadingModel", "Both");
        }
        return true;
    }

    /// Needs administrator rights.
    public static void Uninstall()
    {
        for (int i = 0; i < 2; i++) Registry.LocalMachine.DeleteSubKeyTree(Key(i), false);
        if (!Directory.Exists(InstallDir)) return;
        try { Directory.Delete(InstallDir, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Windows' camera service may hold the file; it goes at the next restart.
            foreach (var f in Directory.GetFiles(InstallDir)) MoveFileExW(f, null, 4);
            MoveFileExW(InstallDir, null, 4);
        }
    }

    /// Lists the cameras while the iPad is connected.
    unsafe void Show()
    {
        if (Testing) return;
        if (!Installed()) { Log.Info("The iPad cameras are not installed or out of date; choose \"Install resolution and cameras\" in the tray menu."); return; }
        lock (_cameras)
        {
            if (_cameras.Count > 0 || _stop.IsCancellationRequested) return;
            for (int i = 0; i < 2; i++)
            {
                int hr = MFCreateVirtualCamera(0, 0, 0, Names[i], Ids[i], 0, 0, out nint camera);
                if (hr >= 0)
                {
                    hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)camera)[36])(camera, 0); // IMFVirtualCamera::Start
                    if (hr >= 0) { _cameras.Add(camera); continue; }
                    Marshal.Release(camera);
                }
                Log.Info($"Windows did not accept the camera {Names[i]} (0x{hr:x8}).");
            }
            if (_cameras.Count > 0) Log.Info("The iPad cameras are available to Windows apps.");
        }
    }

    public unsafe void Hide()
    {
        lock (_cameras)
        {
            foreach (var camera in _cameras)
            {
                ((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)camera)[38])(camera); // Remove
                Marshal.Release(camera);
            }
            if (_cameras.Count > 0) Log.Info("The iPad cameras were removed from Windows.");
            _cameras.Clear();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        Hide();
        lock (_lock) { foreach (var c in _clients) c.Pipe.Dispose(); _clients.Clear(); }
        _off.Dispose();
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool MoveFileExW(string from, string? to, int flags);
    [DllImport("mfsensorgroup", CharSet = CharSet.Unicode)]
    static extern int MFCreateVirtualCamera(int type, int lifetime, int access, string name, string sourceId, nint categories, uint count, out nint camera);
}

/// Windows' own H.264 decoder in low-latency mode, on the CPU: at 30 small frames a second that is
/// cheaper than a round trip through a graphics chip.
sealed unsafe class CameraDecoder : IDisposable
{
    readonly IMFTransform _mft;
    readonly Action<nint, int, int> _picture;
    IMFSample? _sample;
    IMFMediaBuffer? _buffer;
    int _stride, _rows;
    long _time;

    public int Width { get; }
    public int Height { get; }

    public CameraDecoder(int width, int height, Action<nint, int, int> picture)
    {
        (Width, Height, _picture) = (width, height, picture);
        var clsid = new Guid("62ce7e72-4c71-4d20-b15d-452831a87d9d");
        var iid = typeof(IMFTransform).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(ref clsid, 0, 1, ref iid, out nint p));
        _mft = new IMFTransform(p);
        using (var a = _mft.Attributes) a.Set(new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee"), 1u); // low latency
        using var t = MediaFactory.MFCreateMediaType();
        t.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        t.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
        t.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)width << 32) | (uint)height);
        _mft.SetInputType(0, t, 0);
        ChooseOutput();
        _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
    }

    void ChooseOutput()
    {
        for (int i = 0; ; i++)
        {
            using var t = _mft.GetOutputAvailableType(0, i); // throws when the list ends
            if (t.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12) continue;
            _mft.SetOutputType(0, t, 0);
            ulong size = t.GetUInt64(MediaTypeAttributeKeys.FrameSize);
            // Pictures are padded to whole 16-pixel blocks: 1080 lines arrive as 1088.
            (_stride, _rows) = ((int)(size >> 32), (int)(uint)size);
            break;
        }
        _buffer?.Dispose(); _sample?.Dispose();
        _buffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(_mft.GetOutputStreamInfo(0).Size, _stride * _rows * 3 / 2));
        _sample = MediaFactory.MFCreateSample();
        _sample.AddBuffer(_buffer);
    }

    public void Decode(ReadOnlySpan<byte> sets, ReadOnlySpan<byte> frame)
    {
        using (var b = MediaFactory.MFCreateMemoryBuffer(sets.Length + frame.Length))
        using (var s = MediaFactory.MFCreateSample())
        {
            b.Lock(out nint p, out _, out _);
            sets.CopyTo(new Span<byte>((void*)p, sets.Length));
            frame.CopyTo(new Span<byte>((void*)(p + sets.Length), frame.Length));
            b.Unlock();
            b.CurrentLength = sets.Length + frame.Length;
            s.AddBuffer(b);
            s.SampleTime = _time += 333_333;
            _mft.ProcessInput(0, s, 0);
        }
        while (true)
        {
            _buffer!.CurrentLength = 0;
            var data = new OutputDataBuffer { StreamID = 0, Sample = _sample };
            var r = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref data, out _);
            data.Events?.Dispose();
            if (r.Code == unchecked((int)0xC00D6D72)) return;                       // wants the next frame
            if (r.Code == unchecked((int)0xC00D6D61)) { ChooseOutput(); continue; } // now knows the real size
            r.CheckError();
            _buffer.Lock(out nint p, out _, out int length);
            try { if (length >= _stride * _rows * 3 / 2 && _stride >= Width && _rows >= Height) _picture(p, _stride, _rows); }
            finally { _buffer.Unlock(); }
        }
    }

    public void Dispose() { _buffer?.Dispose(); _sample?.Dispose(); _mft.Dispose(); }

    [DllImport("ole32")] static extern int CoCreateInstance(ref Guid clsid, nint outer, int context, ref Guid iid, out nint obj);
}
