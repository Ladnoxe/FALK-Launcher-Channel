using Falk.Core;

namespace Falk.Launcher;

/// <summary>Default portable entry point is an offline, isolated profile until its channel is configured.
/// Neither discovery nor configuration contacts the update host. Explicit --channel remains available for test labs.</summary>
public static class PilotStartup
{
    public const string FileName = "channel.pilot.json";
    public const string FirstRun = "Выберите файл пилотного канала, когда его выдаст администратор. Пока можно настроить папку игры и память.";
    const string FalkKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEcv+qlujjBaWmQbRbgf+8HW4YTk6wQznXQrD++RZCBwSArHN2/255CS3gVR/FIKefhme5DPWFYB80OpU4Xxkn5A==";
    public const string StableUrl = "https://raw.githubusercontent.com/Ladnoxe/FALK-Launcher-Channel/refs/heads/channel/latest.json";
    /// <summary>The launcher's own signed channel, independent of every modpack channel.</summary>
    public const string LauncherUrl = "https://raw.githubusercontent.com/Ladnoxe/FALK-Launcher-Channel/refs/heads/launcher/latest.json";
    public static ChannelConfig LiveConfig => new() {
        Pack = new() { PackId = "genesis", Channel = "stable", LatestUrl = StableUrl, TrustedKeys = [FalkKey] },
        ServerHost = "d1.qwertyx.host", ServerPort = 26524, Profile = "FALK", LauncherUrl = LauncherUrl
    };
    public const string PreviewChannel = "preview-noam";
    public const string PreviewUrl = "https://raw.githubusercontent.com/Ladnoxe/FALK-Launcher-Channel/refs/heads/preview-noam/latest.json";
    public static ChannelConfig PreviewConfig => LiveConfig with {
        Pack = LiveConfig.Pack with { Channel = PreviewChannel, LatestUrl = PreviewUrl }, Profile = "FALK Preview"
    };
    public static string PreviewData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FALK-Launcher-Preview");
    public static Session DiscoverPreview(string dataDirectory) => new(PreviewConfig, dataDirectory);
    public static string LiveData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FALK-Launcher");
    public static Session DiscoverLive(string dataDirectory)
    {
        return new Session(LiveConfig, dataDirectory, verifiedServerChannel: true);
    }
    public static string DefaultData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FALK-Launcher-Pilot");
    public static Session Discover(string appDirectory, string dataDirectory)
    {
        foreach (var path in new[] { Path.Combine(dataDirectory, FileName), Path.Combine(appDirectory, FileName) })
        {
            if (!File.Exists(path)) continue;
            try { return new Session(ReadPilot(path), dataDirectory); }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            { return Offline(dataDirectory, "Файл канала не принят. " + Friendly(e)); }
        }
        return Offline(dataDirectory, FirstRun);
    }
    public static Session Offline(string dataDirectory, string explanation) =>
        new(new ChannelConfig { Pack = new() { LatestUrl = "", TrustedKeys = [] }, ServerHost = "", ServerPort = 0, Profile = "FALK Pilot" },
            dataDirectory, explanation);
    public static string Friendly(Exception e) => e is InvalidDataException ? "Выберите действующий конфиг пилота FALK; исходный и stable-конфиги не подходят." : "Не удалось прочитать локальный файл. Проверьте путь и права доступа.";
    public static ChannelConfig ReadPilot(string path)
    {
        using var f = File.OpenRead(path);
        if (f.Length is < 2 or > 65536) throw new InvalidDataException("Неверный размер конфига.");
        byte[] b = new byte[(int)f.Length]; f.ReadExactly(b);
        var c = Json.Read<ChannelConfig>(b);
        if (c.Pack is not { PackId: "genesis", TrustedKeys: [FalkKey], ExtraHosts.Count: 0 } p
            || string.IsNullOrWhiteSpace(p.Channel) || p.Channel.Length > 64
            || p.Channel.Equals("stable", StringComparison.OrdinalIgnoreCase) || !p.Channel.All(x => char.IsAsciiLetterOrDigit(x) || x is '-' or '_')
            || !Uri.TryCreate(p.LatestUrl, UriKind.Absolute, out var u) || u.Scheme != "https" || !u.IsDefaultPort
            || u.UserInfo.Length != 0 || u.Query.Length != 0 || u.Fragment.Length != 0
            || u.IdnHost != "raw.githubusercontent.com" || !u.AbsolutePath.StartsWith("/Ladnoxe/FALK-Launcher-Channel/", StringComparison.Ordinal)
            || SignedPointer.For(p.LatestUrl).First[0].Equals(StableUrl, StringComparison.OrdinalIgnoreCase)
            || c.LauncherUrl is not (null or LauncherUrl)
            || !string.Equals(c.ServerHost, "d1.qwertyx.host", StringComparison.OrdinalIgnoreCase) || c.ServerPort != 26524)
            throw new InvalidDataException("Это не конфигурация пилотного канала FALK.");
        return c;
    }
}
