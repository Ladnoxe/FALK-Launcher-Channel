using System.Diagnostics;
using Falk.Core;

namespace Falk.Launcher;

/// <summary>Built into the release: where updates come from and whom to trust.</summary>
public sealed record ChannelConfig
{
    public required PackSettings Pack { get; init; }
    public required string ServerHost { get; init; }
    public required int ServerPort { get; init; }
    /// <summary>Historical profile name, retained so older channel configurations remain readable.</summary>
    public required string Profile { get; init; }
    /// <summary>Signed channel of the launcher itself. Null: this launcher never replaces its own file.</summary>
    public string? LauncherUrl { get; init; }
}

/// <summary>The player's choices.</summary>
public sealed record UserSettings
{
    /// <summary>Null: isolated FALK profile. Existing explicit choices stay intact.</summary>
    public string? GameDir { get; init; }
    public string? ImportDir { get; init; }
    public int ParallelDownloads { get; init; } = 6;
    public int? MaxRamMb { get; init; }
    /// <summary>Null: Russian.</summary>
    public string? Language { get; init; }
    public bool Animations { get; init; } = true;
}

public enum GameState { Closed, Starting, Open }

/// <summary>Everything the launcher does, without a window. The window and the command line both sit on top of this.</summary>
public sealed class Session
{
    public static readonly Version LauncherVersion = typeof(Session).Assembly.GetName().Version is { } v ? new(v.Major, v.Minor, v.Build) : new(0, 0, 0);
    readonly string dataDir;
    readonly object logLock = new();
    readonly MinecraftRuntime runtime;
    MinecraftIdentity? identity;
    /// <summary>Nicknames registered on this PC. The game server alone decides who may enter the world.</summary>
    public AccountStore Accounts { get; }
    public SavedLogin SavedLogin { get; }
    public string? AccountName => identity?.Name;
    public void ForgetAccount() { identity = null; Accounts.SignOut(); }
    public void Register(string name, string password) => identity = MinecraftIdentity.Offline(Accounts.Register(name, password));
    public void SignIn(string name, string password) => identity = MinecraftIdentity.Offline(Accounts.SignIn(name, password));

    public const int MinRamMb = 2048;
    public SystemMemory Memory { get; private set; } = SystemMemory.Read();
    public void RefreshMemory() => Memory = SystemMemory.Read();
    /// <summary>The most this PC can give the game now.</summary>
    public int RamLimitMb => Memory.LimitMb(MinRamMb);
    /// <summary>The player's choice, cut down to what is really there. The choice itself is kept for later.</summary>
    public int MaxRamMb => Math.Clamp(Settings.MaxRamMb ?? Memory.AdviceMb, MinRamMb, RamLimitMb);    public string RuntimeDir => Path.Combine(dataDir, "runtime");
    public ChannelConfig Channel { get; private set; }
    public string? StartupNotice { get; private set; }
    public bool ChannelReady => StartupNotice == null;
    public bool VerifiedServerChannel { get; }
    public bool IsHostedPreview => string.Equals(Channel.Pack.Channel, PilotStartup.PreviewChannel, StringComparison.Ordinal);
    public const string HostedPreviewNotice = "Вход откроется после обновления.";
    public bool HostedPreviewTestAvailable => IsHostedPreview && HostedPreviewPolicy.CanTest(Channel,Release);
    public const string HostedPreviewTestNotice = "Можно играть";
    public string? ServerPlayHold => IsHostedPreview ? (HostedPreviewTestAvailable ? null : HostedPreviewNotice) : !VerifiedServerChannel ? null : CutoverNotice(Release);
    public const string LegacyReleaseNotice = "V21.5 подписана, но отстаёт от текущего сервера FALK. Ждите согласованный выпуск с обновлёнными CAS и Thunderclash.";
    public static string? CutoverNotice(Release? release)
    {
        if (release == null || release.FromCache) return "Для входа на FALK требуется актуальная проверенная версия с сервера обновлений.";
        // The historical live channel pre-dates the proof-required publication workflow.
        // Only future signed releases by the owner after that verified cutover are eligible.
        if (release.Latest.Sequence <= 1 || release.Manifest.PackVersion == "V21.5") return LegacyReleaseNotice;
        return null;
    }
    void RequireChannel() { if (!ChannelReady) throw new InvalidOperationException(StartupNotice); }
    public void ConnectPilot(string path)
    {
        var existing = PilotStartup.ReadPilot(path);
        Json.WriteFile(Path.Combine(dataDir, PilotStartup.FileName), existing);
        Channel = existing; launcherChannel = null; NewLauncher = null; Release = null; local = null;
        StartupNotice = null;
    }
    public UserSettings Settings { get; private set; }
    public HttpClient Http { get; } = Downloader.CreateHttp();
    public Release? Release { get; private set; }
    public string LogDir => Path.Combine(dataDir, "logs");

