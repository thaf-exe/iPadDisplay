// Fills one display with small text and a moving bar, and logs the touches it receives.
// TestWindow.exe <\\.\DISPLAYn> <log file> <seconds> [still | frames per second]
using System.Diagnostics;
if (args[0] == "display") return DisplayTool.Run(args[1], args[2], args[3..].Select(int.Parse).ToArray());
var form = new Probe(args[0], args[1], int.Parse(args[2]), args.Contains("still") || args.Contains("react"), args.Length > 3 && double.TryParse(args[3], out var fps) ? fps : 60);
// Near-invisible catchers on the other screens: a misplaced test tap must never reach a real window.
foreach (var other in Screen.AllScreens.Where(s => s.DeviceName != args[0])) new Probe(other, form).Show();
Application.Run(form);
return 0;

class Probe : Form
{
    readonly StreamWriter _log; readonly bool _still; readonly Stopwatch _t = Stopwatch.StartNew();
    public Probe(string display, string log, int seconds, bool still, double fps = 60)
    {
        _still = still;
        _log = new StreamWriter(log) { AutoFlush = true };
        var b = Screen.AllScreens.First(s => s.DeviceName == display).Bounds;
        _log.WriteLine($"bounds {b.X},{b.Y} {b.Width}x{b.Height}");
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; Bounds = b;
        DoubleBuffered = true; ShowInTaskbar = false; TopMost = true; BackColor = Color.White;
        var tick = new System.Windows.Forms.Timer { Interval = 15 };
        tick.Tick += (_, _) => { if (_t.Elapsed.TotalSeconds > seconds) Close(); };
        tick.Start();
        // Redraw at a true 60 per second; the forms timer is too coarse to measure frame rate with.
        if (!_still) Shown += (_, _) => new Thread(() =>
        {
            timeBeginPeriod(1);
            for (long n = 1; !IsDisposed; n++)
            {
                while (_t.Elapsed.TotalMilliseconds < n * 1000 / fps) Thread.Sleep(1);
                try { BeginInvoke(() => { Invalidate(_scroll ? ClientRectangle : new Rectangle(0, 0, Width, 200)); Update(); }); } catch (InvalidOperationException) { return; }
            }
        }) { IsBackground = true }.Start();
    }
    [System.Runtime.InteropServices.DllImport("winmm")] static extern int timeBeginPeriod(int ms);
    readonly string _name = "target";
    public Probe(Screen screen, Probe main)
    {
        _still = true; _log = main._log; _name = screen.DeviceName;
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; Bounds = screen.Bounds;
        ShowInTaskbar = false; TopMost = true; Opacity = 0.01;
        _log.WriteLine($"catcher {_name} {Bounds}");
    }
    protected override bool ShowWithoutActivation => true;
    protected override void OnPaint(PaintEventArgs e)
    {
        if (_name != "target") return;
        using var f = new Font("Consolas", 9);
        if (_scroll)
        {
            if (_page == null)
            {
                _page = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using var g = Graphics.FromImage(_page);
                g.Clear(Color.White);
                for (int y = 0, i = 0; y < Height; y += 16, i++)
                    g.DrawString(string.Concat(Enumerable.Repeat($"{i * 7919 % 1000:000} quick brown fox {i * 104729 % 9973} {{}}[]();: static void Main(string[] args) ", 4)), f, i % 3 == 0 ? Brushes.Firebrick : Brushes.Black, 10, y);
            }
            int off = (int)(_t.ElapsedMilliseconds / 3 % Height);
            e.Graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            e.Graphics.DrawImageUnscaled(_page, 0, -off);
            e.Graphics.DrawImageUnscaled(_page, 0, Height - off);
            return;
        }
        if (_seed > 0) { var rnd = new Random(_seed); for (int i = 0; i < 1600; i++) e.Graphics.FillRectangle(rnd.Next(2) == 0 ? Brushes.Black : Brushes.Gold, i % 80 * 10, i / 80 * 10, 10, 10); return; }
        int x = _still ? 300 : (int)(_t.ElapsedMilliseconds / 2 % Math.Max(1, Width - 100));
        e.Graphics.FillRectangle(Brushes.Crimson, x, 20, 100, 160);
        for (int y = 200, i = 0; y < Height; y += 16, i++)
            e.Graphics.DrawString($"{i:000} The quick brown fox jumps over the lazy dog 0123456789 {{}}[]();:'\" public static void Main(string[] args) il1|O0", f, i % 2 == 0 ? Brushes.Black : Brushes.RoyalBlue, 10, y);
    }
    int _seed;
    Bitmap? _page;
    readonly bool _scroll = Environment.GetCommandLineArgs().Contains("scroll");
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x246 && Environment.GetCommandLineArgs().Contains("react")) { _log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} T window"); _seed++; Invalidate(new Rectangle(0, 0, 800, 200)); Update(); _log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} T painted"); }
        if (m.Msg is 0x245 or 0x246 or 0x247)
        {
            long l = m.LParam.ToInt64();
            string k = m.Msg == 0x246 ? "down" : m.Msg == 0x247 ? "up" : "move";
            _log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {_name} {k} id={m.WParam.ToInt64() & 0xffff} x={(short)l - Left} y={(short)(l >> 16) - Top}");
        }
        base.WndProc(ref m);
    }
}

/// TestWindow.exe display <name> <move x y | mode w h | rotate 0..3 | detach>
static class DisplayTool
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 220, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    struct DM
    {
        [System.Runtime.InteropServices.FieldOffset(68)] public short size;
        [System.Runtime.InteropServices.FieldOffset(72)] public int fields;
        [System.Runtime.InteropServices.FieldOffset(76)] public int x;
        [System.Runtime.InteropServices.FieldOffset(80)] public int y;
        [System.Runtime.InteropServices.FieldOffset(84)] public int orientation;
        [System.Runtime.InteropServices.FieldOffset(172)] public int w;
        [System.Runtime.InteropServices.FieldOffset(176)] public int h;
    }
    [System.Runtime.InteropServices.DllImport("user32", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern bool EnumDisplaySettingsExW(string d, int i, ref DM m, int f);
    [System.Runtime.InteropServices.DllImport("user32", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int ChangeDisplaySettingsExW(string d, ref DM m, nint h, int f, nint p);

    public static int Run(string name, string what, int[] n)
    {
        var m = new DM { size = 220 };
        if (!EnumDisplaySettingsExW(name, -1, ref m, 0)) return 2;
        switch (what)
        {
            case "move": (m.x, m.y, m.fields) = (n[0], n[1], 0x20); break;
            case "mode": (m.w, m.h, m.fields) = (n[0], n[1], 0x180000); break;
            case "rotate":
                if ((m.orientation ^ n[0]) % 2 == 1) (m.w, m.h) = (m.h, m.w);
                (m.orientation, m.fields) = (n[0], 0x180080);
                break;
            case "detach": (m.w, m.h, m.x, m.y, m.fields) = (0, 0, 0, 0, 0x180020); break;
        }
        int r = ChangeDisplaySettingsExW(name, ref m, 0, 0, 0);
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "displaytool.txt"), $"{what} {string.Join(' ', n)} -> {r}");
        return r == 0 ? 0 : 1;
    }
}
