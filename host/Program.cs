using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using IPadDisplay;
using Microsoft.Win32;
using Vortice.MediaFoundation;

static class Program
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--setup")) return Setup();
        if (args.Contains("--console")) { AttachConsole(-1); Log.Console = true; }

        using var single = new Mutex(true, "iPadDisplay.single" + Environment.GetEnvironmentVariable("IPADDISPLAY_HOME")?.GetHashCode(StringComparison.Ordinal), out bool first);
        if (!first) return 1;
        var settings = Settings.Load();
        PreferGpu(settings.Gpu);
        MediaFactory.MFStartup().CheckError();
        // Windows 11 ignores timer precision and may slow the CPU for apps without a visible window.
        // Opt out of both, or short waits stretch from 2 ms to 15.
        int[] full = [1, 1 | 4, 0]; // version, which settings to control, all off
        if (!SetProcessInformation(-1, 4 /* power throttling */, full, 12)) Log.Info("Could not opt out of power throttling.");
        var service = new Service(settings);

        int seconds = Array.IndexOf(args, "--seconds") is >= 0 and var i ? int.Parse(args[i + 1]) : 0;
        if (seconds > 0) // unattended test run
        {
            service.Start();
            Thread.Sleep(seconds * 1000);
            service.Stop();
            return 0;
        }

        Application.EnableVisualStyles();
        using var tray = Tray(settings, service);
        service.Start();
        Application.Run();
        tray.Visible = false;
        service.Stop();
        return 0;
    }

    /// On laptops with two GPUs, NVIDIA's encoder refuses to start while no monitor is plugged into
    /// the NVIDIA chip, unless Windows runs the program on that chip. This is the per-app choice from
    /// Settings > Display > Graphics. Windows reads it once, at the first use of graphics.
    static void PreferGpu(string gpu)
    {
        using var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
        k.SetValue(Environment.ProcessPath!, gpu == "Intel" ? "GpuPreference=1;" : "GpuPreference=2;");
    }

    static NotifyIcon Tray(Settings settings, Service service)
    {
        var ui = new Control();
        ui.CreateControl();
        _ = ui.Handle;
        var status = new ToolStripMenuItem("Starting") { Enabled = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());

        var res = new ToolStripMenuItem("Resolution");
        foreach (var (w, h, label) in new[] { (2048, 1536, "2048 x 1536 (sharpest)"), (1024, 768, "1024 x 768 (lightest)"), (1920, 1080, "1920 x 1080") })
            res.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) =>
            {
                (settings.Width, settings.Height) = (w, h);
                settings.Save();
                service.Restart();
            }) { Tag = (w, h) });
        menu.Items.Add(res);

        var gpu = new ToolStripMenuItem("Graphics chip");
        foreach (var (id, label) in new[] { ("Auto", "Automatic (NVIDIA when plugged in)"), ("NVIDIA", "NVIDIA (fastest)"), ("Intel", "Intel (saves battery)") })
            gpu.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => { settings.Gpu = id; settings.Save(); service.Restart(); }) { Tag = id });
        menu.Items.Add(gpu);

        var wifi = new ToolStripMenuItem("Allow Wi-Fi") { CheckOnClick = true, Checked = settings.Wifi };
        wifi.CheckedChanged += (_, _) => { settings.Wifi = wifi.Checked; settings.Save(); service.Restart(); };
        menu.Items.Add(wifi);

        var login = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true };
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) login.Checked = k?.GetValue("iPadDisplay") != null;
        login.CheckedChanged += (_, _) =>
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (login.Checked) k.SetValue("iPadDisplay", $"\"{Environment.ProcessPath}\""); else k.DeleteValue("iPadDisplay", false);
        };
        menu.Items.Add(login);

        var setup = new ToolStripMenuItem("Enable native iPad resolution (admin)", null, (_, _) => Setup());
        menu.Items.Add(setup);
        menu.Items.Add("Open log", null, (_, _) => Process.Start(new ProcessStartInfo(Settings.LogPath) { UseShellExecute = true }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Application.Exit());
        menu.Opening += (_, _) =>
        {
            setup.Visible = !VirtualDisplay.CustomModesInstalled();
            foreach (ToolStripMenuItem m in gpu.DropDownItems) m.Checked = (string?)m.Tag == settings.Gpu;
            foreach (ToolStripMenuItem m in res.DropDownItems) m.Checked = m.Tag is (int w, int h) && w == settings.Width && h == settings.Height;
        };

        var icon = new NotifyIcon { Icon = SystemIcons.Application, Text = "iPad Display", ContextMenuStrip = menu, Visible = true };
        service.Status += s => ui.BeginInvoke(() => { status.Text = s; var tip = "iPad Display: " + s; icon.Text = tip.Length > 120 ? tip[..120] : tip; });
        return icon;
    }

    /// Adds the iPad's resolutions to the driver and restarts its device. Relaunches itself elevated.
    static int Setup()
    {
        if (!Environment.IsPrivilegedProcess)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--setup") { UseShellExecute = true, Verb = "runas" })!;
                p.WaitForExit();
                return p.ExitCode;
            }
            catch (Win32Exception) { return 1; } // UAC declined
        }
        try
        {
            VirtualDisplay.InstallCustomModes();
            // The driver reads its mode list only when its device starts.
            using var p = Process.Start(new ProcessStartInfo("pnputil.exe", "/restart-device /deviceid Root\\Parsec\\VDA") { UseShellExecute = false, CreateNoWindow = true })!;
            p.WaitForExit();
            MessageBox.Show(p.ExitCode == 0 ? "The iPad resolutions are installed." : "The iPad resolutions are installed. Restart Windows to activate them.", "iPad Display");
            return 0;
        }
        catch (Exception e) { MessageBox.Show(e.Message, "iPad Display setup"); return 1; }
    }

    [DllImport("kernel32")] static extern bool AttachConsole(int pid);
    [DllImport("kernel32")] static extern bool SetProcessInformation(nint process, int kind, int[] info, int size);
}