    public Session(ChannelConfig channel, string? dataDir = null, string? startupNotice = null, bool verifiedServerChannel = false)
    {
        VerifiedServerChannel = verifiedServerChannel;
        StartupNotice = startupNotice;
        Channel = channel;
        this.dataDir = Path.GetFullPath(dataDir ?? DefaultDataDir);
        Directory.CreateDirectory(LogDir);
        Settings = LoadSettings();
        runtime = new MinecraftRuntime(Http, RuntimeDir);
        Accounts = new(Path.Combine(this.dataDir, "accounts.json"));
        SavedLogin = new(Path.Combine(this.dataDir, "login.json"));
        if (Accounts.Active is { } name) identity = MinecraftIdentity.Offline(name);
        foreach (string old in Directory.GetFiles(LogDir, "*.log").OrderDescending().Skip(10)) File.Delete(old);
    }

    public static string DefaultDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "FalkLauncher");

    string SettingsFile => Path.Combine(dataDir, "settings.json");
    /// <summary>Nothing was chosen or installed here yet.</summary>
    public bool FirstRun => !File.Exists(SettingsFile) && Accounts.Active == null && !Directory.Exists(GameDir);

    UserSettings LoadSettings()
    {
        try { return Json.ReadFile<UserSettings>(SettingsFile) ?? new(); }
        catch (InvalidDataException) { return new(); }
    }

    public void Save(UserSettings s) { if (s == Settings) return; Json.WriteFile(SettingsFile, s); Settings = s; local = null; }

    public string GameDir => Settings.GameDir ?? Path.Combine(dataDir, "instances", "V21", "minecraft");

    PackService Service(string game) => new(Http, game, Path.Combine(dataDir, "cache")) {
        ParallelDownloads = Settings.ParallelDownloads, BeforeMutation = () => EnsureGameClosed(game)
    };

    // The window asks for these on every redraw, so they are read from disk only after something could have changed them.
    sealed record Local(InstallState? Installed, bool CanRollback);
    Local? local;
    Local Disk => local ??= Service(GameDir).Updater is var u ? new(u.State, u.HasPrevious) : null!;
    public InstallState? Installed => ChannelReady ? Disk.Installed : null;
    public bool CanRollback => ChannelReady && Disk.CanRollback;

    public async Task<Release> CheckAsync(CancellationToken ct = default)
    {
        RequireChannel();
        local = null;
        Release = null; // do not retain an earlier usable value after a rejected refresh
        var candidate = await new PackClient(Http, Channel.Pack, dataDir).CheckAsync(ct);
        RequireStandalonePack(candidate.Manifest);
        Release = candidate;
        Log($"Версия на сервере обновлений: {Release.Manifest.PackVersion}{(Release.FromCache ? " (без сети, из памяти)" : "")}");
        return Release;
    }

    // Explicit paths in a signed standalone pack must not reinstall the old updater.
    // The publisher additionally checks mod IDs (including renamed artifacts).
    static bool BootstrapFile(string path)
    {
        var leaf = Path.GetFileName(path);
        return leaf.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
            && leaf.Replace("-", "").Replace("_", "").StartsWith("automodpack", StringComparison.OrdinalIgnoreCase);
    }

    static void RequireStandalonePack(Manifest m)
    {
        if (m.Files.Any(f => f.Path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) && BootstrapFile(f.Path)))
            throw new InvalidDataException("Обновление не установлено: в подписанной сборке FALK указан AutoModpack. Ждите исправленного выпуска; прежний профиль не изменён.");
    }

    static void RequireStandaloneProfile(string game)
    {
        string mods = Path.Combine(game, "mods");
        if (Directory.Exists(mods) && Directory.EnumerateFiles(mods).Any(BootstrapFile))
            throw new InvalidOperationException("Этот профиль содержит AutoModpack. Выберите отдельную пустую папку FALK и укажите старый профиль только для импорта. Его файлы не удалены.");
    }

    public async Task<Plan?> PlanAsync(CancellationToken ct = default) =>
        Release is { } r && GameDir is { } g && Directory.Exists(g) ? await Service(g).Updater.PlanAsync(r.Manifest, false, ct) : null;

    public async Task<UpdateResult> UpdateAsync(bool resetConfigs, IProgress<DownloadProgress>? progress, CancellationToken ct, bool deep = false)
    {
        var r = Release ?? await CheckAsync(ct);
        RequireChannel();
        string game = GameDir;
        RequireStandaloneProfile(game);
        EnsureGameClosed(game);
        var import = new List<string>();
        if (Settings.ImportDir != null) import.Add(Settings.ImportDir);
        UpdateResult result;
        try { result = await Service(game).UpdateAsync(r.Manifest, LauncherVersion, import, resetConfigs, progress, ct, deep); }
        finally { local = null; }
        Log($"Готово: {result.PackVersion}, изменено {result.Changed}, импортировано {result.Imported}, скачано {result.Downloaded} байт");
        foreach (string k in result.KeptEdits) Log("Оставлен ваш вариант: " + k);
        return result;
    }

    // ---- the launcher's own file
    string LauncherDir => Path.Combine(dataDir, "launcher");
    /// <summary>Command line for the replaced launcher, so that it opens the same profile.</summary>
    public IReadOnlyList<string> StartArguments { get; set; } = [];
    /// <summary>Only the released single EXE on Windows replaces itself; a development build has loose files.</summary>
    static string? OwnExe => OperatingSystem.IsWindows() && !HasLooseFiles ? Environment.ProcessPath : null;
    static bool HasLooseFiles => File.Exists(Path.Combine(AppContext.BaseDirectory, "FalkLauncher.dll"));
    LauncherClient? launcherChannel;
    LauncherClient? LauncherChannel => Channel.LauncherUrl is { Length: > 0 } url ? launcherChannel ??= new(Http, url, Channel.Pack.TrustedKeys, LauncherDir) : null;
    /// <summary>A newer launcher that can be installed here.</summary>
    public LauncherLatest? NewLauncher { get; private set; }
    public bool NewLauncherFailedBefore => NewLauncher is { } l && OwnExe is { } exe && new SelfUpdate(exe, LauncherDir).HasFailed(l);

    /// <summary>Never throws: the modpack must stay usable whatever happens to this channel.</summary>
    public async Task CheckLauncherAsync(CancellationToken ct = default)
    {
        NewLauncher = null;
        if (!ChannelReady || OwnExe == null || LauncherChannel is not { } channel) return;
        try { if (await channel.CheckAsync(ct) is { } l && Version.Parse(l.Version) > LauncherVersion) NewLauncher = l; }
        catch (Exception e) when (e is not OperationCanceledException) { Log("Канал лаунчера: " + e.Message); }
    }

    /// <summary>When it returns, the new launcher is already open and this one must exit.</summary>
    public async Task UpdateLauncherAsync(IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        if (NewLauncher is not { } l || OwnExe is not { } exe) throw new InvalidOperationException("Новой версии лаунчера нет.");
        string file = await LauncherChannel!.DownloadAsync(l, progress, ct);
        Log($"Устанавливаю лаунчер {l.Version}");
        await new SelfUpdate(exe, LauncherDir).InstallAsync(file, l, StartArguments, ct);
        Log($"Лаунчер {l.Version} открылся");
    }

    public void ConfirmLauncherUpdate(string? token, string? parent)
    {
        if (OwnExe is { } exe) new SelfUpdate(exe, LauncherDir).Confirm(token, parent);
    }
    public async Task<string> RollbackAsync(CancellationToken ct)
    {
        RequireChannel();
        EnsureGameClosed(GameDir);
        string v;
        try { v = await Service(GameDir).RollbackAsync(ct); }
        finally { local = null; }
        Log("Откат на " + v);
        return v;
    }

    public async Task<PreparedMinecraft> PrepareAsync(IProgress<string>? progress, CancellationToken ct, bool deep = false)
    {
        var r = Release ?? await CheckAsync(ct);
        return await runtime.PrepareAsync(r.Manifest.GameVersion, r.Manifest.Loader, r.Manifest.LoaderVersion, progress, ct, deep);
    }

    public async Task<string> VerifyProfileAsync(CancellationToken ct = default)
    {
        var r = (VerifiedServerChannel || IsHostedPreview) ? await CheckAsync(ct) : Release ?? await CheckAsync(ct);
        if (ServerPlayHold is { } hold) throw new InvalidOperationException(hold);
        string game = GameDir;
        RequireStandaloneProfile(game);
        EnsureGameClosed(game);
        var updater = Service(game).Updater;
        using var active = updater.Lock();
        if (updater.State?.PackVersion != r.Manifest.PackVersion ||
            !(await updater.PlanAsync(r.Manifest, false, ct)).UpToDate)
            throw new InvalidOperationException("Сначала установите или восстановите подписанную версию сборки.");
        if (IsHostedPreview) await HostedPreviewPolicy.VerifyInstalledAsync(r,game,ct);
        return game;
    }

    // Never accept credentials from the CLI/config.
    public async Task<int> PlayAsync(IProgress<string>? progress, CancellationToken ct)
    {
        RequireChannel();
        string game = GameDir;
        RequireStandaloneProfile(game);
        EnsureGameClosed(game);
        var r = (VerifiedServerChannel || IsHostedPreview) ? await CheckAsync(ct) : Release ?? await CheckAsync(ct);
        if (ServerPlayHold is { } hold) throw new InvalidOperationException(hold);
        var updater = Service(game).Updater;
        if (updater.State?.PackVersion != r.Manifest.PackVersion)
            throw new InvalidOperationException("Сначала установите или обновите сборку.");
        // Prevent another updater from replacing mods during preparation and startup.
        using var active = updater.Lock();
        EnsureGameClosed(game);
        if (!(await updater.PlanAsync(r.Manifest, false, ct)).UpToDate)
            throw new InvalidOperationException("Файлы сборки изменились. Нажмите «Проверить и восстановить файлы».");
        if (IsHostedPreview) await HostedPreviewPolicy.VerifyInstalledAsync(r,game,ct);
        if (identity is not { } player) throw new InvalidOperationException("Для запуска войдите: нужен ник и пароль. Обновить сборку можно без входа.");
        var ready = await runtime.PrepareAsync(r.Manifest.GameVersion, r.Manifest.Loader, r.Manifest.LoaderVersion, progress, ct);
        ct.ThrowIfCancellationRequested();
        RefreshMemory(); // for the log line below
        int ram = MaxRamMb;
        Log($"Память игры: {ram} МБ (всего {Memory.TotalMb}, свободно {Memory.FreeMb})");
        progress?.Report("Запускаю Minecraft");
        // Reserve the marker *before* Java starts. If writing the final PID ever fails,
        // the pending marker prevents another launcher from mutating a possibly running game.
        string marker = Marker(game);
        Json.WriteFile(marker, new GameRun(0, 0));
        Process process;
        try { process = await runtime.LaunchAsync(ready, game, player, ram, progress, ct); }
        catch { File.Delete(marker); throw; }
        using (process)
        {
            int pid = process.Id;
            try { Json.WriteFile(marker, new GameRun(pid, process.StartTime.ToUniversalTime().Ticks)); }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                throw new IOException("Процесс Minecraft запущен, но не удалось сохранить его PID. Изменения заблокированы. Закройте игру, затем удалите .falk/running.json в папке игры.");
            }
            Log($"Запущен процесс Minecraft (PID {pid}).");
            return pid;
        }
    }

    sealed record GameRun(int Pid, long StartUtcTicks);
    static string Marker(string game) => Path.Combine(game, ".falk", "running.json");
    /// <summary>What became of the last start. Starting: the process is alive, but there is no window yet.</summary>
    public GameState Game
    {
        get
        {
            try
            {
                if (Json.ReadFile<GameRun>(Marker(GameDir)) is not { Pid: > 0 } run) return GameState.Closed;
                using var p = Process.GetProcessById(run.Pid);
                if (!Same(p, run)) return GameState.Closed;
                return OperatingSystem.IsWindows() && p.MainWindowHandle == 0 ? GameState.Starting : GameState.Open;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return GameState.Closed; }
        }
    }
    /// <summary>What Minecraft or Java wrote about the failure of the last start, if it failed.</summary>
    public string? CrashReport()
    {
        try
        {
            if (Json.ReadFile<GameRun>(Marker(GameDir)) is not { Pid: > 0 } run) return null;
            var since = new DateTime(run.StartUtcTicks, DateTimeKind.Utc);
            string reports = Path.Combine(GameDir, "crash-reports");
            return (Directory.Exists(reports) ? Directory.GetFiles(reports, "crash-*.txt") : []).Concat(Directory.GetFiles(GameDir, "hs_err_pid*.log"))
                .Where(f => File.GetLastWriteTimeUtc(f) > since).MaxBy(File.GetLastWriteTimeUtc);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { return null; }
    }
    static bool Same(Process p, GameRun run) => !p.HasExited && Math.Abs((double)p.StartTime.ToUniversalTime().Ticks - run.StartUtcTicks) < TimeSpan.TicksPerSecond;
    public bool GameRunning { get { try { EnsureGameClosed(GameDir); return false; } catch (InvalidOperationException) { return true; } } }
    static void EnsureGameClosed(string game)
    {
        var run = Json.ReadFile<GameRun>(Marker(game));
        if (run == null) return;
        if (run.Pid < 1) throw new InvalidOperationException("Предыдущий запуск Minecraft не подтверждён. Убедитесь, что игра закрыта, затем удалите .falk/running.json в папке игры.");
        bool same;
        try
        {
            using var p = Process.GetProcessById(run.Pid);
            same = Same(p, run);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return; }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("Не удалось проверить, закрыта ли игра. Закройте Minecraft перед изменением сборки."); }
        if (same) throw new InvalidOperationException("Minecraft уже запущен. Закройте игру перед повторным запуском или обновлением сборки.");
    }

    public void Log(string text)
    {
        lock (logLock)
            File.AppendAllText(Path.Combine(LogDir, DateTime.Now.ToString("yyyy-MM-dd") + ".log"), $"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
    }
}
