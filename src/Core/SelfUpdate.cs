using System.Diagnostics;

namespace Falk.Core;

/// <summary>Signed pointer to the current launcher. It lives apart from the modpack: a new pack never needs a new launcher file.</summary>
public sealed record LauncherLatest
{
    public const string Purpose = "falk-launcher-v1", AppId = "falk-launcher", Windows = "win-x64";
    public required int Schema { get; init; }
    public required string App { get; init; }
    public required string Platform { get; init; }
    public required long Sequence { get; init; }
    public required string Version { get; init; }
    public required string Url { get; init; }
    public required long Size { get; init; }
    public required string Sha256 { get; init; }
    public DateTimeOffset PublishedAt { get; init; }
    public IReadOnlyList<string> Notes { get; init; } = [];

    public void Validate(string? releasePrefix)
    {
        if (Schema != 1 || App != AppId || Platform != Windows) throw new SecurityException("Указатель от другой программы или системы");
        if (!System.Version.TryParse(Version, out var v) || v.Build < 0 || Sequence < 1) throw new InvalidDataException("Неверная версия лаунчера в канале");
        if (!Hashes.IsSha256(Sha256) || Size is < 1 or > 1 << 30) throw new InvalidDataException("Неверные данные файла лаунчера в канале");
        if (releasePrefix == null || !Url.StartsWith(releasePrefix, StringComparison.Ordinal) || Url.Contains("..") || Url.Contains('?') || Url.Contains('#'))
            throw new SecurityException("Файл лаунчера лежит не в доверенном репозитории");
    }
}

/// <summary>Reads the launcher's own channel and downloads the file it names.</summary>
public sealed class LauncherClient(HttpClient http, string url, IReadOnlyList<string> trustedKeys, string dir)
{
    sealed record Seen(long Sequence, string PayloadSha256);
    readonly TrustedKeys keys = new(trustedKeys);
    /// <summary>Loopback is only for tests and rehearsals: such an address can never be reached from another PC.</summary>
    string? Prefix => SignedPointer.ReleasePrefix(url) ?? (new Uri(url) is { IsLoopback: true } u ? u.GetLeftPart(UriPartial.Authority) + "/" : null);
    string SeenFile => Path.Combine(dir, "seen.json");

    /// <summary>Null when no launcher channel has been published yet.</summary>
    public async Task<LauncherLatest?> CheckAsync(CancellationToken ct = default)
    {
        LauncherLatest latest;
        string sha = "";
        try
        {
            (byte[] envelope, latest) = await SignedPointer.NewestAsync(http, SignedPointer.For(url), Open, l => l.Sequence, ct);
            sha = Hashes.Of(keys.Open(LauncherLatest.Purpose, envelope));
        }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
        var seen = Json.ReadFile<Seen>(SeenFile);
        if (seen != null && (latest.Sequence < seen.Sequence || latest.Sequence == seen.Sequence && sha != seen.PayloadSha256))
            throw new SecurityException("Канал лаунчера отдал старый указатель");
        Json.WriteFile(SeenFile, new Seen(latest.Sequence, sha));
        return latest;
    }

    LauncherLatest Open(byte[] envelope)
    {
        var l = Json.Read<LauncherLatest>(keys.Open(LauncherLatest.Purpose, envelope));
        l.Validate(Prefix);
        return l;
    }

    /// <summary>Resumes a broken download. The file gets its final name only after SHA-256 matched.</summary>
    public async Task<string> DownloadAsync(LauncherLatest l, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        l.Validate(Prefix);
        var cache = new BlobCache(Path.Combine(dir, "files"));
        await new Downloader(http, cache).DownloadAsync([new("launcher", l.Size, l.Sha256, Side.Client, Policy.Enforce, new(SourceType.Github, Url: l.Url))], progress, ct);
        cache.Prune(new HashSet<string> { l.Sha256 });
        return cache.PathOf(l.Sha256);
    }
}

/// <summary>
/// Replaces the running EXE. Windows lets a running file be renamed but not overwritten, so: the new file is verified next to the old one,
/// the two change places in one step, the new one starts and must report that its window opened. Otherwise the old file returns.
/// </summary>
public sealed class SelfUpdate(string exe, string dir)
{
    public const string TokenOption = "--update-token", ParentOption = "--update-parent";
    sealed record Failed(string Sha256);
    readonly string exe = Path.GetFullPath(exe);
    public TimeSpan ConfirmTimeout { get; init; } = TimeSpan.FromSeconds(90);
    public string Backup => Path.Combine(Path.GetDirectoryName(exe)!, Path.GetFileNameWithoutExtension(exe) + ".previous" + Path.GetExtension(exe));
    string Fresh => exe + ".new";
    string FailedFile => Path.Combine(dir, "failed.json");
    string ConfirmFile(string token) => Path.Combine(dir, "confirm-" + token);

