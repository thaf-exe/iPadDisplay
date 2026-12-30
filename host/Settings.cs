using System.Security.Cryptography;
using System.Text.Json;

namespace IPadDisplay;

sealed class Settings
{
    public byte[] HostId { get; set; } = RandomNumberGenerator.GetBytes(16);
    /// iPad id (hex) -> Wi-Fi key, encrypted for this Windows user.
    public Dictionary<string, byte[]> Devices { get; set; } = [];
    public int Width { get; set; } = 2048;
    public int Height { get; set; } = 1536;
    /// Refresh rate of the virtual display. The iPad still gets at most 60 frames a second.
    public int Hz { get; set; } = 60;
    /// Auto (Intel first), NVIDIA or Intel
    public string Gpu { get; set; } = "Auto";
    /// How the iPad drives its decoder; see PROTOCOL.md.
    public byte IpadDecoder { get; set; }
    public int UsbMbps { get; set; } = 60;
    public int WifiMbps { get; set; } = 25;
    /// Offer the iPad's cameras to Windows apps, once installed.
    public bool Cameras { get; set; } = true;
    /// Show the front camera like a mirror. Apps then see, and send, the flipped picture.
    public bool MirrorFront { get; set; } = true;
    public int CameraMbps { get; set; } = 6;
    public bool Wifi { get; set; } = true;
    public string? LastIp { get; set; }

    public static string Dir => Environment.GetEnvironmentVariable("IPADDISPLAY_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPadDisplay");
    static string FilePath => Path.Combine(Dir, "settings.json");
    public static string LogPath => Path.Combine(Dir, "log.txt");

    public static Settings Load()
    {
        Directory.CreateDirectory(Dir);
        try
        {
            if (File.Exists(FilePath))
                return (JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new()).Repair();
        }
        catch (JsonException) { File.Copy(FilePath, FilePath + ".bad", true); }
        var s = new Settings();
        s.Save();
        return s;
    }

    /// The file is meant to be edited by hand, so nothing in it may stop the program.
    Settings Repair()
    {
        if (HostId is not { Length: 16 }) HostId = RandomNumberGenerator.GetBytes(16);
        Devices ??= [];
        if (Width is < 640 or > 3840 || Height is < 480 or > 2400) (Width, Height) = (2048, 1536);
        if (Hz is < 24 or > 240) Hz = 60;
        if (Gpu is not ("Auto" or "NVIDIA" or "Intel")) Gpu = "Auto";
        if (IpadDecoder > 4) IpadDecoder = 0;
        CameraMbps = Math.Clamp(CameraMbps, 1, 20);
        UsbMbps = Math.Clamp(UsbMbps, 2, 150);
        WifiMbps = Math.Clamp(WifiMbps, 2, 150);
        return this;
    }

    public void Save()
    {
        lock (this)
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, true);
        }
    }

    public byte[]? GetKey(byte[] device)
    {
        lock (this)
            if (!Devices.TryGetValue(Convert.ToHexString(device), out var blob)) return null;
            else try { return ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser); }
                 catch (CryptographicException) { return null; }
    }

    public void SetKey(byte[] device, byte[] key)
    {
        lock (this) Devices[Convert.ToHexString(device)] = ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser);
        Save();
    }
}

static class Log
{
    static readonly object Gate = new();
    static StreamWriter? _file;
    public static bool Console;

    public static void Info(string text)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {text}";
        lock (Gate)
        {
            try
            {
                _file ??= new StreamWriter(new FileStream(Settings.LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                if (_file.BaseStream.Length > 4 << 20) _file.BaseStream.SetLength(0); // days of statistics; keep the recent ones
                _file.WriteLine(line);
            }
            catch (IOException) { } // a full disk or a second copy must not stop the display
            catch (UnauthorizedAccessException) { }
            if (Console) System.Console.WriteLine(line);
        }
    }
}
