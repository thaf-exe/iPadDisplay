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
    /// Auto, NVIDIA or Intel
    public string Gpu { get; set; } = "Auto";
    /// How the iPad drives its decoder; see PROTOCOL.md.
    public byte IpadDecoder { get; set; }
    public int UsbMbps { get; set; } = 60;
    public int WifiMbps { get; set; } = 25;
    public bool Wifi { get; set; } = true;
    public string? LastIp { get; set; }

    static string Dir => Environment.GetEnvironmentVariable("IPADDISPLAY_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPadDisplay");
    static string FilePath => Path.Combine(Dir, "settings.json");
    public static string LogPath => Path.Combine(Dir, "log.txt");

    public static Settings Load()
    {
        Directory.CreateDirectory(Dir);
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (JsonException) { File.Copy(FilePath, FilePath + ".bad", true); }
        var s = new Settings();
        s.Save();
        return s;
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
            _file ??= new StreamWriter(new FileStream(Settings.LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            _file.WriteLine(line);
            if (Console) System.Console.WriteLine(line);
        }
    }
}
