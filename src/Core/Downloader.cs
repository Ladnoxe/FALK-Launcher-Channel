using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace Falk.Core;

/// <summary>Files by their SHA-256. A blob gets its final name only after its hash was checked.</summary>
public sealed class BlobCache(string dir)
{
    public string PathOf(string sha) => Path.Combine(dir, sha[..2], sha);
    public string PartOf(string sha) => PathOf(sha) + ".part";
    public bool Has(PackFile f) => new FileInfo(PathOf(f.Sha256)) is { Exists: true } i && i.Length == f.Size;

    /// <summary>Copies a file in when its content really is <paramref name="sha"/>.</summary>
    public async Task<bool> ImportAsync(string source, string sha, CancellationToken ct = default)
    {
        string dst = PathOf(sha), tmp = dst + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        try
        {
            File.Copy(source, tmp);
            if (await Hashes.OfFileAsync(tmp, ct) != sha) return false;
            File.SetAttributes(tmp, FileAttributes.Normal);
            File.Move(tmp, dst, overwrite: true);
            return true;
        }
        finally { File.Delete(tmp); }
    }

    /// <summary>Finds needed files in folders of an existing install. Those folders are only read.</summary>
    public async Task<int> ImportFromAsync(IEnumerable<string> folders, IEnumerable<PackFile> needed, CancellationToken ct = default)
    {
        var bySize = needed.Where(f => !Has(f)).DistinctBy(f => f.Sha256).ToLookup(f => f.Size);
        int found = 0;
        foreach (string folder in folders.Where(Directory.Exists))
            foreach (string file in Directory.EnumerateFiles(folder, "*",
                         new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            {
                ct.ThrowIfCancellationRequested();
                var wanted = bySize[new FileInfo(file).Length].Where(f => !Has(f)).ToList();
                if (wanted.Count == 0) continue;
                string sha = await Hashes.OfFileAsync(file, ct);
                if (wanted.Any(f => f.Sha256 == sha) && await ImportAsync(file, sha, ct)) found++;
            }
        return found;
    }

    public void Prune(IReadOnlySet<string> keep)
    {
        if (!Directory.Exists(dir)) return;
        foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            if (!keep.Contains(Path.GetFileName(f))) { try { File.Delete(f); } catch (IOException) { } }
    }
}

public sealed record DownloadProgress(int FilesDone, int FilesTotal, long BytesDone, long BytesTotal, double BytesPerSecond, TimeSpan? Eta);

public sealed class Downloader(HttpClient http, BlobCache cache)
{
    public int Parallel { get; init; } = 6;
    public int Attempts { get; init; } = 5;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>No bytes for this long counts as a broken connection.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public static HttpClient CreateHttp() => new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders = { { "User-Agent", "FalkLauncher/0.1" } },
    };

    public async Task DownloadAsync(IReadOnlyCollection<PackFile> files, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var todo = files.Where(f => !cache.Has(f)).DistinctBy(f => f.Sha256).ToList();
        if (todo.Count == 0) return;
        var noUrl = todo.Where(f => f.Source.Url == null).Select(f => f.Path).ToList();
        if (noUrl.Count > 0)
            throw new PrivateFilesMissingException(noUrl);

        long total = todo.Sum(f => f.Size);
        var done = new long[todo.Count];
        int filesDone = 0;
        long start = todo.Sum(f => new FileInfo(cache.PartOf(f.Sha256)) is { Exists: true } i ? Math.Min(i.Length, f.Size) : 0);
        var clock = Stopwatch.StartNew();
        void Report()
        {
            long now = done.Sum();
            double speed = Math.Max(0, now - start) / Math.Max(0.2, clock.Elapsed.TotalSeconds);
            progress?.Report(new(Volatile.Read(ref filesDone), todo.Count, now, total, speed,
                speed > 1 ? TimeSpan.FromSeconds((total - now) / speed) : null));
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var ticker = new Timer(_ => Report(), null, 0, 250);
        await System.Threading.Tasks.Parallel.ForEachAsync(todo.Select((f, i) => (f, i)),
            new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = stop.Token },
            async (x, token) =>
            {
                await OneAsync(x.f, n => Volatile.Write(ref done[x.i], n), token);
                Interlocked.Increment(ref filesDone);
            });
        Report();
    }

    async Task OneAsync(PackFile f, Action<long> at, CancellationToken ct)
    {
        string part = cache.PartOf(f.Sha256), final = cache.PathOf(f.Sha256);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await FetchAsync(f, part, at, ct);
                if (await Hashes.OfFileAsync(part, ct) != f.Sha256)
                {
                    File.Delete(part); // a bad part must never be resumed
                    throw new HashMismatchException(f.Path);
                }
                File.Move(part, final, overwrite: true);
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && attempt < Attempts && IsTransient(e))
            {
                await Task.Delay(RetryDelay * Math.Pow(2, attempt - 1) * (0.75 + Random.Shared.NextDouble() / 2), ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or TimeoutException)
            {
                throw new IOException($"Не удалось скачать «{f.Path}»: {e.Message}", e);
            }
        }
    }

    static bool IsTransient(Exception e) => e switch
    {
        HttpRequestException { StatusCode: { } c } => (int)c >= 500 || c is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout,
        HttpRequestException or TimeoutException or HashMismatchException => true,
        IOException io => !IsDiskFull(io),
        _ => false,
    };

    static bool IsDiskFull(IOException e) => (e.HResult & 0xFFFF) is 0x70 or 0x27 || (OperatingSystem.IsLinux() && e.HResult == 28);

    async Task FetchAsync(PackFile f, string part, Action<long> at, CancellationToken ct)
    {
        long have = new FileInfo(part) is { Exists: true } i ? i.Length : 0;
        if (have > f.Size) { File.Delete(part); have = 0; }
        at(have);
        if (have == f.Size && have > 0) return;

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, f.Source.Url);
            if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            res.EnsureSuccessStatusCode();
            // A server that ignores Range answers 200 with the whole file: start over.
            bool resumed = res.StatusCode == HttpStatusCode.PartialContent && res.Content.Headers.ContentRange?.From == have;
            if (!resumed)
            {
                if (res.StatusCode == HttpStatusCode.PartialContent) { File.Delete(part); throw new IOException("Сервер вернул не ту часть файла"); }
                have = 0;
            }
            await using var input = await res.Content.ReadAsStreamAsync(stall.Token);
            await using var output = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1);
            byte[] buf = new byte[1 << 17];
            int n;
            while ((n = await input.ReadAsync(buf, stall.Token)) > 0)
            {
                stall.CancelAfter(StallTimeout);
                have += n;
                if (have > f.Size)
                {
                    output.SetLength(0);
                    throw new HashMismatchException(f.Path);
                }
                await output.WriteAsync(buf.AsMemory(0, n), ct);
                at(have);
            }
            if (have != f.Size) throw new IOException("Соединение оборвалось");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Сервер перестал отвечать"); }
    }
}

public sealed class HashMismatchException(string path) : Exception($"SHA-256 не совпал: «{path}». Файл не установлен.");

public sealed class PrivateFilesMissingException(IReadOnlyList<string> paths)
    : Exception("Этих файлов нет в открытом доступе, их нужно импортировать из существующей сборки: " + string.Join(", ", paths))
{
    public IReadOnlyList<string> Paths { get; } = paths;
}
