using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Vortice.DXGI;

namespace IPadDisplay;

/// Creates and removes a real Windows monitor using the signed Parsec Virtual Display Driver.
/// The driver unplugs the monitor by itself if we stop pinging, so a crash cannot leave one behind.
sealed class VirtualDisplay : IDisposable
{
    const uint IoAdd = 0x0022e004, IoRemove = 0x0022a008, IoUpdate = 0x0022a00c, IoRenderAdapter = 0x0022a014;
    static readonly Guid AdapterInterface = new("00b41627-04c4-429e-a26e-0265cf50c8fa");
    const string RegistryPath = @"SOFTWARE\Parsec\vdd";

    readonly SafeFileHandle _device;
    readonly Thread _ping;
    readonly ManualResetEvent _stop = new(false);
    readonly int _index;

    /// GDI name such as \\.\DISPLAY5
    public string Name { get; }
    /// The size asked for, which can differ from the actual mode before setup has run.
    public int Width { get; }
    public int Height { get; }

    public VirtualDisplay(int width, int height, int hz, bool nvidia)
    {
        (Width, Height) = (width, height);
        LetLeftoversGo();
        _device = OpenDevice();
        HashSet<string> before;
        try
        {
            ChooseGpu(nvidia);
            before = Monitors().ToHashSet();
            _index = Io(IoAdd);
            if (_index is < 0 or > 15) throw new IOException("The virtual display driver has no free display.");
            Io(IoUpdate);
            Mark(true);
        }
        catch { _device.Dispose(); throw; }
        _ping = new Thread(() => { while (!_stop.WaitOne(100)) { try { Io(IoUpdate); } catch (IOException) { } } })
        { IsBackground = true, Name = "vdd-ping", Priority = ThreadPriority.AboveNormal };
        _ping.Start();
        try
        {
            Name = WaitForMonitor(before);
            SetMode(width, height, hz);
        }
        catch { Dispose(); throw; }
    }

