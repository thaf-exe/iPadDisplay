using System.Runtime.InteropServices;

namespace IPadDisplay;

/// Real multi-touch through the Windows synthetic pointer API: taps, scrolling, pinch and
/// long-press all behave as on a touchscreen laptop.
sealed unsafe class TouchInjector : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct POINTER_INFO
    {
        public uint pointerType, pointerId, frameId, pointerFlags;
        public nint sourceDevice, hwndTarget;
        public int x, y, hx, hy, rx, ry, rhx, rhy;
        public uint dwTime, historyCount; public int inputData; public uint keyStates;
        public ulong performanceCount; public int buttonChange;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO p;
        public uint touchFlags, touchMask;
        public int l, t, r, b, rl, rt, rr, rb;
        public uint orientation, pressure;
    }
    [StructLayout(LayoutKind.Explicit, Size = 152)]
    struct POINTER_TYPE_INFO { [FieldOffset(0)] public uint type; [FieldOffset(8)] public POINTER_TOUCH_INFO touch; }

    const uint InRange = 2, InContact = 4, Down = 0x10000, Update = 0x20000, Up = 0x40000;
    const int Max = 10;
    static readonly bool Trace = Environment.GetEnvironmentVariable("IPADDISPLAY_TRACE") != null;

    readonly nint _device;
    readonly Vortice.RawRect _bounds;
    readonly Dictionary<byte, (int x, int y)> _down = [];
    readonly System.Threading.Timer _hold;
    bool _warned;

    public TouchInjector(Vortice.RawRect bounds)
    {
        _bounds = bounds;
        _device = CreateSyntheticPointerDevice(2, Max, 1);
        if (_device == 0) Log.Info($"Touch is unavailable ({Marshal.GetLastWin32Error()}).");
        // Windows drops a contact that is silent for ~100 ms, but a still finger sends nothing.
        _hold = new(_ => { lock (_down) if (_down.Count > 0) Inject([]); }, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// Payload: count, then per finger {id, phase (0 down, 1 move, 2 up), x, y as 0..65535 of the display}.
    public void Handle(ReadOnlySpan<byte> msg)
    {
        if (_device == 0 || msg.Length < 1) return;
        lock (_down)
        {
            int n = Math.Min(msg[0], (msg.Length - 1) / 6);
            var flags = new Dictionary<byte, uint>();
            for (int i = 0; i < n; i++)
            {
                var m = msg.Slice(1 + i * 6, 6);
                byte id = m[0];
                if (id >= Max) continue;
                int x = _bounds.Left + (int)((long)BitConverter.ToUInt16(m[2..]) * (_bounds.Right - _bounds.Left - 1) / 65535);
                int y = _bounds.Top + (int)((long)BitConverter.ToUInt16(m[4..]) * (_bounds.Bottom - _bounds.Top - 1) / 65535);
                bool known = _down.ContainsKey(id);
                switch (m[1])
                {
                    case 0: flags[id] = known ? Update | InRange | InContact : Down | InRange | InContact; break;
                    case 1 when known: flags[id] = Update | InRange | InContact; break;
                    // Lift where the finger last was: a moving "up" is rejected by Windows.
                    case 2 when known: flags[id] = Up; (x, y) = _down[id]; break;
                    default: continue;
                }
                _down[id] = (x, y);
            }
            if (flags.Count > 0) Inject(flags);
            foreach (var (id, f) in flags) if (f == Up) _down.Remove(id);
            int period = _down.Count > 0 ? 40 : Timeout.Infinite;
            _hold.Change(period, period);
        }
    }

    void Inject(Dictionary<byte, uint> flags)
    {
        // Every frame must describe every finger that is down.
        var list = stackalloc POINTER_TYPE_INFO[Max];
        int n = 0;
        // Injected coordinates count from the corner of the whole desktop, which is not (0,0)
        // whenever a monitor sits left of or above the main one.
        int ox = GetSystemMetrics(76), oy = GetSystemMetrics(77);
        foreach (var (id, pos) in _down)
        {
            int x = pos.x - ox, y = pos.y - oy;
            ref var e = ref list[n++];
            e = default;
            e.type = 2;
            e.touch.p.pointerType = 2;
            e.touch.p.pointerId = id;
            e.touch.p.pointerFlags = flags.TryGetValue(id, out var f) ? f : Update | InRange | InContact;
            e.touch.p.x = x; e.touch.p.y = y;
            e.touch.touchMask = 1 | 4; // contact area, pressure
            e.touch.l = x - 4; e.touch.r = x + 4; e.touch.t = y - 4; e.touch.b = y + 4;
            e.touch.pressure = 512;
        }
        bool ok = InjectSyntheticPointerInput(_device, list, (uint)n);
        if (Trace) Log.Info($"touch n={n} flags={list[0].touch.p.pointerFlags:x} at {list[0].touch.p.x},{list[0].touch.p.y} ok={ok} err={(ok ? 0 : Marshal.GetLastWin32Error())}");
        if (!ok && !_warned)
        {
            _warned = true;
            Log.Info($"Touch injection was refused ({Marshal.GetLastWin32Error()}).");
        }
    }

    public void Dispose()
    {
        lock (_down)
        {
            _hold.Dispose();
            if (_down.Count > 0) Inject(_down.Keys.ToDictionary(k => k, _ => Up)); // never leave a finger stuck down
            _down.Clear();
        }
        if (_device != 0) DestroySyntheticPointerDevice(_device);
    }

    [DllImport("user32")] static extern int GetSystemMetrics(int i);
    [DllImport("user32", SetLastError = true)] static extern nint CreateSyntheticPointerDevice(int type, uint max, int feedback);
    [DllImport("user32", SetLastError = true)] static extern bool InjectSyntheticPointerInput(nint dev, POINTER_TYPE_INFO* info, uint count);
    [DllImport("user32")] static extern void DestroySyntheticPointerDevice(nint dev);
}
