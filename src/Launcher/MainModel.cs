using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Falk.Core;

namespace Falk.Launcher;

public enum Page { Game, Pack, Mods, Settings }
public enum Need { Checking, NoRelease, Install, Update, Play }

public sealed class Command(Action run) : ICommand
{
    public bool CanExecute(object? _) => true;
    public void Execute(object? _) => run();
    public event EventHandler? CanExecuteChanged { add { } remove { } }
}

public sealed record ModRow(string Name, string Details, string Source);

/// <summary>State of the window. Shows only what was really read from the disk, the update channel or the game server.</summary>
public sealed class MainModel : INotifyPropertyChanged
{
    readonly Session s;
    CancellationTokenSource? work;
    bool refreshing, picking;
    DateTime lastReport;
    public event PropertyChangedEventHandler? PropertyChanged;
    public Func<Task<string?>>? PickFolder { get; set; }
    public Func<Task<string?>>? PickChannel { get; set; }
    public bool Connected => s.ChannelReady;
    public bool HostedPreview => s.IsHostedPreview;
    public bool HasChannelBadge => !HostedPreview;
    public string ChannelBadge => L.T(s.Channel.Pack.Channel == "stable" ? "СТАБИЛЬНЫЙ КАНАЛ" : "ТЕСТОВЫЙ КАНАЛ");
    public bool ConnectedIdle => Connected && Idle;
    public Func<string,Task>? CopyText { get; set; }
    public Action? GameStarted { get; set; }
    public Action? GameCrashed { get; set; }

    public MainModel(Session session)
    {
        s = session;
        // A new player gets the language of the computer. Whoever has played before keeps what he sees.
        if (s.Settings.Language == null && s.FirstRun) s.Save(s.Settings with { Language = L.Guess() });
        L.Set(s.Settings.Language);
        CopyServerCommand = new(() => _ = CopyAsync(ServerAddress));
        PingCommand = new(() => _ = PingOnceAsync());
        MainCommand = new(() => _ = MainAsync());
        CheckCommand = new(() => { if (CanCancelPlay) work!.Cancel(); else _ = RefreshAsync(); });
        RepairCommand = new(() => _ = UpdateAsync(false, deep: true));
        ResetConfigsCommand = new(() => Ask("Вернуть настройки модов к настройкам сборки? Ваши изменения в них пропадут.", () => _ = UpdateAsync(true)));
        RollbackCommand = new(() => Ask("Вернуть предыдущую версию сборки?", () => _ = RollbackAsync()));
        OpenGameCommand = new(() => OpenFolder(s.GameDir));
        OpenLogsCommand = new(() => OpenFolder(s.LogDir));
        OpenCrashCommand = new(() => { if (crash != null && File.Exists(crash)) Process.Start(new ProcessStartInfo(crash) { UseShellExecute = true }); });
        PickGameCommand = new(() => _ = PickAsync(d => s.Settings with { GameDir = d }));
        DefaultGameDirCommand = new(() => { if (!Idle) return; s.Save(s.Settings with { GameDir = null }); _ = RefreshAsync(); });
        SignOutCommand = new(() => { if (!Busy) { s.ForgetAccount(); note = null; OpenLogin(); } });
        LoginCommand = new(() => _ = LoginAsync());
        LoginModeCommand = new(() => { if (loginBusy) return; registering = !registering; FillLogin(); All(); });
        CloseLoginCommand = new(() => CloseDialog());
        OpenLoginCommand = new(OpenLogin);
        PrepareCommand = new(() => _ = WorkAsync("ГОТОВЛЮ ИГРУ", async ct => { await s.PrepareAsync(StageProgress, ct, deep: true); Dispatcher.UIThread.Post(() => Tell("Java 21, клиент Minecraft и NeoForge подготовлены. При первом запуске FALK докачает игровые ресурсы.")); }));
        PickImportCommand = new(() => _ = PickAsync(d => s.Settings with { ImportDir = d }));
        ClearImportCommand = new(() => { s.Save(s.Settings with { ImportDir = null }); All(); });
        SettingsCommand = new(() => Current = Nav[3]);
        PackCommand = new(() => Current = Nav[1]);
        YesCommand = new(() => { var a = onYes; Question = null; a?.Invoke(); });
        NoCommand = new(() => Question = null);
        UpdateLauncherCommand = new(() => _ = UpdateLauncherAsync());
        current = Nav[0];
        // The signed pack is public to players: checking/updating never needs account credentials.
    }

