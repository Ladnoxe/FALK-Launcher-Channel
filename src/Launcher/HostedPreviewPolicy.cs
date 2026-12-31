using System.Security.Cryptography;
using System.Text;
using Falk.Core;

namespace Falk.Launcher;

/// <summary>Test entry is open for two kinds of release: the first, independently checked journal6 projection pinned below, and any later
/// one whose signed pointer says the owner compared it with the real server. So a new modpack does not need a new launcher.
/// Other signed previews still download and update. This does not attest the current server root, authentication, or an actual multiplayer connection.</summary>
public static class HostedPreviewPolicy
{
    public const string Version = "V21.6-noAM-preview";
    public const string ManifestSha256 = "468e8569ccb0004b9259b61ff78986dc70eaa954d2c3d1ef563ac491ebec3764";
    public const string Journal6JarDigest = "c618a944937c8fa11708b224edd05e361237b4831a82fed0c276f12c6cd220cd";
    public const string CasSha = "05866644a3116dffe3cb78f768a843056d39ab1f9e7df3d9da5807a19e02e15a";
    public const string ThunderSha = "57f40c5c7802de744e5f1dac48c24d73bfc6a1e515d3c398fe3ab5ae32ae8aba";
    public static IReadOnlyList<PackFile> Jars(Manifest m) => m.Files
        .Where(f => f.Path.StartsWith("mods/", StringComparison.Ordinal) && f.Path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
        .OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
    static bool IsPinned(Latest l) => l.ManifestSha256==ManifestSha256;
    public static bool CanTest(ChannelConfig channel, Release? release)
    {
        var trusted=PilotStartup.PreviewConfig;
        if (release is not { FromCache:false } r || channel.Pack.LatestUrl!=trusted.Pack.LatestUrl ||
            channel.Pack.PackId!=trusted.Pack.PackId || channel.Pack.Channel!=trusted.Pack.Channel ||
            !channel.Pack.TrustedKeys.SequenceEqual(trusted.Pack.TrustedKeys) ||
            channel.Pack.ExtraHosts.Count!=0 || channel.ServerHost!=trusted.ServerHost || channel.ServerPort!=trusted.ServerPort ||
            r.Latest.Channel!=trusted.Pack.Channel || r.Latest.PackId!=trusted.Pack.PackId || r.Latest.Sequence<1 ||
            !IsPinned(r.Latest) && r.Latest.ServerVerified!=true || r.Latest.PackVersion!=r.Manifest.PackVersion ||
            r.Manifest.GameVersion!="1.21.1" || !string.Equals(r.Manifest.Loader,"neoforge",StringComparison.OrdinalIgnoreCase) ||
            r.Manifest.LoaderVersion!="21.1.268" || r.Manifest.Files.Any(f=>f.Source.Url==null)) return false;
        var jars=Jars(r.Manifest);
        return jars.Count>0 && jars.All(f=>f.Path.Split('/').Length==2 &&
            !f.Path.Contains("automodpack",StringComparison.OrdinalIgnoreCase) &&
            !f.Path.Contains("passwordgate",StringComparison.OrdinalIgnoreCase)) &&
            (!IsPinned(r.Latest) || r.Manifest.PackVersion==Version && r.Manifest.Files.Count==264 && jars.Count==158 &&
            jars.Any(f=>f.Path=="mods/create-all-scripted-2.2.2.jar" && f.Sha256==CasSha) &&
            jars.Any(f=>f.Path=="mods/thunderclash-1.6.1.jar" && f.Sha256==ThunderSha));
    }

    public sealed record JarRecord(string Path,long Size,string Sha1);
    public static string Digest(IEnumerable<JarRecord> jars) =>
        Hashes.Of(Encoding.UTF8.GetBytes(string.Join("\n",jars.Select(f=>$"{f.Path}\t{f.Size}\t{f.Sha1}").Order(StringComparer.Ordinal))));

    /// <summary>Independent SHA1 projection comparison + per-file signed SHA256 verification. No game process, account or remote server.</summary>
    public static async Task VerifyInstalledAsync(Release r,string game,CancellationToken ct)
    {
        bool pinned=IsPinned(r.Latest);
        var jars=Jars(r.Manifest); var names=jars.Select(f=>f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(pinned && jars.Count!=158)throw new InvalidDataException("Неверное количество проверенных JAR пилота.");
        var mods=new DirectoryInfo(Path.Combine(game,"mods"));
        if(!mods.Exists || mods.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            mods.EnumerateDirectories().Any())
            throw new InvalidDataException("Для пробного входа нужна отдельная папка mods без ссылок и вложенных каталогов.");
        var actual=mods.EnumerateFiles().Where(f=>f.Name.EndsWith(".jar",StringComparison.OrdinalIgnoreCase)).ToList();
        if(actual.Count!=jars.Count || actual.Any(f=>f.Attributes.HasFlag(FileAttributes.ReparsePoint)||!names.Contains("mods/"+f.Name)))
            throw new InvalidDataException("Лишние или отсутствующие JAR. Используйте отдельный профиль FALK Preview.");
        var results=new List<JarRecord>(); byte[] bytes=new byte[131072];
        foreach(var f in jars)
        {
            ct.ThrowIfCancellationRequested();
            var path=SafePath.Resolve(game,f.Path);
            using var h1=IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            using var h256=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,bytes.Length,true);
            long count=0; int n;
            while((n=await stream.ReadAsync(bytes,ct))>0)
            { count+=n;h1.AppendData(bytes.AsSpan(0,n));h256.AppendData(bytes.AsSpan(0,n)); }
            if(count!=f.Size || Convert.ToHexStringLower(h256.GetHashAndReset())!=f.Sha256)
                throw new InvalidDataException("Не совпадает подписанный JAR: "+f.Path);
            results.Add(new(f.Path,count,Convert.ToHexStringLower(h1.GetHashAndReset())));
        }
        if(pinned && Digest(results)!=Journal6JarDigest)
            throw new InvalidDataException("Проверенный состав 158 JAR отличается от принятого клиентского снимка journal6. Пробный вход остановлен.");
    }
}
