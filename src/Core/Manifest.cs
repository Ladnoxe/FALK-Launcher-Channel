using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Falk.Core;

public enum Side { Client, Server, Both }

/// <summary>Enforce: always restored to the published content. Default: written once, then the player's edits win.</summary>
public enum Policy { Enforce, Default }

public enum SourceType { Modrinth, Curseforge, Github, Private }

/// <param name="ProjectId">Modrinth/CurseForge project.</param>
/// <param name="VersionId">Exact Modrinth version id, CurseForge file id or GitHub release tag.</param>
/// <param name="Url">Null only for Private: the file must then already be on the PC (import) .</param>
public sealed record FileSource(SourceType Type, string? ProjectId = null, string? VersionId = null, string? Url = null);

public sealed record PackFile(string Path, long Size, string Sha256, Side Side, Policy Policy, FileSource Source);

/// <param name="Sha256">When set, the file is removed only if its content matches.</param>
public sealed record RemovedFile(string Path, string? Sha256 = null);

public sealed record Manifest
{
    public const int CurrentSchema = 1;
    public required int Schema { get; init; }
    public required string PackId { get; init; }
    public required Side Side { get; init; }
    public required string PackVersion { get; init; }
    public required string GameVersion { get; init; }
    public required string Loader { get; init; }
    public required string LoaderVersion { get; init; }
    public required string MinimumLauncherVersion { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public IReadOnlyList<string> Changelog { get; init; } = [];
    public required IReadOnlyList<PackFile> Files { get; init; }
    public IReadOnlyList<RemovedFile> Removed { get; init; } = [];

    /// <summary>Hosts a file may come from. Loopback is added only by tests and local rehearsal.</summary>
    public static readonly string[] OfficialHosts =
        ["cdn.modrinth.com", "edge.forgecdn.net", "mediafilez.forgecdn.net", "github.com"];

    public static Manifest Parse(ReadOnlySpan<byte> json, IReadOnlyCollection<string>? extraHosts = null)
    {
        var m = Json.Read<Manifest>(json);
        m.Validate(extraHosts ?? []);
        return m;
    }

    public void Validate(IReadOnlyCollection<string> extraHosts)
    {
        if (Schema != CurrentSchema) throw new InvalidDataException($"Версия схемы манифеста {Schema} не поддерживается");
        if (!Version.TryParse(MinimumLauncherVersion, out _)) throw new InvalidDataException("Неверное поле minimumLauncherVersion");
        if (string.IsNullOrWhiteSpace(PackVersion) || PackVersion.Length > 64) throw new InvalidDataException("Неверное поле packVersion");
        // Case-insensitive on every system: one pack has to work on Windows and Linux alike.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Files)
        {
            SafePath.Validate(f.Path);
            if (!seen.Add(f.Path)) throw new InvalidDataException($"Путь повторяется в манифесте: «{f.Path}»");
            if (f.Size < 0) throw new InvalidDataException($"Неверный размер: «{f.Path}»");
            if (!Hashes.IsSha256(f.Sha256)) throw new InvalidDataException($"Неверный SHA-256: «{f.Path}»");
            if (Side != Side.Both && f.Side != Side.Both && f.Side != Side)
                throw new InvalidDataException($"Файл чужой стороны в манифесте: «{f.Path}»");
            CheckUrl(f, extraHosts);
        }
        foreach (string parent in seen.ToArray())
            for (int i = parent.LastIndexOf('/'); i > 0; i = parent.LastIndexOf('/', i - 1))
                if (seen.Contains(parent[..i])) throw new InvalidDataException($"«{parent[..i]}» — и файл, и папка");
        foreach (var r in Removed)
        {
            SafePath.Validate(r.Path);
            if (r.Sha256 != null && !Hashes.IsSha256(r.Sha256)) throw new InvalidDataException($"Неверный SHA-256: «{r.Path}»");
            if (seen.Contains(r.Path)) throw new InvalidDataException($"Файл одновременно ставится и удаляется: «{r.Path}»");
        }
    }

    static void CheckUrl(PackFile f, IReadOnlyCollection<string> extraHosts)
    {
        if (f.Source.Url == null)
        {
            if (f.Source.Type != SourceType.Private) throw new InvalidDataException($"Нет адреса загрузки: «{f.Path}»");
            return;
        }
        if (!Uri.TryCreate(f.Source.Url, UriKind.Absolute, out var u)) throw new InvalidDataException($"Неверный адрес: «{f.Path}»");
        if (u.UserInfo.Length > 0) throw new InvalidDataException($"Логин или токен в адресе: «{f.Path}»");
        bool extra = extraHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase);
        if (u.Scheme != "https" && !(extra && u.IsLoopback)) throw new InvalidDataException($"Загрузка не по HTTPS: «{f.Path}»");
        if (!extra && !OfficialHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException($"Неразрешённый источник {u.Host}: «{f.Path}»");
    }
}

public sealed record NewsItem(string Title, string Text, DateTimeOffset Date);
public sealed record LauncherRelease(string Version, string Url, long Size, string Sha256);

/// <summary>Signed pointer to the current version. Sequence only grows, so an old pointer cannot be replayed.</summary>
public sealed record Latest
{
    public required int Schema { get; init; }
    public required string PackId { get; init; }
    public required string Channel { get; init; }
    public required long Sequence { get; init; }
    public required string PackVersion { get; init; }
    public required string ManifestUrl { get; init; }
    public required string ManifestSha256 { get; init; }
    public DateTimeOffset PublishedAt { get; init; }
    public IReadOnlyList<NewsItem> News { get; init; } = [];
    public LauncherRelease? Launcher { get; init; }
    /// <summary>The owner compared this very release with the real server before publishing it.</summary>
    public bool? ServerVerified { get; init; }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = false,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public static byte[] Write<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T Read<T>(ReadOnlySpan<byte> json)
    {
        if (json.StartsWith("\uFEFF"u8)) json = json[3..];
        try { return JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidDataException("Пустой JSON"); }
        catch (JsonException e) { throw new InvalidDataException("Повреждённый JSON: " + e.Message, e); }
    }

    public static T? ReadFile<T>(string path) where T : class => File.Exists(path) ? Read<T>(File.ReadAllBytes(path)) : null;

    /// <summary>Readers see either the old file or the new one, never half of it.</summary>
    public static void WriteFile<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        using (var s = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            s.Write(Write(value));
            s.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}