    /// The GPU that draws the display also captures and encodes it. Both keep up at 60 frames a
    /// second, but NVIDIA's encoder falls asleep between frames and adds about 10 ms to the first one
    /// after a pause, which is what a tap or a keystroke produces. So Intel is the default.
    void ChooseGpu(bool nvidia)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            using (adapter)
            {
                var d = adapter.Description1;
                if (!d.Description.Contains(nvidia ? "NVIDIA" : "Intel")) continue;
                // Driver 0.45+ takes the adapter id at bytes 1 to 8. Older ones refuse; Windows then picks.
                Span<byte> arg = stackalloc byte[9];
                var luid = d.Luid;
                MemoryMarshal.Write(arg[1..], in luid);
                try { Io(IoRenderAdapter, arg); } catch (IOException e) { Log.Info($"Could not choose the GPU: {e.Message}"); }
                return;
            }
    }

    static string MarkPath => Path.Combine(Settings.Dir, "display-in-use");

    static void Mark(bool inUse)
    {
        try { if (inUse) File.WriteAllText(MarkPath, ""); else File.Delete(MarkPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// After a crash the driver drops our monitor once the pings stop. Starting again at once would
    /// resume the pings and keep that dead monitor on the desktop, so give it the time to go.
    static void LetLeftoversGo()
    {
        if (!File.Exists(MarkPath)) return;
        for (int i = 0; i < 30 && Monitors().Count > 0; i++) Thread.Sleep(100);
        Mark(false);
    }

    /// False once the driver has unplugged the monitor, which it does if the PC sleeps and the pings stop.
    public bool Attached => Monitors().Contains(Name);

    string WaitForMonitor(HashSet<string> before)
    {
        var clock = Stopwatch.StartNew();
        bool extended = false;
        while (clock.ElapsedMilliseconds < 8000)
        {
            var name = Monitors().FirstOrDefault(m => !before.Contains(m));
            if (name != null) return name;
            if (!extended && clock.ElapsedMilliseconds > 2500)
            {
                // Windows remembered "PC screen only" or "duplicate": ask it to extend instead.
                SetDisplayConfig(0, 0, 0, 0, 0x80 | 0x4);
                extended = true;
            }
            Thread.Sleep(50);
        }
        throw new IOException("Windows did not attach the virtual display.");
    }

    void SetMode(int width, int height, int hz)
    {
        var modes = Modes(Name);
        var pick = modes.Where(m => m.w == width && m.h == height).OrderBy(m => Math.Abs(m.hz - hz)).FirstOrDefault();
        if (pick.w == 0)
        {
            pick = modes.Where(m => m.w == 1920 && m.h == 1080).OrderBy(m => Math.Abs(m.hz - hz)).FirstOrDefault();
            Log.Info($"{width}x{height} is not available yet (run setup once); using 1920x1080.");
        }
        if (pick.w == 0) throw new IOException("The virtual display offers no usable mode.");
        var dm = NewDevMode();
        dm.dmFields = 0x80000 | 0x100000 | 0x400000; // width, height, frequency; leaves the user's arrangement alone
        dm.dmPelsWidth = pick.w; dm.dmPelsHeight = pick.h; dm.dmDisplayFrequency = pick.hz;
        int r = -1;
        // Windows refuses for a moment while it moves the display to another graphics chip.
        for (int attempt = 0; attempt < 20 && r != 0; attempt++)
        {
            if (attempt > 0) Thread.Sleep(150);
            r = ChangeDisplaySettingsExW(Name, ref dm, 0, 1 /* remember */, 0);
        }
        if (r != 0) throw new IOException($"Could not set {pick.w}x{pick.h} on the virtual display ({r}).");
        Log.Info($"Virtual display {Name} at {pick.w}x{pick.h} {pick.hz} Hz");
    }

    /// Where the display currently sits on the desktop, in physical pixels.
    public static Vortice.RawRect? Bounds(string name)
    {
        var dm = NewDevMode();
        return EnumDisplaySettingsExW(name, -1, ref dm, 0) && dm.dmPelsWidth > 0
            ? new(dm.dmPositionX, dm.dmPositionY, dm.dmPositionX + dm.dmPelsWidth, dm.dmPositionY + dm.dmPelsHeight) : null;
    }

    static List<(int w, int h, int hz)> Modes(string name)
    {
        var list = new List<(int, int, int)>();
        var dm = NewDevMode();
        for (int i = 0; EnumDisplaySettingsExW(name, i, ref dm, 0); i++)
            list.Add((dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency));
        return list;
    }

    /// Attached outputs whose monitor is a Parsec virtual one.
    static List<string> Monitors()
    {
        var list = new List<string>();
        var a = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        for (int i = 0; EnumDisplayDevicesW(null, i, ref a, 0); i++)
        {
            if ((a.StateFlags & 1) == 0) continue;
            var m = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            for (int j = 0; EnumDisplayDevicesW(a.DeviceName, j, ref m, 0); j++)
                if (m.DeviceID.Contains("PSCCDD", StringComparison.OrdinalIgnoreCase)) { list.Add(a.DeviceName); break; }
        }
        return list;
    }

    // ---- one-time setup -------------------------------------------------------------------

    static readonly (int w, int h)[] CustomModes = [(2048, 1536), (1024, 768)];

    public static bool CustomModesInstalled() => CustomModes.All(m => FindSlot(m.w, m.h) >= 0);

    static int FindSlot(int w, int h)
    {
        for (int i = 0; i < 5; i++)
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"{RegistryPath}\{i}");
            if (k?.GetValue("width") is int kw && k.GetValue("height") is int kh && kw == w && kh == h) return i;
        }
        return -1;
    }

    /// Needs administrator rights. Uses only free slots, so existing entries survive.
    public static void InstallCustomModes()
    {
        foreach (var (w, h) in CustomModes)
        {
            if (FindSlot(w, h) >= 0) continue;
            int slot = -1;
            for (int i = 0; i < 5 && slot < 0; i++)
            {
                using var k = Registry.LocalMachine.OpenSubKey($@"{RegistryPath}\{i}");
                if (k == null) slot = i;
            }
            if (slot < 0) throw new IOException($"All five custom Parsec resolutions are taken; free one under HKLM\\{RegistryPath}.");
            using var key = Registry.LocalMachine.CreateSubKey($@"{RegistryPath}\{slot}");
            key.SetValue("width", w, RegistryValueKind.DWord);
            key.SetValue("height", h, RegistryValueKind.DWord);
            key.SetValue("hz", 60, RegistryValueKind.DWord);
        }
    }

    /// Needs administrator rights.
    public static void RemoveCustomModes()
    {
        foreach (var (w, h) in CustomModes)
            if (FindSlot(w, h) is >= 0 and var slot) Registry.LocalMachine.DeleteSubKeyTree($@"{RegistryPath}\{slot}", false);
    }

    // ---- driver ---------------------------------------------------------------------------

    unsafe int Io(uint code, ReadOnlySpan<byte> arg = default)
    {
        byte* input = stackalloc byte[32];
        new Span<byte>(input, 32).Clear();
        arg.CopyTo(new Span<byte>(input, 32));
        int output = 0;
        using var done = new ManualResetEvent(false);
        var ov = new NativeOverlapped { EventHandle = done.SafeWaitHandle.DangerousGetHandle() };
        DeviceIoControl(_device, code, input, 32, &output, 4, null, &ov);
        if (!GetOverlappedResult(_device, &ov, out _, true))
            throw new IOException($"Virtual display driver call failed ({Marshal.GetLastWin32Error()}).");
        return output;
    }

    static unsafe SafeFileHandle OpenDevice()
    {
        var guid = AdapterInterface;
        if (CM_Get_Device_Interface_List_SizeW(out int len, ref guid, null, 0) == 0 && len > 1)
        {
            var buf = new char[len];
            if (CM_Get_Device_Interface_ListW(ref guid, null, buf, len, 0) == 0)
                foreach (var path in new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    var h = CreateFileW(path, 0xC0000000, 3, 0, 3, 0x80 | 0x20000000 | 0x40000000 | 0x80000000, 0);
                    if (!h.IsInvalid) return h;
                    h.Dispose();
                }
        }
        throw new IOException("Parsec Virtual Display Driver not found. Install it from https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe");
    }

    public void Dispose()
    {
        if (_stop.WaitOne(0)) return;
        _stop.Set();
        _ping.Join();
        // The driver expects the index big-endian.
        try { Io(IoRemove, [(byte)(_index >> 8), (byte)_index]); Io(IoUpdate); }
        catch (IOException e) { Log.Info(e.Message); }
        _device.Dispose();
        Mark(false);
    }

    static DEVMODE NewDevMode() => new() { dmSize = (short)Marshal.SizeOf<DEVMODE>() };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency,
            dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevicesW(string? dev, int i, ref DISPLAY_DEVICE d, int flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsExW(string dev, int i, ref DEVMODE m, int flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsExW(string dev, ref DEVMODE m, nint hwnd, int flags, nint param);
    [DllImport("user32")] static extern int SetDisplayConfig(int a, nint b, int c, nint d, int flags);
    [DllImport("cfgmgr32", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List_SizeW(out int len, ref Guid g, string? id, int flags);
    [DllImport("cfgmgr32", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_ListW(ref Guid g, string? id, [Out] char[] buf, int len, int flags);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFileW(string n, uint access, int share, nint sa, int disp, uint flags, nint t);
    [DllImport("kernel32", SetLastError = true)] static extern unsafe bool DeviceIoControl(SafeFileHandle h, uint code, void* i, int il, void* o, int ol, int* n, NativeOverlapped* ov);
    [DllImport("kernel32", SetLastError = true)] static extern unsafe bool GetOverlappedResult(SafeFileHandle h, NativeOverlapped* ov, out int n, bool wait);
}
