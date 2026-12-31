using System.Diagnostics;
using System.Text;
using Falk.Core;

namespace Falk.Launcher;

/// <summary>--headless status|update|repair|rollback|ping|prepare|play: for automatic tests and for support.</summary>
static class Headless
{
    public static async Task<int> RunAsync(Session s, string command, TextWriter o, CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            switch (command)
            {
                case "ping":
                    o.WriteLine(await ServerPing.QueryAsync(s.Channel.ServerHost, s.Channel.ServerPort, TimeSpan.FromSeconds(10)));
                    break;
                case "prepare":
                    await s.PrepareAsync(new Stage(o), ct);
                    o.WriteLine($"Подготовлены Java 21, клиент Minecraft и NeoForge: {s.RuntimeDir}. Игровые ресурсы загрузятся при первом входе.");
                    break;
                case "preview-check":
                    if (!s.IsHostedPreview) throw new InvalidOperationException("Команда только для FALK Preview.");
                    o.WriteLine("Проверенный клиентский снимок (не игровой вход): " + await s.VerifyProfileAsync(ct));
                    break;
                case "play":
                    o.WriteLine($"Процесс Minecraft: {await s.PlayAsync(new Stage(o), ct)}");
                    break;
                case "launcher":
                    await s.CheckLauncherAsync(ct);
                    o.WriteLine(s.NewLauncher is { } l ? $"есть лаунчер {l.Version}, стоит {Session.LauncherVersion}" : $"лаунчер {Session.LauncherVersion}, новее нет");
                    break;
                case "status":
                    var r = await s.CheckAsync(ct);
                    var plan = await s.PlanAsync(ct);
                    if (s.IsHostedPreview) o.WriteLine(s.HostedPreviewTestAvailable ? Session.HostedPreviewTestNotice : Session.HostedPreviewNotice);
                    o.WriteLine($"доступна {r.Manifest.PackVersion}, стоит {s.Installed?.PackVersion ?? "ничего"}, изменений {plan?.Ops.Count.ToString() ?? "всё"}, папка {s.GameDir}");
                    break;
                case "update" or "repair":
                    DownloadProgress? last = null;
                    var u = await s.UpdateAsync(false, new Direct(p => last = p), ct, command == "repair");
                    o.WriteLine($"версия {u.PackVersion}: изменено {u.Changed}, импортировано {u.Imported}, скачано {u.Downloaded >> 20} МБ ({u.Downloaded} байт), своих конфигов оставлено {u.KeptEdits.Count}");
                    if (last != null) o.WriteLine($"файлов {last.FilesDone}/{last.FilesTotal}, средняя скорость {last.BytesPerSecond / 1048576:0.0} МБ/с");
                    break;
                case "rollback":
                    o.WriteLine("версия " + await s.RollbackAsync(ct));
                    break;
                default:
                    o.WriteLine("Команды: status, update, repair, rollback, ping, prepare, preview-check, play, launcher");
                    return 1;
            }
            o.WriteLine($"{clock.Elapsed.TotalSeconds:0.0} с");
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { o.WriteLine("Остановлено."); return 130; }
        catch (Exception e)
        {
            o.WriteLine("Ошибка: " + e.Message);
            s.Log(e.ToString());
            return 1;
        }
    }

    sealed class Stage(TextWriter output) : IProgress<string>
    {
        readonly TextWriter o = TextWriter.Synchronized(output);
        public void Report(string text) => o.WriteLine(text);
    }

    sealed class Direct(Action<DownloadProgress> f) : IProgress<DownloadProgress> { public void Report(DownloadProgress p) => f(p); }
}