    public Command CopyServerCommand { get; }
    public Command PingCommand { get; }
    public string? ServerPlayNotice => (HostedPreview ? (s.HostedPreviewTestAvailable ? Session.HostedPreviewTestNotice : Session.HostedPreviewNotice) : s.ServerPlayHold) is { } hold ? L.T(hold) : null;
    public bool HasServerPlayNotice => ServerPlayNotice != null;
    public bool ServerPlayHeld => s.ServerPlayHold != null;
    public Command MainCommand { get; }
    public Command CheckCommand { get; }
    public Command RepairCommand { get; }
    public Command ResetConfigsCommand { get; }
    public Command RollbackCommand { get; }
    public Command OpenGameCommand { get; }
    public Command OpenLogsCommand { get; }
    public Command OpenCrashCommand { get; }
    public Command PickGameCommand { get; }
    public Command DefaultGameDirCommand { get; }
    public Command LoginCommand { get; }
    public Command LoginModeCommand { get; }
    public Command SignOutCommand { get; }
    public Command CloseLoginCommand { get; }
    public Command OpenLoginCommand { get; }
    public Command PrepareCommand { get; }
    public Command PickImportCommand { get; }
    public Command ClearImportCommand { get; }
    public Command SettingsCommand { get; }
    public Command PackCommand { get; }
    public Command YesCommand { get; }
    public Command NoCommand { get; }
    public Command UpdateLauncherCommand { get; }

    // ---- navigation
    public static IReadOnlyList<NavItem> Nav { get; } =
    [
        new(Page.Game, "ИГРА", "F0M2,1H12V2H13V4H14V10H13V11H11V10H10V8H4V10H3V11H1V10H0V4H1V2H2ZM4,3V4H3V5H4V6H5V5H6V4H5V3ZM9,3V4H10V3ZM10,5V6H11V5Z"),
        new(Page.Pack, "СБОРКА", "M5,0H9V1H12V2H14V4H12V5H9V6H5V5H2V4H0V2H2V1H5ZM0,6H2V7H5V8H9V7H12V6H14V7H12V8H9V9H5V8H2V7H0ZM0,9H2V10H5V11H9V10H12V9H14V10H12V11H9V12H5V11H2V10H0Z"),
        new(Page.Mods, "МОДЫ", "M5,0H9V3H13V6H11V9H13V13H9V11H6V13H1V9H3V6H1V3H5Z"),
        new(Page.Settings, "НАСТРОЙКИ", "F0M5,0H9V2H11V3H12V5H14V9H12V11H11V12H9V14H5V12H3V11H2V9H0V5H2V3H3V2H5ZM5,5V9H9V5Z"),
    ];
    NavItem current;
    public NavItem Current { get => current; set { if (value == null || value == current) return; CloseDialog(); current = value; if (IsSettings) s.RefreshMemory(); All(); } }
    public bool IsGame => current.Page == Page.Game;
    public bool IsPack => current.Page == Page.Pack;
    public bool IsMods => current.Page == Page.Mods;
    public bool IsSettings => current.Page == Page.Settings;

