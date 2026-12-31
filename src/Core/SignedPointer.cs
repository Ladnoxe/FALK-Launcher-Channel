using System.Net.Http.Headers;

namespace Falk.Core;

/// <summary>
/// Reads one small signed file from a GitHub branch. The raw CDN may keep serving an older copy for several minutes, and its short
/// address was seen returning another branch, so the same file of the same repository is asked for in two independent ways and
/// the newest correctly signed answer wins. An address never makes an answer trusted: only the signature does.
/// </summary>
public static class SignedPointer
{
    const int MaxBytes = 8 << 20;
    /// <summary>After the first good answer the other source gets this long to show a newer one.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);

    /// <summary>First: asked together. Fallback: only when none of them gave a valid answer.</summary>
    public sealed record Sources(IReadOnlyList<string> First, IReadOnlyList<string> Fallback);

    public static Sources For(string url)
    {
        if (Parse(url) is not { } g) return new([url], []);
        string path = $"{g.Owner}/{g.Repo}";
        return new(
            [$"https://raw.githubusercontent.com/{path}/refs/heads/{g.Branch}/{g.File}", $"https://api.github.com/repos/{path}/contents/{g.File}?ref={g.Branch}"],
            [$"https://raw.githubusercontent.com/{path}/{g.Branch}/{g.File}"]);
    }

    /// <summary>Release files of the very repository the pointer lives in.</summary>
    public static string? ReleasePrefix(string url) => Parse(url) is { } g ? $"https://github.com/{g.Owner}/{g.Repo}/releases/download/" : null;

    static (string Owner, string Repo, string Branch, string File)? Parse(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https" || !u.IsDefaultPort || u.IdnHost != "raw.githubusercontent.com"
            || u.UserInfo.Length + u.Query.Length + u.Fragment.Length > 0) return null;
        var p = u.AbsolutePath.Trim('/').Split('/').ToList();
        if (p.Count == 6 && p[2] == "refs" && p[3] == "heads") p.RemoveRange(2, 2);
        return p.Count == 4 && p.All(x => x.Length > 0 && x.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) ? (p[0], p[1], p[2], p[3]) : null;
    }

    /// <param name="open">Checks the signature and that the pointer is the expected one; throws otherwise.</param>
    public static async Task<(byte[] Envelope, T Value)> NewestAsync<T>(HttpClient http, Sources sources, Func<byte[], T> open, Func<T, long> sequence, CancellationToken ct)
    {
        var errors = new List<Exception>();
        foreach (var group in new[] { sources.First, sources.Fallback })
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var running = group.Select(url => ReadAsync(url, stop.Token)).ToList();
            var good = new List<(byte[] Envelope, T Value)>();
            while (running.Count > 0)
            {
                var done = await Task.WhenAny(running);
                running.Remove(done);
                try
                {
                    good.Add(await done);
                    stop.CancelAfter(Grace);
                }
                catch (Exception e)
                {
                    ct.ThrowIfCancellationRequested();
                    errors.Add(e);
                }
            }
            if (good.Count == 0) continue;
            var best = good.MaxBy(g => sequence(g.Value));
            if (good.Any(g => sequence(g.Value) == sequence(best.Value) && !g.Envelope.AsSpan().SequenceEqual(best.Envelope)))
                throw new SecurityException("Канал отдал два разных указателя с одним номером. Обновление остановлено.");
            return best;
        }
        // A wrong signature matters more to the player than a missing connection.
        throw errors.FirstOrDefault(e => !IsNetwork(e)) ?? errors[0];

        async Task<(byte[], T)> ReadAsync(string url, CancellationToken token)
        {
            byte[] envelope = await GetAsync(http, url, token);
            return (envelope, open(envelope));
        }
    }

    public static bool IsNetwork(Exception e) => e is HttpRequestException or TimeoutException or IOException or OperationCanceledException;

    public static void CheckTransport(string url)
    {
        var u = new Uri(url);
        if (u.Scheme != "https" && !u.IsLoopback) throw new SecurityException("Указатель или манифест отдаётся не по HTTPS");
    }

    public static async Task<byte[]> GetAsync(HttpClient http, string url, CancellationToken ct)
    {
        CheckTransport(url);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (req.RequestUri!.IdnHost == "api.github.com") req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.raw+json"));
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            res.EnsureSuccessStatusCode();
            await using var s = await res.Content.ReadAsStreamAsync(limit.Token);
            using var ms = new MemoryStream();
            byte[] buf = new byte[1 << 16];
            int n;
            while ((n = await s.ReadAsync(buf, limit.Token)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > MaxBytes) throw new InvalidDataException("Файл обновления подозрительно большой");
            }
            // A connection aborted before any bytes can appear as an empty successful HTTP response.
            // Only a genuinely received nonempty document reaches signature verification.
            if (ms.Length == 0) throw new IOException("Сервер обновлений вернул пустой ответ");
            return ms.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("сервер не ответил за 20 секунд"); }
    }
}
