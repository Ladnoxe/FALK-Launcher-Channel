namespace Falk.Core;

public sealed record PackSettings
{
    public string PackId { get; init; } = "genesis";
    public string Channel { get; init; } = "stable";
    public required string LatestUrl { get; init; }
    public required IReadOnlyList<string> TrustedKeys { get; init; }
    /// <summary>Hosts besides the official ones, such as a private file server.</summary>
    public IReadOnlyList<string> ExtraHosts { get; init; } = [];
}

public sealed record Release(Latest Latest, Manifest Manifest, bool FromCache);

/// <summary>Fetches the signed pointer and the manifest it names, and remembers the newest one seen.</summary>
public sealed class PackClient(HttpClient http, PackSettings settings, string dataDir)
{
    sealed record Seen(long Sequence, string PayloadSha256);
    readonly TrustedKeys keys = new(settings.TrustedKeys);
    string Dir => Path.Combine(dataDir, "channel", settings.PackId + "-" + settings.Channel);

    public async Task<Release> CheckAsync(CancellationToken ct = default)
    {
        byte[] envelope;
        try
        {
            (envelope, _) = await SignedPointer.NewestAsync(http, SignedPointer.For(settings.LatestUrl),
                e => ReadLatest(keys.Open(Signing.LatestPurpose, e)), l => l.Sequence, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or IOException)
        {
            return Cached() ?? throw new IOException("Нет связи с сервером обновлений", e);
        }
        byte[] payload = keys.Open(Signing.LatestPurpose, envelope);
        var latest = ReadLatest(payload);

        string seenFile = Path.Combine(Dir, "seen.json");
        var seen = Json.ReadFile<Seen>(seenFile);
        string sha = Hashes.Of(payload);
        if (seen != null && (latest.Sequence < seen.Sequence || latest.Sequence == seen.Sequence && sha != seen.PayloadSha256))
            throw new SecurityException("Сервер отдал старый указатель версии. Обновление остановлено.");

        byte[] manifestBytes, sig;
        try
        {
            manifestBytes = await SignedPointer.GetAsync(http, latest.ManifestUrl, ct);
            sig = await SignedPointer.GetAsync(http, latest.ManifestUrl + ".sig", ct);
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or IOException)
        {
            return Cached() ?? throw new IOException("Не удалось скачать список файлов сборки", e);
        }
        var manifest = OpenManifest(latest, manifestBytes, sig);

        Directory.CreateDirectory(Dir);
        File.WriteAllBytes(Path.Combine(Dir, "manifest.json"), manifestBytes);
        File.WriteAllBytes(Path.Combine(Dir, "manifest.json.sig"), sig);
        File.WriteAllBytes(Path.Combine(Dir, "latest.json"), envelope);
        Json.WriteFile(seenFile, new Seen(latest.Sequence, sha));
        return new(latest, manifest, false);
    }

    /// <summary>Last good release, verified again: files on disk are not trusted either.</summary>
    Release? Cached()
    {
        try
        {
            var payload = keys.Open(Signing.LatestPurpose, File.ReadAllBytes(Path.Combine(Dir, "latest.json")));
            var latest = ReadLatest(payload);
            var seen = Json.ReadFile<Seen>(Path.Combine(Dir, "seen.json"));
            if (seen != null && (latest.Sequence < seen.Sequence || latest.Sequence == seen.Sequence && Hashes.Of(payload) != seen.PayloadSha256))
                return null;
            return new(latest, OpenManifest(latest, File.ReadAllBytes(Path.Combine(Dir, "manifest.json")),
                File.ReadAllBytes(Path.Combine(Dir, "manifest.json.sig"))), true);
        }
        catch (Exception e) when (e is IOException or SecurityException or InvalidDataException) { return null; }
    }

    Latest ReadLatest(byte[] payload)
    {
        var l = Json.Read<Latest>(payload);
        if (l.Schema != Manifest.CurrentSchema) throw new InvalidDataException("Нужна новая версия лаунчера");
        if (l.PackId != settings.PackId || l.Channel != settings.Channel) throw new SecurityException("Указатель от другой сборки или канала");
        return l;
    }

    Manifest OpenManifest(Latest latest, byte[] bytes, byte[] sig)
    {
        keys.Verify(Signing.ManifestPurpose, bytes, Json.Read<Signature>(sig));
        if (Hashes.Of(bytes) != latest.ManifestSha256) throw new SecurityException("Манифест не тот, на который указывает latest.json");
        var m = Manifest.Parse(bytes, settings.ExtraHosts);
        if (m.PackId != latest.PackId || m.PackVersion != latest.PackVersion || m.Side != Side.Client)
            throw new SecurityException("Манифест от другой сборки, версии или стороны");
        return m;
    }
}
