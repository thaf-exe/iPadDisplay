// Fills one display with small text and a moving bar, and logs the touches it receives.
// TestWindow.exe <\\.\DISPLAYn> <log file> <seconds> [still | frames per second]
using System.Diagnostics;
var form = new Probe(args[0], args[1], int.Parse(args[2]), args.Contains("still"), args.Length > 3 && double.TryParse(args[3], out var fps) ? fps : 60);
// Near-invisible catchers on the other screens: a misplaced test tap must never reach a real window.
foreach (var other in Screen.AllScreens.Where(s => s.DeviceName != args[0])) new Probe(other, form).Show();
Application.Run(form);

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
                try { BeginInvoke(() => { Invalidate(new Rectangle(0, 0, Width, 200)); Update(); }); } catch (InvalidOperationException) { return; }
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
        int x = _still ? 300 : (int)(_t.ElapsedMilliseconds / 2 % Math.Max(1, Width - 100));
        e.Graphics.FillRectangle(Brushes.Crimson, x, 20, 100, 160);
        for (int y = 200, i = 0; y < Height; y += 16, i++)
            e.Graphics.DrawString($"{i:000} The quick brown fox jumps over the lazy dog 0123456789 {{}}[]();:'\" public static void Main(string[] args) il1|O0", f, i % 2 == 0 ? Brushes.Black : Brushes.RoyalBlue, 10, y);
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg is 0x245 or 0x246 or 0x247)
        {
            long l = m.LParam.ToInt64();
            string k = m.Msg == 0x246 ? "down" : m.Msg == 0x247 ? "up" : "move";
            _log.WriteLine($"{_t.ElapsedMilliseconds} {_name} {k} id={m.WParam.ToInt64() & 0xffff} x={(short)l - Left} y={(short)(l >> 16) - Top}");
        }
        base.WndProc(ref m);
    }
}