    // ---- pack state
    Need need = Need.Checking;
    int changes;
    string? problem;
    /// <summary>V21.7-noAM-preview is V21.7 for the player; the full name stays in the log and the files.</summary>
    static string Short(string? version) => System.Text.RegularExpressions.Regex.Replace(version ?? "", @"-(noAM|preview)\b", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    public string PackTitle => ("FALK " + Short(s.Installed?.PackVersion ?? s.Release?.Manifest.PackVersion)).TrimEnd();
    /// <summary>The pixel font stays sharp only in steps of ten.</summary>
    public double PackTitleSize => PackTitle.Length > 18 ? 30 : 40;
    public string PackLine => $"Minecraft {s.Release?.Manifest.GameVersion ?? "1.21.1"}  •  NeoForge";
    public string InstalledText => !Connected ? L.T("не проверена") : s.Installed is { } i ? Short(i.PackVersion) : L.T("не установлена");
    public string AvailableText => s.Release is not { } r ? L.T("нет данных") : r.FromCache ? L.T($"{Short(r.Manifest.PackVersion)} (нет сети, последняя известная)") : Short(r.Manifest.PackVersion);
    public string PublishedText => s.Release is { } r ? (r.Latest.PublishedAt == default ? L.T("дата не указана") : r.Latest.PublishedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm")) : L.T("нет данных");
    public bool Busy => work != null;
    public bool Idle => !Busy && !refreshing;
    public bool IsCurrent => !HostedPreview && !Busy && game == GameState.Closed && !ServerPlayHeld && need == Need.Play && problem == null;

    // ---- the started game
    GameState game;
    bool playWork;
    DateTime gameSince;
    long workStarted;
    DispatcherTimer? watch;
    string? crash;
    public bool HasCrash => crash != null && note != null;
    /// <summary>From the press of «Play» until the window of the game is there.</summary>
    public bool Launching => playWork || game == GameState.Starting;
    /// <summary>One press is enough: the button sleeps until the game is closed again.</summary>
    public bool MainEnabled => !Launching && (Busy || game == GameState.Closed);
    public bool Working => Busy || Launching;
    bool CanCancelPlay => playWork && Busy;
    public bool CheckEnabled => ConnectedIdle || CanCancelPlay;
    public string CheckText => L.T(CanCancelPlay ? "ОТМЕНА" : "ПРОВЕРИТЬ");

    public void LookAtGame()
    {
        var now = s.Game;
        // A window that cannot be seen must not keep the button in «starting» for ever.
        if (now == GameState.Starting && game == GameState.Starting && DateTime.UtcNow - gameSince > TimeSpan.FromMinutes(5)) now = GameState.Open;
        if (now == GameState.Starting && game == GameState.Open) now = GameState.Open;
        if (now == game) return;
        var before = game;
        (game, gameSince) = (now, DateTime.UtcNow);
        if (now == GameState.Closed) watch?.Stop();
        else { watch ??= new(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => LookAtGame()); watch.Start(); }
        if (now == GameState.Closed)
        {
            crash = s.CrashReport();
            if (crash != null) { Tell("Minecraft закрылся из-за ошибки. Покажите отчёт администратору, если это повторится."); GameCrashed?.Invoke(); }
            else if (before == GameState.Starting) Tell("Minecraft закрылся, не успев открыться. Нажмите «Играть» ещё раз. Если повторится, откройте логи в настройках.");
        }
        if (before == GameState.Starting && now == GameState.Open) GameStarted?.Invoke();
        All();
    }

    public string StatusTitle => L.T(!Connected ? "ПИЛОТНЫЙ КАНАЛ НЕ ПОДКЛЮЧЁН" : Busy ? busyTitle : game == GameState.Starting ? "ЗАПУСК MINECRAFT" : game == GameState.Open ? "ИГРА ОТКРЫТА" : problem != null ? "НЕ ПОЛУЧИЛОСЬ" : need switch
    {
        Need.Checking => "ПРОВЕРЯЮ СБОРКУ", Need.NoRelease => "НЕТ СВЯЗИ С ОБНОВЛЕНИЯМИ", Need.Install => "СБОРКА НЕ УСТАНОВЛЕНА",
        Need.Update => s.Installed?.PackVersion == s.Release?.Manifest.PackVersion ? "НУЖНО ВОССТАНОВИТЬ ФАЙЛЫ" : "ЕСТЬ ОБНОВЛЕНИЕ", _ => HostedPreview ? "СБОРКА ГОТОВА" : ServerPlayHeld ? "СЕРВЕР НЕ СИНХРОНИЗИРОВАН" : "СБОРКА АКТУАЛЬНА",
    });
    public string StatusLine => L.T(!Connected ? (s.StartupNotice ?? PilotStartup.FirstRun) : Busy ? busyLine
        : game == GameState.Starting ? "Игра загружается, подождите" : game == GameState.Open ? "Minecraft уже запущен"
        : problem ?? need switch
    {
        Need.Install => $"{Short(s.Release!.Manifest.PackVersion)}, файлов: {s.Release.Manifest.Files.Count}, {Size(s.Release.Manifest.Files.Sum(f => f.Size))}",
        Need.Update => $"{Short(s.Installed?.PackVersion)} → {Short(s.Release!.Manifest.PackVersion)}, изменится файлов: {changes}",
        Need.Play => HostedPreview ? (s.HostedPreviewTestAvailable ? Session.HostedPreviewTestNotice : Session.HostedPreviewNotice) : ServerPlayHeld ? s.ServerPlayHold! : "Самостоятельный профиль FALK",
        _ => "",
    });
    public string MainText => L.T(!Connected ? "ВЫБРАТЬ КАНАЛ" : Launching ? "ЗАПУСКАЕТСЯ" : Busy ? "ОТМЕНА" : game == GameState.Open ? "ИГРА ОТКРЫТА" : need switch { Need.Install => "УСТАНОВИТЬ", Need.Update => "ОБНОВИТЬ", Need.Play => ServerPlayHeld ? "ОЖИДАНИЕ" : "ИГРАТЬ", Need.Checking => "ПРОВЕРКА", _ => "ПОВТОРИТЬ" });
    public double MainTextSize => MainText.Length > 10 ? 20 : 30;
    /// <summary>Grey: the button cancels, or there is nothing to press yet.</summary>
    public bool MainQuiet => Busy || need == Need.Checking || need == Need.Play && ServerPlayHeld;
    public bool Staging => Working && percent == 0;
    public bool ShowPlayIcon => !Working && game == GameState.Closed && !ServerPlayHeld && need == Need.Play;
    public bool CanRollback => Idle && s.CanRollback;

    string busyTitle = "", busyLine = "";
    double percent;
    public double Percent { get => percent; private set { percent = value; Raise(); Raise(nameof(Staging)); } }

    public IReadOnlyList<string> Changelog => s.Release?.Manifest.Changelog is { Count: > 0 } c ? c : [L.T("Описание изменений не опубликовано")];

    // ---- mods
    string filter = "";
    public string Filter { get => filter; set { filter = value ?? ""; Raise(); Raise(nameof(Mods)); Raise(nameof(ModsTitle)); } }
    (Release?, string, IReadOnlyList<ModRow>)? modsCache; // rebuilt only for another release or filter, not on every redraw
    public IReadOnlyList<ModRow> Mods
    {
        get
        {
            if (modsCache is not { } c || c.Item1 != s.Release || c.Item2 != filter) modsCache = c = (s.Release, filter, ReadMods());
            return c.Item3;
        }
    }
    IReadOnlyList<ModRow> ReadMods() => s.Release == null ? [] : s.Release.Manifest.Files.Where(f => f.Path.StartsWith("mods/") && f.Path.Contains(filter, StringComparison.OrdinalIgnoreCase))
        .Select(f => new ModRow(Path.GetFileNameWithoutExtension(f.Path), L.T($"{Size(f.Size)}, {(f.Side == Side.Client ? "только клиент" : "клиент и сервер")}"), f.Source.Type switch
        {
            SourceType.Modrinth => "Modrinth", SourceType.Curseforge => "CurseForge", SourceType.Github => "GitHub", _ => L.T("FALK, закрытый"),
        })).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    public string ModsTitle => L.T(s.Release == null ? "Список модов появится после проверки обновлений" : $"Модов: {Mods.Count}");

    // ---- server
    ServerStatus? server;
    bool serverAsked;
    public bool ServerOnline => server != null;
    public bool ServerDown => serverAsked && server == null;
    /// <summary>Until the player asks for a ping there is nothing to say about the server.</summary>
    public bool ServerAsked => ServerState != "";
    public string ServerState => L.T(!Connected ? "НЕ ПОДКЛЮЧЁН" : server != null ? "В СЕТИ" : serverAsked ? "НЕ ОТВЕЧАЕТ" : "");
    public string ServerVersion => server?.Version is { Length: > 0 } v ? v[..Math.Min(16, v.Length)] : "—";
    public string ServerPingText => server != null ? L.T($"{server.PingMs} МС") : "—";
    public string ServerPlayers => server != null ? $"{server.Online} / {server.Max}" : "—";
    public string ServerAddress => !Connected ? L.T("Адреса ещё нет") : $"{s.Channel.ServerHost}:{s.Channel.ServerPort}";

    // ---- settings
    public string GameDirText => s.GameDir;
    public bool OwnFolder => s.Settings.GameDir != null;
    public string ImportText => s.Settings.ImportDir ?? L.T("не выбрана");
    public bool HasImport => s.Settings.ImportDir != null;
    public int Threads { get => s.Settings.ParallelDownloads; set { s.Save(s.Settings with { ParallelDownloads = Math.Clamp(value, 1, 16) }); Raise(); Raise(nameof(ThreadsText)); } }
    public string ThreadsText => $"{Threads}";
    public double RamGiB { get => s.MaxRamMb / 1024.0; set
    {
        int mb = Math.Clamp((int)Math.Round(value * 1024), Session.MinRamMb, s.RamLimitMb);
        if (mb == s.MaxRamMb) return;
        s.Save(s.Settings with { MaxRamMb = mb }); Raise(); Raise(nameof(RamText)); Raise(nameof(RamInfo));
    } }
    public double RamMaxGiB => s.RamLimitMb / 1024.0;
    public bool RamChoice => Idle && s.RamLimitMb > Session.MinRamMb;
    public string RamText => L.T($"{L.Num(s.MaxRamMb / 1024.0, "0.##")} ГБ");
    public string RamInfo => L.T($"На компьютере {s.Memory.TotalMb / 1024.0:0} ГБ. Рекомендуем {s.Memory.AdviceMb / 1024} ГБ, но можно выбрать любое значение до {RamMaxGiB:0} ГБ.")
        + (s.MaxRamMb > Math.Max(s.Memory.ComfortMb, s.Memory.AdviceMb) ? " " + L.T("Для Windows останется мало памяти: если игра начнёт тормозить, уменьшите.") : "");
    public string JavaText => L.T("FALK сам устанавливает Java 21 рядом с игрой. Системная Java не изменяется.");
    public string AccountText => s.AccountName ?? L.T("Вы не вошли");
    public bool SignedIn => s.AccountName != null;

    public bool Animations { get => s.Settings.Animations; set { s.Save(s.Settings with { Animations = value }); Motion.Choose(value); Raise(); } }
    public IReadOnlyList<L.Lang> Languages => L.All;
    public int Language
    {
        get => L.Index;
        set
        {
            if (value < 0 || value == L.Index) return; // the list reports -1 while it is being built
            s.Save(s.Settings with { Language = L.All[value].Code });
            L.Set(L.All[value].Code);
            modsCache = null;
            All();
        }
    }

    // ---- nickname and password
    bool loginOpen, loginBusy, registering;
    string loginName = "", loginPassword = "", loginRepeat = "";
    string? loginError;
    public bool LoginVisible => loginOpen && !Busy;
    public bool LoginIdle => !loginBusy;
    public bool Registering => registering;
    public string LoginTitle => L.T(registering ? "РЕГИСТРАЦИЯ" : "ВХОД");
    public string LoginText => L.T(loginBusy ? "ПОДОЖДИТЕ" : registering ? "ЗАРЕГИСТРИРОВАТЬСЯ" : "ВОЙТИ");
    public string LoginModeText => L.T(registering ? "Уже есть аккаунт? Войти" : "Нет аккаунта? Регистрация");
    public string LoginName { get => loginName; set { loginName = value ?? ""; Raise(); } }
    public string LoginPassword { get => loginPassword; set { loginPassword = value ?? ""; Raise(); } }
    public string LoginRepeat { get => loginRepeat; set { loginRepeat = value ?? ""; Raise(); } }
    public string NickHint => L.T(registering ? "Ник (латиницей)" : "Ник");
    public string PasswordHint => L.T(registering ? $"Пароль (от {AccountStore.MinPassword} символов)" : "Пароль");
    bool remember = true;
    public bool RememberPassword { get => remember; set { remember = value; Raise(); } }
    public string? LoginError { get => loginError is { } e ? L.T(e) : null; private set { loginError = value; Raise(); Raise(nameof(HasLoginError)); } }
    public bool HasLoginError => loginError != null;

    void OpenLogin()
    {
        if (!Idle) return;
        loginOpen = true;
        registering = !s.Accounts.Any;
        FillLogin();
        All();
    }

    void FillLogin()
    {
        loginError = null;
        loginPassword = loginRepeat = "";
        if (!registering && s.SavedLogin.Read() is { Name.Length: > 0 } saved) (loginName, loginPassword) = saved;
    }

    /// <summary>Escape, the cross, or going to another page. False: there was nothing to close.</summary>
    public bool CloseDialog()
    {
        if (HasQuestion) { Question = null; return true; }
        if (!loginOpen || loginBusy) return false;
        loginOpen = false;
        loginPassword = loginRepeat = "";
        All();
        return true;
    }

    async Task LoginAsync()
    {
        if (!LoginVisible || loginBusy) return;
        string name = loginName, password = loginPassword;
        bool create = registering;
        if (create && password != loginRepeat) { LoginError = "Пароли не совпадают."; return; }
        loginBusy = true;
        LoginError = null;
        All();
        try
        {
            await Task.Run(() => { if (create) s.Register(name, password); else s.SignIn(name, password); s.SavedLogin.Write(s.AccountName!, remember ? password : null); }); // password hashing is slow on purpose
            loginOpen = false;
            loginPassword = loginRepeat = "";
            Tell($"Вы вошли как {s.AccountName}.");
        }
        catch (InvalidOperationException e) { LoginError = e.Message; }
        catch (Exception e) { LoginError = "Не удалось сохранить аккаунт: " + e.Message; s.Log(e.ToString()); }
        finally { loginBusy = false; }
        All();
    }

    public string LauncherText => "FALK Launcher " + Session.LauncherVersion;
    public bool LauncherOutdated => Idle && s.NewLauncher != null;
    public string LauncherUpdateText => L.T($"Обновить лаунчер до {s.NewLauncher?.Version}");
    // ---- question
    string? question;
    Action? onYes;
    public string? Question { get => question is { } q ? L.T(q) : null; private set { question = value; Raise(); Raise(nameof(HasQuestion)); } }
    public bool HasQuestion => question != null;
    void Ask(string text, Action yes) { if (!Idle) return; onYes = yes; Question = text; }

    // ---- actions
    public async Task StartAsync()
    {
        LookAtGame(); // the game may be running from before
        if (!Connected) { need = Need.NoRelease; Tell(s.StartupNotice!); All(); return; }
        await FollowAsync();
        // An open launcher follows the channel too, so an update does not wait for the next start.
        if (follow != null) return;
        follow = new DispatcherTimer(TimeSpan.FromMinutes(10), DispatcherPriority.Background, (_, _) => { if (Idle && !loginOpen && !HasQuestion && !s.GameRunning) _ = FollowAsync(); });
        follow.Start();
    }

    DispatcherTimer? follow;
    async Task FollowAsync()
    {
        // This checks only the signed download channels. The user requests a game-host ping explicitly.
        var launcher = Task.Run(() => s.CheckLauncherAsync());
        await RefreshAsync();
        await launcher;
        All();
        // A launcher that was already rolled back here is offered in the settings but not tried again by itself.
        if (s.NewLauncher != null && !s.NewLauncherFailedBefore && Idle) await UpdateLauncherAsync();
        // The first install stays a click: the player may want another drive. After that the pack follows the channel by itself.
        if (need == Need.Update && s.Installed != null && Idle)
        {
            if (s.GameRunning) Tell("Есть обновление. Закройте Minecraft и нажмите «Обновить».");
            else await UpdateAsync(false);
        }
    }
    bool pinging;
    async Task PingOnceAsync()
    {
        if (!Connected || pinging) return;
        pinging = true;
        try { server = await Task.Run(() => ServerPing.QueryAsync(s.Channel.ServerHost, s.Channel.ServerPort, TimeSpan.FromSeconds(8))); }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or TimeoutException or InvalidDataException) { server = null; }
        finally { serverAsked = true; pinging = false; All(); }
    }

    async Task CopyAsync(string value)
    {
        if (CopyText == null) return;
        try { await CopyText(value); Tell("Скопировано."); }
        catch (Exception) { Tell("Не удалось скопировать. Выделите значение и нажмите Ctrl+C."); }
    }
    async Task RefreshAsync()
    {
        if (!Idle || !Connected) return;
        refreshing = true;
        need = Need.Checking;
        problem = null;
        All();
        try
        {
            await Task.Run(() => s.CheckAsync());
            await CompareAsync();
            if (!HostedPreview && ServerPlayNotice is { } hold) Tell(hold);
        }
        catch (Exception e) { Fail(e); need = Need.NoRelease; } // trusted cached releases are already handled by PackClient
        finally { refreshing = false; }
        All();
    }

    async Task CompareAsync()
    {
        var plan = await Task.Run(() => s.PlanAsync());
        changes = plan?.Ops.Count ?? 0;
        need = s.Installed == null ? Need.Install : plan is { UpToDate: true } && s.Installed.PackVersion == s.Release!.Manifest.PackVersion ? Need.Play : Need.Update;
    }

    async Task MainAsync()
    {
        if (!Connected)
        {
            if (picking || PickChannel == null) return;
            picking = true;
            try
            {
                if (await PickChannel() is not { } path) return;
                s.ConnectPilot(path);
                note = null; All(); await StartAsync();
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
            { Tell("Канал не подключён. " + PilotStartup.Friendly(e)); }
            finally { picking = false; }
            return;
        }
        if (!MainEnabled) return;
        // The second press of a double click must not cancel what the first one has started.
        if (Busy) { if (Environment.TickCount64 - workStarted > 1000) work!.Cancel(); return; }
        if (need is Need.Install or Need.Update) await UpdateAsync(false);
        else if (need == Need.NoRelease) await RefreshAsync();
        else if (need == Need.Play && ServerPlayHeld) Tell(s.ServerPlayHold!);
        else if (need == Need.Play) await SignedPlayAsync();
    }

    async Task SignedPlayAsync() { if (SignedIn) await PlayAsync(); else OpenLogin(); }
    /// <summary>Cancels the current work and waits until it has really ended.</summary>
    public async Task StopAsync()
    {
        work?.Cancel();
        while (Busy) await Task.Delay(50);
    }

    // Heavy work must not take the PC away from the player. On Linux a lowered priority cannot be raised again.
    static void SetPriority(ProcessPriorityClass priority)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { using var me = Process.GetCurrentProcess(); me.PriorityClass = priority; }
        catch (Win32Exception) { }
    }

    async Task PlayAsync()
    {
        if (!Idle) return;
        playWork = true;
        try
        {
            await WorkAsync("ЗАПУСК MINECRAFT", async ct =>
            {
                await s.PlayAsync(StageProgress, ct);
                await Dispatcher.UIThread.InvokeAsync(LookAtGame);
            });
        }
        finally { playWork = false; }
        LookAtGame(); // also when it was refused because another launcher window has started it
        All();
    }

    IProgress<string> StageProgress => new StageReport(text => Dispatcher.UIThread.Post(() =>
    {
        if (!Busy) return;
        busyLine = text; Percent = 0; Raise(nameof(StatusLine));
    }));
    sealed class StageReport(Action<string> report) : IProgress<string> { public void Report(string text) => report(text); }

    string? note;
    public string? Note => note is { } n ? L.T(n) : null;
    public bool HasNote => note != null;
    public bool HasOwnNote => note != null && Note != StatusLine;
    void Tell(string text) { note = text; Raise(nameof(Note)); Raise(nameof(HasNote)); Raise(nameof(HasOwnNote)); Raise(nameof(HasCrash)); }

    async Task WorkAsync(string title, Func<CancellationToken, Task> job)
    {
        if (!Idle) return;
        work = new();
        workStarted = Environment.TickCount64;
        (busyTitle, busyLine, Percent, problem, note, crash) = (title, "Сверяю файлы", 0, null, null, null);
        All();
        SetPriority(ProcessPriorityClass.BelowNormal);
        try { await Task.Run(() => job(work.Token)); }
        catch (OperationCanceledException) { Tell("Остановлено. Скачанное сохранено, следующая попытка продолжит с этого места."); }
        catch (Exception e) { Fail(e); }
        finally { work.Dispose(); work = null; refreshing = true; }
        try { if (s.Release != null) await CompareAsync(); }
        catch (Exception e) { Fail(e); }
        finally { refreshing = false; SetPriority(ProcessPriorityClass.Normal); }
        All();
    }

    Task UpdateAsync(bool resetConfigs, bool deep = false) => WorkAsync(s.Installed == null ? "УСТАНАВЛИВАЮ" : "ОБНОВЛЯЮ", async ct =>
    {
        var r = await s.UpdateAsync(resetConfigs, new Report(OnProgress), ct, deep);
        if (r.KeptEdits.Count > 0) Dispatcher.UIThread.Post(() => Tell($"Ваших изменённых настроек оставлено: {r.KeptEdits.Count}. Список в логе."));
    });

    Task RollbackAsync() => WorkAsync("ВОЗВРАЩАЮ ПРОШЛУЮ ВЕРСИЮ", s.RollbackAsync);

    sealed class Report(Action<DownloadProgress> f) : IProgress<DownloadProgress> { void IProgress<DownloadProgress>.Report(DownloadProgress p) => f(p); }

    void OnProgress(DownloadProgress p)
    {
        if (DateTime.UtcNow - lastReport < TimeSpan.FromMilliseconds(200) && p.FilesDone != p.FilesTotal) return;
        lastReport = DateTime.UtcNow;
        Dispatcher.UIThread.Post(() =>
        {
            if (!Busy) return;
            Percent = p.BytesTotal == 0 ? 100 : 100.0 * p.BytesDone / p.BytesTotal;
            busyLine = p.FilesDone == p.FilesTotal ? "Проверяю и ставлю файлы"
                : $"{p.FilesDone}/{p.FilesTotal} файлов, {RuSize(p.BytesDone)} из {RuSize(p.BytesTotal)}, {RuSize((long)p.BytesPerSecond)}/с" + (p.Eta is { } e ? ", ещё " + Left(e) : "");
            Raise(nameof(StatusLine));
        });
    }

    async Task UpdateLauncherAsync()
    {
        bool done = false;
        string? error = null;
        await WorkAsync("ОБНОВЛЯЮ ЛАУНЧЕР", async ct =>
        {
            try { await s.UpdateLauncherAsync(new Report(OnProgress), ct); done = true; }
            catch (Exception e) when (e is not OperationCanceledException) { error = e.Message; s.Log(e.ToString()); }
        });
        if (done) Environment.Exit(0); // the new window is already open
        if (error != null) { Tell(error); All(); }
    }
    async Task PickAsync(Func<string, UserSettings> change)
    {
        if (!Idle || PickFolder == null || await PickFolder() is not { } dir) return;
        s.Save(change(dir));
        All();
        await RefreshAsync();
    }

    void OpenFolder(string? dir)
    {
        if (dir == null || !Directory.Exists(dir)) { Tell("Папки ещё нет: сначала установите сборку."); return; }
        Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
    }

    void Fail(Exception e)
    {
        problem = e.Message;
        note = problem; // visible on the settings/pack tabs too
        s.Log(e.ToString());
    }

    static string Size(long b) => L.T(RuSize(b));
    static string RuSize(long b) => b >= 1 << 30 ? $"{L.Num(b / 1073741824.0, "0.0")} ГБ" : b >= 1 << 20 ? $"{L.Num(b / 1048576.0, "0.#")} МБ" : $"{Math.Max(b, 0) / 1024.0:0} КБ";
    static string Left(TimeSpan t) => t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} мин {t.Seconds} с" : $"{Math.Max(1, (int)t.TotalSeconds)} с";

    void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    void All() => Raise("");
}
