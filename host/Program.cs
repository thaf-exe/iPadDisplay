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
        if (args.Contains("--uninstall")) return Uninstall();
        if (args.Contains("--console")) { AttachConsole(-1); Log.Console = true; }

        using var single = new Mutex(true, "iPadDisplay.single" + Environment.GetEnvironmentVariable("IPADDISPLAY_HOME")?.GetHashCode(StringComparison.Ordinal), out bool first);
        if (!first && args.Contains("--restarted"))
            try { first = single.WaitOne(15_000); } catch (AbandonedMutexException) { first = true; }
        if (!first)
        {
            if (args.Length == 0) MessageBox.Show("iPad Display is already running. Look for it in the system tray.", "iPad Display");
            return 1;
        }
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
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
            var want = gpu == "NVIDIA" ? "GpuPreference=2;" : "GpuPreference=1;";
            if (k.GetValue(Environment.ProcessPath!) as string != want) k.SetValue(Environment.ProcessPath!, want);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { Log.Info($"Could not set the graphics preference: {e.Message}"); }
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
        foreach (var (id, label) in new[] { ("Auto", "Automatic (Intel)"), ("NVIDIA", "NVIDIA") })
            gpu.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) =>
            {
                if (settings.Gpu == id) return;
                settings.Gpu = id;
                settings.Save();
                // Windows fixes a program's graphics chip when it starts.
                Process.Start(Environment.ProcessPath!, "--restarted");
                Application.Exit();
            }) { Tag = id });
        menu.Items.Add(gpu);

        var wifi = new ToolStripMenuItem("Allow Wi-Fi") { CheckOnClick = true, Checked = settings.Wifi };
        wifi.CheckedChanged += (_, _) => { settings.Wifi = wifi.Checked; settings.Save(); service.Restart(); };
        menu.Items.Add(wifi);

        var cameras = new ToolStripMenuItem("iPad cameras") { CheckOnClick = true, Checked = settings.Cameras };
        cameras.CheckedChanged += (_, _) => { settings.Cameras = cameras.Checked; settings.Save(); service.Restart(); };
        menu.Items.Add(cameras);

        var mirror = new ToolStripMenuItem("Mirror front camera") { CheckOnClick = true, Checked = settings.MirrorFront };
        mirror.CheckedChanged += (_, _) => { settings.MirrorFront = mirror.Checked; settings.Save(); };
        menu.Items.Add(mirror);

        var login = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true };
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) login.Checked = k?.GetValue("iPadDisplay") != null;
        login.CheckedChanged += (_, _) =>
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (login.Checked) k.SetValue("iPadDisplay", $"\"{Environment.ProcessPath}\""); else k.DeleteValue("iPadDisplay", false);
        };
        menu.Items.Add(login);

        var setup = new ToolStripMenuItem("Install resolution and cameras (admin)", null, (_, _) => { if (Setup() == 0) service.Restart(); });
        menu.Items.Add(setup);
        menu.Items.Add("Open log", null, (_, _) => Process.Start(new ProcessStartInfo(Settings.LogPath) { UseShellExecute = true }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Application.Exit());
        menu.Opening += (_, _) =>
        {
            setup.Visible = !VirtualDisplay.CustomModesInstalled() || !CameraHub.Installed();
            foreach (ToolStripMenuItem m in gpu.DropDownItems) m.Checked = (string?)m.Tag == (settings.Gpu == "NVIDIA" ? "NVIDIA" : "Auto");
            foreach (ToolStripMenuItem m in res.DropDownItems) m.Checked = m.Tag is (int w, int h) && w == settings.Width && h == settings.Height;
        };

        var icon = new NotifyIcon { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application, Text = "iPad Display", ContextMenuStrip = menu, Visible = true };
        service.Status += s => ui.BeginInvoke(() => { status.Text = s; var tip = "iPad Display: " + s; icon.Text = tip.Length > 120 ? tip[..120] : tip; });
        return icon;
    }

    static int RunElevated(string argument)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, argument) { UseShellExecute = true, Verb = "runas" })!;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Win32Exception) { return 1; } // the user declined
    }

    /// Undoes everything setup and the tray menu wrote to Windows. Settings and the program's folder stay.
    static int Uninstall()
    {
        if (!Environment.IsPrivilegedProcess)
        {
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true)) run?.DeleteValue("iPadDisplay", false);
            using (var gpu = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", true)) gpu?.DeleteValue(Environment.ProcessPath!, false);
            return RunElevated("--uninstall");
        }
        try
        {
            CameraHub.Uninstall();
            VirtualDisplay.RemoveCustomModes();
            MessageBox.Show("iPad Display's cameras and resolutions were removed from Windows. You can now delete its folder.", "iPad Display");
            return 0;
        }
        catch (Exception e) { MessageBox.Show(e.Message, "iPad Display"); return 1; }
    }

    /// Installs the cameras and adds the iPad's resolutions to the display driver.
    static int Setup()
    {
        if (!Environment.IsPrivilegedProcess) return RunElevated("--setup");
        try
        {
            string done = CameraHub.Install() ? "The iPad cameras are installed." : "The camera component is not part of this build.";
            if (VirtualDisplay.CustomModesInstalled()) { MessageBox.Show(done, "iPad Display"); return 0; }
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
