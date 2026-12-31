using System.Collections.Concurrent;
using System.Globalization;

namespace Falk.Core;

public sealed record InstalledFile(string Sha256, Policy Policy);

/// <summary>What the launcher itself put into the game folder. Anything else there belongs to the player.</summary>
public sealed record InstallState(string PackVersion, SortedDictionary<string, InstalledFile> Files);

public enum OpKind { Put, Delete }

/// <param name="OldSha">Content being replaced or removed. Null when the path was free.</param>
public sealed record Op(OpKind Kind, string Path, string? NewSha, string? OldSha, Policy Policy);

public sealed record Plan(InstallState Target, IReadOnlyList<Op> Ops, IReadOnlyList<PackFile> Needed, IReadOnlyList<string> KeptEdits)
{
    public bool UpToDate => Ops.Count == 0;
}

public sealed record Transaction(string Id, InstallState? From, InstallState To, IReadOnlyList<Op> Ops);

/// <summary>
/// Layout of {game}/.falk: owner.json (this folder is ours), state.json, journal.json (exists only while files are being
/// replaced), tx/{id}/new (staged), tx/{id}/old (previous files, used by undo and rollback), tx/{id}/record.json (finished).
/// </summary>
public sealed class Updater
{
    const int KeepHistory = 2;
    readonly string game, meta;
    readonly BlobCache cache;
    readonly HashCache hashes;

    /// <summary>Test hook: runs before every file operation of a transaction.</summary>
    public Action<int>? BeforeOp { get; set; }

    public Updater(string gameDir, BlobCache cache)
    {
        game = Path.GetFullPath(gameDir);
        meta = Path.Combine(game, ".falk");
        this.cache = cache;
        hashes = new(Path.Combine(meta, "hashes.json"));
    }

    string StateFile => Path.Combine(meta, "state.json");
    string JournalFile => Path.Combine(meta, "journal.json");
    string TxDir(string id) => Path.Combine(meta, "tx", id);

    public InstallState? State => Json.ReadFile<InstallState>(StateFile);
    public bool HasPrevious => LastRecord() is { From: not null };

    /// <summary>Marks an empty or new folder as managed. A folder with someone's game in it is refused: that is how the live V21 stays untouched.</summary>
    public void Claim()
    {
        string owner = Path.Combine(meta, "owner.json");
        if (File.Exists(owner)) return;
        if (Directory.Exists(game) && Directory.EnumerateFileSystemEntries(game).Any())
            throw new InvalidOperationException($"В папке «{game}» уже есть игра, которую ставил не этот лаунчер. Выберите пустую папку.");
        Json.WriteFile(owner, new { app = "FalkLauncher", createdAt = DateTimeOffset.UtcNow });
    }