    /// <summary>This exact file was already tried here and rolled back; it is not tried again by itself.</summary>
    public bool HasFailed(LauncherLatest l) => Json.ReadFile<Failed>(FailedFile)?.Sha256 == l.Sha256;

    public static Version? FileVersion(string path) =>
        FileVersionInfo.GetVersionInfo(path) is { FileVersion: { } v } && Version.TryParse(v, out var p) ? new(p.Major, p.Minor, Math.Max(0, p.Build)) : null;

    /// <summary>Returns only when the new launcher is running and has confirmed itself; the caller must then exit.</summary>
    public async Task InstallAsync(string file, LauncherLatest l, IReadOnlyList<string> args, CancellationToken ct = default)
    {
        Directory.CreateDirectory(dir);
        FileStream guard;
        try { guard = new FileStream(Path.Combine(dir, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new InvalidOperationException("Лаунчер уже обновляется в другом окне"); }
        using var _ = guard;
        try
        {
            File.Copy(file, Fresh, overwrite: true);
            if (new FileInfo(Fresh).Length != l.Size || await Hashes.OfFileAsync(Fresh, ct) != l.Sha256) throw new HashMismatchException(Path.GetFileName(exe));
            // Otherwise a wrongly labelled file would be "updated" again at every start.
            if (FileVersion(Fresh) != Version.Parse(l.Version)) throw new InvalidDataException("Версия файла лаунчера не совпадает с объявленной в канале");
            ct.ThrowIfCancellationRequested();
            File.Delete(Backup);
        }
        catch (Exception e)
        {
            TryDelete(Fresh);
            if (e is UnauthorizedAccessException) throw new IOException($"Нет прав на запись в папку лаунчера «{Path.GetDirectoryName(exe)}». Перенесите EXE в свою папку.", e);
            throw;
        }

        string token = Guid.NewGuid().ToString("N");
        Process? child = null;
        try
        {
            File.Replace(Fresh, exe, Backup, ignoreMetadataErrors: true);
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
            foreach (string a in args) start.ArgumentList.Add(a);
            foreach (string a in new[] { TokenOption, token, ParentOption, Environment.ProcessId.ToString() }) start.ArgumentList.Add(a);
            child = Process.Start(start) ?? throw new IOException("новая версия не запустилась");
            var until = Stopwatch.StartNew();
            while (!File.Exists(ConfirmFile(token)))
            {
                if (child.HasExited) throw new IOException($"новая версия сразу закрылась (код {child.ExitCode})");
                if (until.Elapsed > ConfirmTimeout) throw new TimeoutException("новая версия не открылась вовремя");
                await Task.Delay(100, CancellationToken.None);
            }
            TryDelete(ConfirmFile(token));
            TryDelete(FailedFile);
        }
        catch (Exception e)
        {
            if (child is { HasExited: false }) { child.Kill(); child.WaitForExit(10_000); }
            await RestoreAsync();
            TryDelete(ConfirmFile(token));
            Json.WriteFile(FailedFile, new Failed(l.Sha256));
            throw new IOException($"Лаунчер {l.Version} не установлен: {e.Message}. Возвращена прежняя версия.", e);
        }
        finally { child?.Dispose(); }
    }

    async Task RestoreAsync()
    {
        for (int i = 0; File.Exists(Backup); i++)
        {
            // Windows may hold the closed program's file for a moment longer.
            try { File.Move(Backup, exe, overwrite: true); break; }
            catch (Exception e) when (i < 50 && e is (IOException or UnauthorizedAccessException)) { await Task.Delay(100); }
        }
        TryDelete(Fresh);
    }

    /// <summary>Called by the new launcher after its window has opened.</summary>
    public void Confirm(string? token, string? parent)
    {
        bool updated = Guid.TryParseExact(token, "N", out var id);
        if (updated)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(ConfirmFile(id.ToString("N")), "ok");
        }
        if (!File.Exists(Backup)) return;
        _ = Task.Run(async () =>
        {
            // The previous launcher still owns its file until it has exited.
            if (updated && int.TryParse(parent, out int pid))
                try { using var p = Process.GetProcessById(pid); await p.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromMinutes(1)).Token); }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or OperationCanceledException) { }
            for (int i = 0; i < 50 && !TryDelete(Backup); i++) await Task.Delay(100);
        });
    }

    static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
