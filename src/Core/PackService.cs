namespace Falk.Core;

public sealed record UpdateResult(string PackVersion, int Changed, int Imported, long Downloaded, IReadOnlyList<string> KeptEdits);

/// <summary>The whole "make this folder match the release" flow. The launcher and the command line both use only this.</summary>
public sealed class PackService(HttpClient http, string gameDir, string cacheDir)
{
    public int ParallelDownloads { get; init; } = 6;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Runs under the updater lock before recovery, apply or rollback (e.g. disallow changes while the game runs).</summary>
    public Action? BeforeMutation { get; init; }
    public BlobCache Cache { get; } = new(cacheDir);
    public Updater Updater { get; } = new(gameDir, new BlobCache(cacheDir));

    public async Task<UpdateResult> UpdateAsync(Manifest m, Version launcher, IReadOnlyList<string>? importFrom = null, bool resetConfigs = false,
        IProgress<DownloadProgress>? progress = null, CancellationToken ct = default, bool deep = false)
    {
        if (launcher < Version.Parse(m.MinimumLauncherVersion))
            throw new InvalidOperationException($"Для этой сборки нужен лаунчер {m.MinimumLauncherVersion} или новее");
        Updater.Claim();
        using var _ = Updater.Lock();
        BeforeMutation?.Invoke();
        await Updater.RecoverAsync();
        var plan = await Updater.PlanAsync(m, resetConfigs, ct, deep);
        CheckSpace(plan);
        int imported = importFrom is { Count: > 0 } ? await Cache.ImportFromAsync(importFrom, plan.Needed, ct) : 0;
        long download = plan.Needed.Where(f => !Cache.Has(f)).DistinctBy(f => f.Sha256).Sum(f => f.Size);
        await new Downloader(http, Cache) { Parallel = Math.Clamp(ParallelDownloads, 1, 16), RetryDelay = RetryDelay }.DownloadAsync(plan.Needed, progress, ct);
        await Updater.ApplyAsync(plan, ct);
        if (!plan.UpToDate) Cache.Prune(m.Files.Select(f => f.Sha256).ToHashSet());
        return new(m.PackVersion, plan.Ops.Count, imported, download, plan.KeptEdits);
    }

    public async Task<string> RollbackAsync(CancellationToken ct = default)
    {
        using var _ = Updater.Lock();
        BeforeMutation?.Invoke();
        await Updater.RecoverAsync();
        return await Updater.RollbackAsync(ct);
    }

    void CheckSpace(Plan plan)
    {
        long game = plan.Needed.Sum(f => f.Size), cache = plan.Needed.Where(f => !Cache.Has(f)).Sum(f => f.Size);
        Need(gameDir, game + (SameDrive(gameDir, cacheDir) ? cache : 0));
        Need(cacheDir, cache);

        static bool SameDrive(string a, string b) => Path.GetPathRoot(Path.GetFullPath(a)) == Path.GetPathRoot(Path.GetFullPath(b));
        static void Need(string dir, long bytes)
        {
            long free;
            try { free = new DriveInfo(Path.GetFullPath(dir)).AvailableFreeSpace; }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return; }
            if (bytes > 0 && free < bytes + (256 << 20))
                throw new IOException($"Мало места на диске: нужно {(bytes >> 20) + 256} МБ, свободно {free >> 20} МБ");
        }
    }
}