    /// <summary>One updater per game folder at a time.</summary>
    public IDisposable Lock()
    {
        if (!File.Exists(Path.Combine(meta, "owner.json"))) throw new InvalidOperationException($"Папка «{game}» не принадлежит лаунчеру");
        try { return new FileStream(Path.Combine(meta, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new InvalidOperationException("Эту папку уже обновляет другой экземпляр лаунчера"); }
    }

    /// <param name="resetConfigs">Also overwrite configs the player edited.</param>
    /// <param name="deep">Read every file again instead of trusting its unchanged size and time.</param>
    public async Task<Plan> PlanAsync(Manifest m, bool resetConfigs = false, CancellationToken ct = default, bool deep = false)
    {
        var prev = State;
        var prevFiles = new Dictionary<string, InstalledFile>(prev?.Files ?? [], SafePath.Comparer);
        var wanted = m.Files.ToDictionary(f => f.Path, SafePath.Comparer);
        var removed = m.Removed.ToDictionary(r => r.Path, SafePath.Comparer);

        var local = new ConcurrentDictionary<string, string?>(SafePath.Comparer);
        await Parallel.ForEachAsync(wanted.Keys.Concat(prevFiles.Keys).Concat(removed.Keys).Distinct(SafePath.Comparer), ct, async (p, token) =>
        {
            string full = SafePath.Resolve(game, p);
            if (Directory.Exists(full)) throw new IOException($"Вместо файла «{p}» лежит папка");
            local[p] = File.Exists(full) ? await hashes.GetAsync(full, "sha256", deep, () => Hashes.OfFileAsync(full, token)) : null;
        });
        if (Directory.Exists(meta)) hashes.Save(); // never create our folder inside someone else's game

        var ops = new List<Op>();
        var needed = new List<PackFile>();
        var kept = new List<string>();
        var target = new SortedDictionary<string, InstalledFile>(StringComparer.Ordinal);
        foreach (var f in m.Files)
        {
            string? now = local[f.Path];
            string installed = f.Sha256;
            if (now != f.Sha256)
            {
                string? was = prevFiles.GetValueOrDefault(f.Path)?.Sha256;
                if (now == null || f.Policy == Policy.Enforce || now == was || resetConfigs)
                {
                    ops.Add(new(OpKind.Put, f.Path, f.Sha256, now, f.Policy));
                    needed.Add(f);
                }
                else
                {
                    kept.Add(f.Path);
                    installed = was ?? f.Sha256;
                }
            }
            target[f.Path] = new(installed, f.Policy);
        }
        foreach (var (path, was) in prevFiles)
            if (!wanted.ContainsKey(path) && local[path] is { } now && (was.Policy == Policy.Enforce || now == was.Sha256))
                ops.Add(new(OpKind.Delete, path, null, now, was.Policy));
        foreach (var r in m.Removed)
            if (local[r.Path] is { } now && (r.Sha256 == null || r.Sha256 == now) && !ops.Any(o => SafePath.Comparer.Equals(o.Path, r.Path)))
                ops.Add(new(OpKind.Delete, r.Path, null, now, Policy.Enforce));
        return new(new(m.PackVersion, target), ops, needed, kept);
    }

    /// <summary>All blobs must be in the cache. Either every operation happens or none does.</summary>
    public async Task ApplyAsync(Plan plan, CancellationToken ct = default)
    {
        await RunAsync(plan.Target, plan.Ops, sha => cache.PathOf(sha), ct);
        PruneHistory();
    }

    // Called while holding the updater lock. Use 100 ns timestamps and advance past
    // existing IDs even if the clock moves backward. Legacy 17-digit IDs remain sortable.
    string NextTransactionId()
    {
        const string format = "yyyyMMddHHmmssfffffff";
        var time = DateTime.UtcNow;
        string parent = Path.Combine(meta, "tx");
        if (Directory.Exists(parent))
            foreach (var d in Directory.EnumerateDirectories(parent))
            {
                var id = Path.GetFileName(d);
                if (id.Length is 17 or 21 && DateTime.TryParseExact(id.PadRight(21, '0'), format,
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var previous)
                    && time <= previous) time = previous.AddTicks(1);
            }
        string next = time.ToString(format, CultureInfo.InvariantCulture);
        if (Directory.Exists(TxDir(next))) throw new IOException("Не удалось создать уникальный журнал обновления");
        return next;
    }

    async Task RunAsync(InstallState to, IReadOnlyList<Op> ops, Func<string, string> blob, CancellationToken ct)
    {
        if (File.Exists(JournalFile)) throw new InvalidOperationException("Прошлое обновление не завершено, нужен запуск восстановления");
        if (ops.Count == 0) { Json.WriteFile(StateFile, to); return; }

        var tx = new Transaction(NextTransactionId(), State, to, ops);
        string dir = TxDir(tx.Id), fresh = Path.Combine(dir, "new"), old = Path.Combine(dir, "old");
        Directory.CreateDirectory(fresh);
        Directory.CreateDirectory(old);
        try
        {
            for (int i = 0; i < ops.Count; i++)
                if (ops[i].NewSha is { } sha)
                    await StageAsync(blob(sha), Path.Combine(fresh, i.ToString()), sha, ops[i].Path, ct);
            foreach (var op in ops) EnsureNotInUse(op);
            ct.ThrowIfCancellationRequested();
        }
        catch { Directory.Delete(dir, true); throw; }

        // From here the change is not cancellable: it finishes or is undone.
        Json.WriteFile(JournalFile, tx);
        try
        {
            for (int i = 0; i < ops.Count; i++)
            {
                BeforeOp?.Invoke(i);
                string target = SafePath.Resolve(game, ops[i].Path);
                if (File.Exists(target))
                {
                    File.SetAttributes(target, FileAttributes.Normal);
                    File.Move(target, Path.Combine(old, i.ToString()));
                }
                if (ops[i].Kind == OpKind.Put)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(Path.Combine(fresh, i.ToString()), target);
                }
            }
            Json.WriteFile(StateFile, to);
            File.Move(JournalFile, Path.Combine(dir, "record.json")); // the commit point
        }
        catch (Exception e) when (e is not SimulatedCrash)
        {
            await RecoverAsync();
            throw;
        }
        // A repair is not a version: rollback must skip over it, not bring the damaged files back.
        Directory.Delete(tx.From?.PackVersion == to.PackVersion ? dir : fresh, true);
    }

    static async Task StageAsync(string blob, string dst, string sha, string path, CancellationToken ct)
    {
        await using (var from = new FileStream(blob, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 17, true))
        await using (var to = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 17, true))
        {
            await from.CopyToAsync(to, ct);
            to.Flush(flushToDisk: true);
        }
        if (await Hashes.OfFileAsync(dst, ct) == sha) return;
        File.Delete(blob); // damaged cache entry: the next run downloads it again
        throw new HashMismatchException(path);
    }

