using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.ProcessBuilder;
using CmlLib.Core.VersionLoader;

namespace Falk.Core;

/// <summary>A capability created by a successful Prepare. Not a user-supplied command or Java path.</summary>
public sealed class PreparedMinecraft
{
    internal PreparedMinecraft(MinecraftRuntime owner, string java) { Owner = owner; Java = java; }
    internal MinecraftRuntime Owner { get; }
    internal string Java { get; }
    public string ProfileId => MinecraftRuntime.Profile;
}

/// <summary>FALK owns a private engine. No system Java, other launchers, Windows registry edits or game directories are used for installation.</summary>
public sealed class MinecraftRuntime(HttpClient http, string runtimeDir)
{
    internal const string Mc = "1.21.1", Nf = "21.1.268", Profile = "neoforge-" + Nf;
    const string MainClass = "cpw.mods.bootstraplauncher.BootstrapLauncher";
    const string VanillaSha = "46a0d7e24a0c94496e0390bbe6e6c416d1ee16be";
    const string Maven = "https://maven.neoforged.net/releases/net/neoforged/neoforge/" + Nf + "/";
    const string InstallerSha = "6e9da1f350ab34b303ebdec2d446389bd176632d84b61f7ba52eb5a80086c8ff";
    const string VanillaJson = "versions/" + Mc + "/" + Mc + ".json";
    const string ProfileJson = "versions/" + Profile + "/" + Profile + ".json";
    const string InstallerFile = "installer/neoforge-" + Nf + "-installer.jar";
    readonly string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtimeDir));
    readonly HashCache verified = new(Path.Combine(Path.GetFullPath(runtimeDir), "verified.json"));
    bool deep;

    sealed record Blob(string Rel, string Url, long Size, string Hash);
    static Blob FromJson(string rel, JsonElement j) => new(rel, j.GetProperty("url").GetString()!,
        j.GetProperty("size").GetInt64(), j.GetProperty("sha1").GetString()!);
    static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    { "piston-meta.mojang.com","piston-data.mojang.com","libraries.minecraft.net","resources.download.minecraft.net","maven.neoforged.net" };
    static bool Permitted(Uri? u) => u is { Scheme: "https", IsDefaultPort: true, UserInfo: "" } && Hosts.Contains(u.IdnHost);

    internal static void CheckVersions(string mc, string loader, string nf)
    {
        if (mc != Mc || !string.Equals(loader, "neoforge", StringComparison.OrdinalIgnoreCase) || nf != Nf)
            throw new NotSupportedException($"Этот выпуск FALK поддерживает Minecraft {Mc}, NeoForge {Nf}. Обновите лаунчер для другой версии.");
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
            throw new PlatformNotSupportedException("Автоматическая Java этого выпуска доступна для Windows x64 и Linux x64.");
    }

    // All executable-bearing paths are confined to the FALK runtime directory; links/reparse points are refused.
    string Local(string rel)
    {
        if (string.IsNullOrWhiteSpace(rel) || rel.Contains('\\') || rel.Contains(':') ||
            rel.Any(char.IsControl) || rel.Split('/').Any(p => p is "" or "." or ".." || p.EndsWith(' ') || p.EndsWith('.')))
            throw new InvalidDataException("Недопустимый путь файла среды игры.");
        string full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Путь вне среды игры.");
        for (string? p = full; p != null && p.Length >= root.Length; p = Path.GetDirectoryName(p))
        {
            var info = new FileInfo(p);
            if (info.LinkTarget != null || info.Attributes != (FileAttributes)(-1) && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Ссылка в папке среды игры недопустима.");
        }
        return full;
    }

    // Thousands of assets are unchanged between starts: their size and time are enough unless a full check was asked for.
    Task<string> DigestAsync(string path, int hashLen, CancellationToken ct) =>
        verified.GetAsync(path, hashLen == 64 ? "sha256" : "sha1", deep, async () =>
        {
            await Hashes.Gate.WaitAsync(ct);
            try { return await ReadDigestAsync(path, hashLen, ct); }
            finally { Hashes.Gate.Release(); }
        });

    static async Task<string> ReadDigestAsync(string path, int hashLen, CancellationToken ct)
    {
        await using var input = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
        byte[] bytes = hashLen == 64 ? await SHA256.HashDataAsync(input,ct) : await SHA1.HashDataAsync(input,ct);
        return Convert.ToHexStringLower(bytes);
    }

    async Task Fetch(Blob b, CancellationToken ct)
    {
        if (b.Size is < 0 or > 1024L*1024*1024 || b.Hash.Length is not (40 or 64) || !b.Hash.All(char.IsAsciiHexDigit) ||
            !Uri.TryCreate(b.Url,UriKind.Absolute,out var uri) || !Permitted(uri))
            throw new InvalidDataException("Недопустимая запись официального каталога файлов игры.");
        var path = Local(b.Rel);
        if (new FileInfo(path) is { Exists:true } f && f.Length == b.Size && await DigestAsync(path,b.Hash.Length,ct)==b.Hash) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (int attempt=0; ; attempt++)
        {
            string part = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                using var resp = await http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
                resp.EnsureSuccessStatusCode();
                if (!Permitted(resp.RequestMessage?.RequestUri) || resp.Content.Headers.ContentLength is long size && size != b.Size)
                    throw new InvalidDataException("Сервер вернул неожиданный файл: " + b.Rel);
                await using (var src = await resp.Content.ReadAsStreamAsync(timeout.Token))
                await using (var dest = new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true))
                using (var digest = IncrementalHash.CreateHash(b.Hash.Length == 64 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1))
                {
                    var buf = new byte[65536]; long sum=0; int n;
                    while ((n=await src.ReadAsync(buf,timeout.Token))!=0)
                    {
                        if ((sum+=n)>b.Size) throw new InvalidDataException("Превышен размер: "+b.Rel);
                        digest.AppendData(buf,0,n); await dest.WriteAsync(buf.AsMemory(0,n),timeout.Token);
                    }
                    if (sum!=b.Size || Convert.ToHexStringLower(digest.GetHashAndReset())!=b.Hash)
                        throw new InvalidDataException("Контрольная сумма не совпала: " + b.Rel);
                }
                File.Move(part,path,true); return;
            }
            catch (Exception e) when (attempt<2 && !ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException or IOException)
            { await Task.Delay(400*(attempt+1),ct); }
            finally { File.Delete(part); }
        }
    }
    async Task Batch(IEnumerable<Blob> files,string label,IProgress<string>? progress,CancellationToken ct)
    {
        var list=files.DistinctBy(f=>f.Rel,StringComparer.Ordinal).ToArray();
        progress?.Report($"{label}: 0/{list.Length}"); int n=0; long last=Environment.TickCount64;
        await Parallel.ForEachAsync(list,new ParallelOptions{MaxDegreeOfParallelism=8,CancellationToken=ct},async (f,t)=>
        {
            await Fetch(f,t); int i=Interlocked.Increment(ref n); long now=Environment.TickCount64, old=Volatile.Read(ref last);
            if (i==list.Length || now-old>500 && Interlocked.CompareExchange(ref last,now,old)==old)
                progress?.Report($"{label}: {i}/{list.Length}");
        });
    }

    static string Meta(string sha,string file) => $"https://piston-meta.mojang.com/v1/packages/{sha}/{file}";
    async Task<string> Java(IProgress<string>? progress,CancellationToken ct)
    {
        bool win = OperatingSystem.IsWindows();
        var (sha1,sha256,size) = win ?
            ("24da0f69072f1c2a97918923d89e78ff75e0d6d6","35e132734be6c965cb43019e678bf634da142fdede8a1a6e06661c5171bcb7ea",148566) :
            ("475a63d02155bf8b4906be25519e16af6fc66775","233264d5a1a3cf53303d76fe5523d98ce0cf6f965c7dbd9805824ff8b34f5977",83629);
        string dir="java/"+(win?"windows-x64/":"linux-x64/")+sha1+"/";
        string file=dir+"runtime-manifest.json";
        await Fetch(new(file,Meta(sha1,"manifest.json"),size,sha256),ct);
        using var catalog=JsonDocument.Parse(await File.ReadAllBytesAsync(Local(file),ct));
        var entries=catalog.RootElement.GetProperty("files").EnumerateObject().ToArray();
        await Batch(entries.Where(x=>x.Value.GetProperty("type").GetString()=="file")
            .Select(x=>FromJson(dir+x.Name,x.Value.GetProperty("downloads").GetProperty("raw"))),"Java 21",progress,ct);
        foreach(var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            var p=Local(dir+e.Name);
            string? type=e.Value.GetProperty("type").GetString();
            if(type=="directory") Directory.CreateDirectory(p);
            else if(!win && type=="file" && e.Value.TryGetProperty("executable",out var executable) && executable.GetBoolean())
            {
                if(!OperatingSystem.IsWindows()) File.SetUnixFileMode(p,File.GetUnixFileMode(p)|UnixFileMode.UserExecute);
            }
            else if(type=="link")
            {
                // The pinned x64 Linux image uses links for the JDK's legal notices only. Make local copies, no symlinks.
                var target=Path.GetRelativePath(Local(dir.TrimEnd('/')), Path.GetFullPath(Path.Combine(Path.GetDirectoryName(p)!,e.Value.GetProperty("target").GetString()!))).Replace('\\','/');
                if(!e.Name.StartsWith("legal/",StringComparison.Ordinal)||!target.StartsWith("legal/",StringComparison.Ordinal))
                    throw new InvalidDataException("Неожиданная ссылка в каталоге Java.");
                var source=Local(dir+target);
                if(!File.Exists(p)){Directory.CreateDirectory(Path.GetDirectoryName(p)!);File.Copy(source,p);}
            }
        }
        return Local(dir+(win?"bin/java.exe":"bin/java"));
    }

    static bool Applies(JsonElement lib)
    {
        if (!lib.TryGetProperty("rules",out var rules)) return true;
        bool result=false;
        foreach(var rule in rules.EnumerateArray())
        {
            if(rule.TryGetProperty("os",out var os))
            {
                if(os.TryGetProperty("name",out var n) && n.GetString()!=(OperatingSystem.IsWindows()?"windows":"linux")) continue;
                if(os.TryGetProperty("arch",out var a) && a.GetString()!="x86_64" && a.GetString()!="x64") continue;
                if(os.TryGetProperty("version",out var v) && !Regex.IsMatch(Environment.OSVersion.VersionString,v.GetString()!,RegexOptions.None,TimeSpan.FromMilliseconds(100))) continue;
            }
            result=rule.GetProperty("action").GetString()=="allow";
        }
        return result;
    }
    static IEnumerable<Blob> Libraries(JsonElement version) =>
        version.GetProperty("libraries").EnumerateArray().Where(Applies).Select(lib=>
        {
            var a=lib.GetProperty("downloads").GetProperty("artifact");
            return FromJson("libraries/"+a.GetProperty("path").GetString(),a);
        });

    internal static readonly string[] NeoOutputs =
    [
        ProfileJson,
        "libraries/net/neoforged/neoforge/"+Nf+"/neoforge-"+Nf+"-client.jar",
        "libraries/net/neoforged/neoforge/"+Nf+"/neoforge-"+Nf+"-universal.jar",
        "libraries/net/minecraft/client/1.21.1-20240808.144430/client-1.21.1-20240808.144430-extra.jar",
    ];
    async Task<string[]?> OutputHashes(CancellationToken ct)
    {
        var result=new List<string>();
        foreach(var n in NeoOutputs)
        {
            var p=Local(n);
            if(new FileInfo(p) is not {Exists:true,Length:>0}) return null;
            result.Add(await DigestAsync(p,64,ct));
        }
        return result.ToArray();
    }

    async Task Neo(string java,IProgress<string>? progress,CancellationToken ct)
    {
        await Fetch(new(InstallerFile,Maven+"neoforge-"+Nf+"-installer.jar",6992416,InstallerSha),ct);
        // Additional libraries from the version embedded in the SHA256-pinned official installer.
        using (var jar=ZipFile.OpenRead(Local(InstallerFile)))
        using (var s=jar.GetEntry("install_profile.json")!.Open())
        using (var neo=await JsonDocument.ParseAsync(s,cancellationToken:ct))
            await Batch(Libraries(neo.RootElement),"Библиотеки и инструменты NeoForge",progress,ct);
        using (var jar=ZipFile.OpenRead(Local(InstallerFile)))
        using (var s=jar.GetEntry("version.json")!.Open())
        using (var v=await JsonDocument.ParseAsync(s,cancellationToken:ct))
            await Batch(Libraries(v.RootElement),"Среда NeoForge",progress,ct);
        string stamp=Local("installer/verified-"+Nf+".txt");
        if(File.Exists(stamp) && await OutputHashes(ct) is { } current &&
            (await File.ReadAllLinesAsync(stamp,ct)).SequenceEqual(current)) return;
        progress?.Report("Устанавливаю NeoForge "+Nf+" (подготовка клиента)");
        await RunInstallProfile(java,progress,ct);
        if(await OutputHashes(ct) is not {} hashes)
            throw new InvalidDataException("NeoForge не создал все файлы клиента.");
        using var p=JsonDocument.Parse(await File.ReadAllBytesAsync(Local(ProfileJson),ct));
        if(p.RootElement.GetProperty("id").GetString()!=Profile || p.RootElement.GetProperty("inheritsFrom").GetString()!=Mc ||
            p.RootElement.GetProperty("mainClass").GetString()!=MainClass)
            throw new InvalidDataException("NeoForge создал неожиданный профиль запуска.");
        string tmp=stamp+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{await File.WriteAllLinesAsync(tmp,hashes,ct);File.Move(tmp,stamp,true);}finally{File.Delete(tmp);}
    }

    // Use the actual processors, arguments and inputs in the pinned, official install_profile.json.
    // DOWNLOAD_MOJMAPS alone is performed by Fetch: the official Java tool fetches a mutable global
    // manifest even in --offline mode, which breaks behind proxies. We use the exact same mapping bytes.
    async Task RunInstallProfile(string java,IProgress<string>? progress,CancellationToken ct)
    {
        using var bundle=ZipFile.OpenRead(Local(InstallerFile));
        await using var meta=bundle.GetEntry("install_profile.json")!.Open();
        using var doc=await JsonDocument.ParseAsync(meta,cancellationToken:ct);
        var profile=doc.RootElement;
        async Task Extract(string entry,string rel)
        {
            string output=Local(rel),tmp=output+"."+Guid.NewGuid().ToString("N")+".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            try
            {
                await using (var input=bundle.GetEntry(entry)!.Open())
                await using (var target=File.Create(tmp)) await input.CopyToAsync(target,ct);
                File.Move(tmp,output,true);
            }
            finally{File.Delete(tmp);}
        }
        await Extract("version.json",ProfileJson);
        await Extract("data/client.lzma","installer/client.lzma");
        string MavenPath(string coordinate)
        {
            var ext=coordinate.Split('@');var xyz=ext[0].Split(':');
            if(ext.Length>2 || xyz.Length is <3 or >4)throw new InvalidDataException("Неизвестный формат библиотеки NeoForge.");
            var relative="libraries/"+xyz[0].Replace('.','/')+"/"+xyz[1]+"/"+xyz[2]+"/"+xyz[1]+"-"+xyz[2]+(xyz.Length==4?"-"+xyz[3]:"")+"."+(ext.Length==2?ext[1]:"jar");
            return Local(relative);
        }
        string Token(string token)
        {
            if(token=="{SIDE}")return "client";
            if(token=="{MINECRAFT_JAR}")return Local($"versions/{Mc}/{Mc}.jar");
            if(token=="{BINPATCH}")return Local("installer/client.lzma");
            if(token.StartsWith('{') && token.EndsWith('}')) token=profile.GetProperty("data").GetProperty(token[1..^1]).GetProperty("client").GetString()!;
            if(token.StartsWith('[') && token.EndsWith(']'))return MavenPath(token[1..^1]);
            if(!Regex.IsMatch(token,@"^[a-zA-Z0-9_.-]+$"))throw new InvalidDataException("Неизвестный аргумент установки NeoForge.");
            return token;
        }
        var chain=profile.GetProperty("processors").EnumerateArray().Where(p=>!p.TryGetProperty("sides",out var sides)||sides.EnumerateArray().Any(x=>x.GetString()=="client")).ToArray();
        for(int i=0;i<chain.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            var proc=chain[i];
            var args=proc.GetProperty("args").EnumerateArray().Select(a=>a.GetString()!).ToArray();
            if(args.Contains("DOWNLOAD_MOJMAPS"))continue;
            string coord=proc.GetProperty("jar").GetString()!;
            string cp=string.Join(Path.PathSeparator,proc.GetProperty("classpath").EnumerateArray().Select(l=>MavenPath(l.GetString()!)));
            string main;
            using(var tool=ZipFile.OpenRead(MavenPath(coord)))
            using(var reader=new StreamReader(tool.GetEntry("META-INF/MANIFEST.MF")!.Open()))
            {
                var manifest=await reader.ReadToEndAsync(ct);
                main=Regex.Match(manifest,@"(?m)^Main-Class: ([a-zA-Z0-9_.$]+)\r?$").Groups[1].Value;
                if(main.Length==0)throw new InvalidDataException("Инструмент NeoForge без точки входа.");
            }
            progress?.Report($"NeoForge: обработка клиента {i+1}/{chain.Length}");
            var info=new ProcessStartInfo(java){WorkingDirectory=Local("installer"),UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(string arg in new[]{"-Xmx1g","-XX:ActiveProcessorCount=4","-Djava.awt.headless=true","-cp",cp,main}.Concat(args.Select(Token)))info.ArgumentList.Add(arg);
            // Processor inputs are immutable verified artifacts. They receive no publisher/game credentials.
            foreach(var key in info.Environment.Keys.Where(k=>k.StartsWith("FALK_",StringComparison.OrdinalIgnoreCase)).ToArray())info.Environment.Remove(key);
            using var process=Process.Start(info)??throw new InvalidOperationException("Не удалось запустить инструмент NeoForge.");
            try{process.PriorityClass=ProcessPriorityClass.BelowNormal;}catch(Exception e) when(e is InvalidOperationException or System.ComponentModel.Win32Exception){}
            var stdout=process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var stderr=process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try{await process.WaitForExitAsync(ct);await Task.WhenAll(stdout,stderr);}
            catch(OperationCanceledException)
            {
                try{if(!process.HasExited)process.Kill(true);}catch(InvalidOperationException){}
                await process.WaitForExitAsync();await Task.WhenAll(stdout,stderr);throw;
            }
            if(process.ExitCode!=0)throw new InvalidDataException($"Этап {i+1} установки NeoForge завершён с кодом {process.ExitCode}.");
        }
    }

    public async Task<PreparedMinecraft> PrepareAsync(string minecraftVersion,string loader,string loaderVersion,IProgress<string>? progress,CancellationToken ct,bool deep=false)
    {
        CheckVersions(minecraftVersion,loader,loaderVersion);ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(root);
        using var gate=new FileStream(Local(".prepare.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        this.deep=deep;
        string java=await Java(progress,ct);
        await Fetch(new(VanillaJson,Meta(VanillaSha,Mc+".json"),38472,"39fb0b695cd3082fa60bc0a24383c8e9d342126e0565e6392e0692a76d87b907"),ct);
        using var metadata=JsonDocument.Parse(await File.ReadAllBytesAsync(Local(VanillaJson),ct));
        var v=metadata.RootElement;var client=v.GetProperty("downloads").GetProperty("client");
        var log=v.GetProperty("logging").GetProperty("client").GetProperty("file");
        var jar=FromJson($"versions/{Mc}/{Mc}.jar",client);
        await Batch(Libraries(v).Append(jar).Append(FromJson("assets/log_configs/"+log.GetProperty("id").GetString(),log)),"Minecraft "+Mc,progress,ct);
        // CmlLib expects the vanilla client jar under the child ID when version.json has no jar override.
        string child=Local($"versions/{Profile}/{Profile}.jar");
        if (!File.Exists(child)||await DigestAsync(child,40,ct)!=jar.Hash)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(child)!);
            string temp=child+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{File.Copy(Local(jar.Rel),temp);File.Move(temp,child,true);}finally{File.Delete(temp);}
        }
        await Fetch(FromJson("libraries/net/minecraft/client/1.21.1-20240808.144430/client-1.21.1-20240808.144430-mappings.txt",v.GetProperty("downloads").GetProperty("client_mappings")),ct);
        await Neo(java,progress,ct); this.deep=false; verified.Save(); progress?.Report("Среда игры готова");
        return new(this,java);
    }

    async Task Assets(IProgress<string>? progress,CancellationToken ct)
    {
        using var v=JsonDocument.Parse(await File.ReadAllBytesAsync(Local(VanillaJson),ct));
        var idx=v.RootElement.GetProperty("assetIndex");var b=FromJson("assets/indexes/"+idx.GetProperty("id").GetString()+".json",idx);
        await Fetch(b,ct);
        using var a=JsonDocument.Parse(await File.ReadAllBytesAsync(Local(b.Rel),ct));
        var objects=a.RootElement.GetProperty("objects").EnumerateObject().Select(p=>{
            var hash=p.Value.GetProperty("hash").GetString()!;
            if(hash.Length!=40||!hash.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Некорректный SHA-1 ресурса.");
            string rel=hash[..2]+"/"+hash;
            return new Blob("assets/objects/"+rel,"https://resources.download.minecraft.net/"+rel,p.Value.GetProperty("size").GetInt64(),hash);
        });
        await Batch(objects,"Ресурсы Minecraft",progress,ct);
        verified.Save();
    }

    public Task<Process> LaunchAsync(PreparedMinecraft prepared,string gameDir,MinecraftIdentity identity,int maxRamMb,CancellationToken ct) =>
        LaunchAsync(prepared,gameDir,identity,maxRamMb,null,ct);

    public async Task<Process> LaunchAsync(PreparedMinecraft prepared,string gameDir,MinecraftIdentity identity,int maxRamMb,IProgress<string>? progress,CancellationToken ct)
    {
        if(!ReferenceEquals(prepared?.Owner,this))throw new InvalidOperationException("Сначала подготовьте среду Minecraft.");
        ArgumentNullException.ThrowIfNull(identity);
        if(maxRamMb<1024 || maxRamMb>262144)throw new ArgumentOutOfRangeException(nameof(maxRamMb));
        string game=Path.GetFullPath(gameDir);
        var rel=Path.GetRelativePath(root,game);
        if(rel=="." || !Path.IsPathRooted(rel) && rel!=".." && !rel.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
            throw new InvalidDataException("Папка игры должна быть отдельно от папки среды.");
        Directory.CreateDirectory(game);
        await Assets(progress,ct);
        try
        {
            var process=await BuildLaunchProcessAsync(prepared.Java,game,identity,maxRamMb,ct);
            ct.ThrowIfCancellationRequested();
            if(!process.Start())throw new InvalidOperationException();
            // Windows children inherit a lowered priority; the game itself must run at the normal one.
            if(OperatingSystem.IsWindows())
                try{process.PriorityClass=ProcessPriorityClass.Normal;}catch(Exception e) when(e is InvalidOperationException or System.ComponentModel.Win32Exception){}
            return process;
        }
        catch(Exception e) when(e is not OperationCanceledException)
        { throw new InvalidOperationException("Java не смогла запустить профиль Minecraft. Проверьте папку среды, память и настройки игры."); }
    }

    // Builds the actual immutable command without executing Java. Internal so CI can check paths, flags
    // and the player arguments using synthetic metadata.
    internal async Task<Process> BuildLaunchProcessAsync(string java,string game,MinecraftIdentity identity,int maxRamMb,CancellationToken ct)
    {
        var path=new MinecraftPath(root);
        var param=MinecraftLauncherParameters.CreateDefault(path,http);
        param.VersionLoader=new LocalJsonVersionLoader(path);
        var engine=new MinecraftLauncher(param);
        var option=new MLaunchOption {
            Session=new MSession(identity.Name,MinecraftIdentity.NoSession,identity.Uuid) { UserType="legacy",Xuid=MinecraftIdentity.NoSession },
            MaximumRamMb=maxRamMb,ClientId=MinecraftIdentity.NoSession,GameLauncherName="FALK",GameLauncherVersion="0.3",
            ExtraJvmArguments=[],JavaPath=java,
            ArgumentDictionary=new Dictionary<string,string>{{"game_directory",game}}
        };
        var process=await engine.BuildProcessAsync(Profile,option,ct);
        var info=process.StartInfo;
        info.UseShellExecute=false;info.WorkingDirectory=game;info.CreateNoWindow=true;
        // A long Windows classpath may exceed CreateProcess's limit: only the JVM arguments go to a file.
        if(OperatingSystem.IsWindows() && info.Arguments.Length + java.Length >= 30000)
        {
            int i=info.Arguments.IndexOf(" "+MainClass+" ",StringComparison.Ordinal);
            if(i<0)throw new InvalidDataException();
            string prefix=info.Arguments[..i];string tail=info.Arguments[(i+1)..];
            string args=string.Join("\n",SplitJvm(prefix).Select(QuoteJvmArg))+"\n";
            string hash=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(args)));
            string jvmfile=Local("jvm/"+hash+".args");Directory.CreateDirectory(Path.GetDirectoryName(jvmfile)!);
            var temp=jvmfile+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{await File.WriteAllTextAsync(temp,args,new UTF8Encoding(false),ct);File.Move(temp,jvmfile,true);}finally{File.Delete(temp);}
            info.Arguments="\"@"+jvmfile+"\" "+tail;
        }
        foreach(var key in info.Environment.Keys.Where(k=>k.StartsWith("FALK_",StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        ct.ThrowIfCancellationRequested();
        return process;
    }

    static IEnumerable<string> SplitJvm(string line)
    {
        var token=new StringBuilder();bool quote=false;
        foreach(char c in line)
        {
            if(c=='"'){quote=!quote;continue;}
            if(char.IsWhiteSpace(c)&&!quote){if(token.Length!=0){yield return token.ToString();token.Clear();}continue;}
            token.Append(c);
        }
        if(quote)throw new InvalidDataException();if(token.Length!=0)yield return token.ToString();
    }
    internal static string QuoteJvmArg(string value)
    {
        if(value.Any(char.IsControl))throw new InvalidDataException("Недопустимый управляющий символ в аргументе Java.");
        return "\""+value.Replace("\\","\\\\").Replace("\"","\\\"")+"\"";
    }
}
