using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace Fly;

/// <summary>Notifications, the file manager, login start and the firewall.</summary>
internal sealed class Desktop(Action<Action> post) : IDisposable
{
    private const string Notifications = "org.freedesktop.Notifications", Files = "org.freedesktop.FileManager1";
    private DBusConnection? _bus;
    private Action? _click;
    private uint _shown;

    private async Task<DBusConnection> Bus()
    {
        if (_bus is not null) return _bus;
        var bus = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException("No session bus."));
        await bus.ConnectAsync();
        await bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Interface = Notifications, Member = "ActionInvoked", Path = "/org/freedesktop/Notifications" },
            static (Message m, object? _) => m.GetBodyReader().ReadUInt32(), n => { if (n.HasValue) { uint id = n.Value; post(() => Clicked(id)); } }, false);
        return _bus = bus;
    }

    private void Clicked(uint id)
    {
        if (id != _shown || _click is not { } f) return;
        _click = null;
        f();
    }

    public async void Notify(string title, string text, Action? click)
    {
        try
        {
            var bus = await Bus();
            uint id = await bus.CallMethodAsync(Make(bus), static (Message m, object? _) => m.GetBodyReader().ReadUInt32());
            post(() => (_shown, _click) = (id, click));
        }
        catch (Exception e) when (e is DBusExceptionBase or InvalidOperationException or IOException or System.Net.Sockets.SocketException) { } // a desktop without notifications

        MessageBuffer Make(DBusConnection bus)
        {
            using var w = bus.GetMessageWriter();
            w.WriteMethodCallHeader(Notifications, "/org/freedesktop/Notifications", Notifications, "Notify", "susssasa{sv}i");
            w.WriteString("Fly");
            w.WriteUInt32(_shown); // replaces the one before, so they never pile up
            w.WriteString("fly");
            w.WriteString(title);
            w.WriteString(text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"));
            w.WriteArray(click is null ? Array.Empty<string>() : ["default", "Open"]);
            w.WriteDictionary(new Dictionary<string, VariantValue> { ["suppress-sound"] = true, ["desktop-entry"] = "fly" });
            w.WriteInt32(-1);
            return w.CreateMessage();
        }
    }

    public async void Reveal(string path)
    {
        try { var bus = await Bus(); await bus.CallMethodAsync(Make(bus)); }
        catch (Exception e) when (e is DBusExceptionBase or InvalidOperationException or IOException or System.Net.Sockets.SocketException) { OpenFolder(Path.GetDirectoryName(path)!); }

        MessageBuffer Make(DBusConnection bus)
        {
            using var w = bus.GetMessageWriter();
            w.WriteMethodCallHeader(Files, "/org/freedesktop/FileManager1", Files, "ShowItems", "ass");
            w.WriteArray(new[] { FileUris.Make(path) });
            w.WriteString("");
            return w.CreateMessage();
        }
    }

    public static void OpenFolder(string path) => Start("xdg-open", path);

    public static void Play(byte[] wav)
    {
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(Platform.CacheFolder, "Fly")).FullName, "arrived.wav");
        if (!File.Exists(file)) File.WriteAllBytes(file, wav);
        _ = Start("pw-play", file) || Start("paplay", file) || Start("aplay", "-q", file);
    }

    private static bool Start(string program, params string[] args)
    {
        try { Process.Start(new ProcessStartInfo(program, args) { RedirectStandardError = true, RedirectStandardOutput = true })?.Dispose(); return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    // ---- login start and the app menu ----

    public static void SetAutoStart(bool on)
    {
        var icon = Path.Combine(Platform.DataFolder, "icons", "hicolor", "256x256", "apps", "fly.png");
        using var from = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Fly/Assets/fly.png"));
        if (!File.Exists(icon) || new FileInfo(icon).Length != from.Length) // none yet, or the one of an older version
        {
            Directory.CreateDirectory(Path.GetDirectoryName(icon)!);
            using var to = File.Create(icon);
            from.CopyTo(to);
        }
        Write(Path.Combine(Platform.DataFolder, "applications", "fly.desktop"), Entry(""));
        var login = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "autostart", "fly.desktop");
        if (on) Write(login, Entry(" --background")); else if (File.Exists(login)) File.Delete(login);
    }

    internal static string Entry(string args)
    {
        var quoted = Platform.Program.Replace("\\", "\\\\\\\\").Replace("\"", "\\\\\"").Replace("`", "\\\\`").Replace("$", "\\\\$").Replace("%", "%%");
        return $"[Desktop Entry]\nType=Application\nName=Fly\nComment=Copy files here, paste them on your other computer\nExec=\"{quoted}\"{args}\nIcon=fly\nTerminal=false\nCategories=Utility;Network;FileTransfer;\nStartupWMClass=Fly\n";
    }

    private static void Write(string path, string text)
    {
        if (File.Exists(path) && File.ReadAllText(path) == text) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    // ---- firewall: Ubuntu's is off unless the user turned it on ----

    public static bool FirewallIsOn()
    {
        try { return File.ReadLines("/etc/ufw/ufw.conf").Any(l => l.Trim().Equals("ENABLED=yes", StringComparison.OrdinalIgnoreCase)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Private networks only. The system asks for the password.</summary>
    internal static string FirewallCommand(int tcp, int udp) => string.Join(" && ", from net in new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" }
        from p in new[] { ("tcp", tcp), ("udp", udp) } select $"ufw allow proto {p.Item1} from {net} to any port {p.Item2} comment Fly");

    public static bool AllowFirewall(int tcp, int udp)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("pkexec", ["/bin/sh", "-c", FirewallCommand(tcp, udp)]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            return p.WaitForExit(120_000) && p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    public void Dispose() => _bus?.Dispose();
}