    void EnsureNotInUse(Op op)
    {
        string target = SafePath.Resolve(game, op.Path);
        if (!File.Exists(target)) return;
        try { using var _ = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (IOException) { throw new GameRunningException(op.Path); }
    }

    /// <summary>Undoes a half-applied update after a crash or power loss. Safe to run again if it is itself interrupted.</summary>
    public async Task<bool> RecoverAsync()
    {
        var tx = Json.ReadFile<Transaction>(JournalFile);
        if (tx == null) return false;
        string old = Path.Combine(TxDir(tx.Id), "old");
        for (int i = tx.Ops.Count - 1; i >= 0; i--)
        {
            var op = tx.Ops[i];
            string target = SafePath.Resolve(game, op.Path), saved = Path.Combine(old, i.ToString());
            if (File.Exists(saved)) File.Move(saved, target, overwrite: true);
            else if (op.OldSha == null && File.Exists(target) && await Hashes.OfFileAsync(target) == op.NewSha) File.Delete(target);
        }
        if (tx.From != null) Json.WriteFile(StateFile, tx.From); else File.Delete(StateFile);
        File.Delete(JournalFile);
        Directory.Delete(TxDir(tx.Id), true);
        return true;
    }

    /// <summary>Returns the files of the last update to what they were before it.</summary>
    public async Task<string> RollbackAsync(CancellationToken ct = default)
    {
        var last = LastRecord();
        if (last?.From == null) throw new InvalidOperationException("Предыдущей версии для отката нет");
        string old = Path.Combine(TxDir(last.Id), "old");
        var ops = new List<Op>();
        var blobs = new Dictionary<string, string>();
        for (int i = last.Ops.Count - 1; i >= 0; i--)
        {
            var op = last.Ops[i];
            string target = SafePath.Resolve(game, op.Path);
            string? now = File.Exists(target) ? await Hashes.OfFileAsync(target, ct) : null;
            if (op.Policy == Policy.Default && now != op.NewSha) continue; // the player changed it since
            if (op.OldSha == null)
            {
                if (now != null) ops.Add(new(OpKind.Delete, op.Path, null, now, op.Policy));
                continue;
            }
            if (now == op.OldSha) continue;
            blobs[op.OldSha] = Path.Combine(old, i.ToString());
            ops.Add(new(OpKind.Put, op.Path, op.OldSha, now, op.Policy));
        }
        await RunAsync(last.From, ops, sha => blobs[sha], ct);
        // Both the undone update and the undo itself leave history, so another rollback goes one version further back.
        foreach (string id in RecordIds().Where(id => string.CompareOrdinal(id, last.Id) >= 0).ToList()) Directory.Delete(TxDir(id), true);
        return last.From.PackVersion;
    }

    IEnumerable<string> RecordIds() => !Directory.Exists(Path.Combine(meta, "tx")) ? [] :
        Directory.EnumerateDirectories(Path.Combine(meta, "tx")).Where(d => File.Exists(Path.Combine(d, "record.json")))
            .Select(d => Path.GetFileName(d)!).OrderDescending(StringComparer.Ordinal);

    Transaction? LastRecord() => RecordIds().FirstOrDefault() is { } id ? Json.ReadFile<Transaction>(Path.Combine(TxDir(id), "record.json")) : null;

    void PruneHistory()
    {
        foreach (string id in RecordIds().Skip(KeepHistory).ToList()) Directory.Delete(TxDir(id), true);
    }
}

public sealed class GameRunningException(string path) : Exception($"Файл «{path}» занят. Закройте игру и повторите обновление.");

/// <summary>Thrown only by tests to leave a transaction half done, as a power loss would.</summary>
public sealed class SimulatedCrash : Exception;
