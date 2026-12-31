using System.Globalization;
using System.Text;
using System.Runtime.InteropServices;
using Avalonia;
using Falk.Core;

namespace Falk.Launcher;

static class Program
{
    /// <summary>Options: --channel FILE, --data DIR, --game DIR, --import DIR, --memory-mb N, --page NAME (--update-token and --update-parent are used only by the self-update), --headless COMMAND, --out FILE.</summary>
    [STAThread]
    public static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception e)
        {
            const string tip = "Не удалось открыть FALK Launcher. Проверьте доступ к папке приложения и данным профиля.";
            string message = tip + Environment.NewLine + "Диагностика: " + e.GetType().Name;
            if (OperatingSystem.IsWindows() && !args.Contains("--headless"))
                MessageBoxW(IntPtr.Zero, message, "FALK Launcher", 0x10);
            else Console.Error.WriteLine(message);
            return 2;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int MessageBoxW(IntPtr owner, string text, string title, uint type);

    static int Run(string[] args)
    {
        var ru = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        ru.NumberFormat.NumberDecimalSeparator = ",";
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = ru;
        string? Opt(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
        var configured = Opt("--channel");
        bool pilot = args.Contains("--pilot", StringComparer.Ordinal);
        string data = Opt("--data") ?? (pilot ? PilotStartup.DefaultData : args.Contains("--stable", StringComparer.Ordinal) ? PilotStartup.LiveData : PilotStartup.PreviewData);
        Session session;
        if (configured != null || args.Contains("--channel", StringComparer.Ordinal))
        {
            try
            {
                var chan = Json.ReadFile<ChannelConfig>(configured ?? "")
                    ?? throw new FileNotFoundException();
                if (chan.Pack is null || chan.Pack.TrustedKeys is not { Count: > 0 } || string.IsNullOrWhiteSpace(chan.Pack.LatestUrl)
                    || string.IsNullOrWhiteSpace(chan.ServerHost) || chan.ServerPort is < 1 or > 65535)
                    throw new InvalidDataException("Неполная конфигурация.");
                session = new Session(chan, data);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            { session = PilotStartup.Offline(data, "Указанный файл канала не загружен. " + PilotStartup.Friendly(e)); }
        }
        else session = args.Contains("--pilot", StringComparer.Ordinal)
            ? PilotStartup.Discover(AppContext.BaseDirectory, data)
            : args.Contains("--stable", StringComparer.Ordinal) ? PilotStartup.DiscoverLive(data) : PilotStartup.DiscoverPreview(data);
        if (Opt("--game") is { } g) session.Save(session.Settings with { GameDir = Path.GetFullPath(g) });
        if (Opt("--import") is { } d) session.Save(session.Settings with { ImportDir = Path.GetFullPath(d) });
        if (Opt("--memory-mb") is { } chosen)
        {
            if (!int.TryParse(chosen, out var mb) || mb < Session.MinRamMb || mb > session.RamLimitMb)
            { Console.Error.WriteLine($"--memory-mb: {Session.MinRamMb}–{session.RamLimitMb} (столько памяти в компьютере)"); return 2; }
            session.Save(session.Settings with { MaxRamMb = mb });
        }
        if (Opt("--headless") is { } command)
        {
            // A window program has no console on Windows, so the result can also go to a file.
            using TextWriter o = Opt("--out") is { } file ? new StreamWriter(file, false, new UTF8Encoding(false)) : new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            if (!session.ChannelReady) { o.WriteLine(session.StartupNotice); return 2; }
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            try { return Headless.RunAsync(session, command, o, stop.Token).GetAwaiter().GetResult(); }
            finally { Console.CancelKeyPress -= cancel; }
        }
        App.UpdateToken = Opt(SelfUpdate.TokenOption);
        App.UpdateParent = Opt(SelfUpdate.ParentOption);
        session.StartArguments = args.Where((a, i) => a is not (SelfUpdate.TokenOption or SelfUpdate.ParentOption)
            && (i == 0 || args[i - 1] is not (SelfUpdate.TokenOption or SelfUpdate.ParentOption))).ToList();
        App.Session = session;
        if (Enum.TryParse<Page>(Opt("--page"), true, out var page) && Enum.IsDefined(page)) App.StartPage = page;
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}
