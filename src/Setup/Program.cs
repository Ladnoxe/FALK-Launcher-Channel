using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Falk.Setup;

/// <summary>
/// Per-user installer and uninstaller of the launcher. Options:
/// /S no window; /D=DIR install folder; /shortcuts=DIR put shortcuts there instead of the desktop and the Start menu;
/// /noreg no entry in "Installed apps"; /uninstall. Only files from <see cref="Files"/> are ever written or deleted.
/// </summary>
static class Program
{
    static readonly string Language = Guess();
    /// <summary>The same choice as the launcher makes for a new player: whoever can type Russian reads it.</summary>
    static string Guess()
    {
        string ui = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        var reads = new[] { "ru", "uk", "be", "kk", "ky", "tt", "hy", "az", "uz" };
        var typed = InputLanguage.InstalledInputLanguages.Cast<InputLanguage>().Select(l => l.Culture.TwoLetterISOLanguageName);
        return typed.Append(ui).Append(CultureInfo.CurrentCulture.TwoLetterISOLanguageName).Any(reads.Contains) ? "ru" : ui;
    }
    internal static string T(string russian, string english, string french, string german) => Language switch { "ru" => russian, "fr" => french, "de" => german, _ => english };

    const string App = "FALK Launcher", Exe = "FalkLauncher.exe", Uninstaller = "uninstall.exe";
    const string RegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FalkLauncher";
    static readonly string[] Files = { Exe, "channel.json", Uninstaller, "FalkLauncher.previous.exe" };
    // The launcher knows its own channel; channel.json is packed only for test labs. The previous EXE is left by the self-update.
    static readonly string[] Required = { Exe, Uninstaller };
    static readonly List<string> Log = new();

    [STAThread]
    static int Main(string[] args)
    {
        string? Opt(string name) => args.FirstOrDefault(a => a.StartsWith(name, StringComparison.OrdinalIgnoreCase))?.Substring(name.Length).Trim('"');
        bool Has(string name) => args.Contains(name, StringComparer.OrdinalIgnoreCase);
        bool silent = Has("/S"), registry = !Has("/noreg");
        string self = Assembly.GetExecutingAssembly().Location;
        bool uninstall = Has("/uninstall") || Path.GetFileName(self).Equals(Uninstaller, StringComparison.OrdinalIgnoreCase);
        string? shortcuts = Opt("/shortcuts=");
        try
        {
            if (uninstall)
            {
                string dir = Path.GetFullPath(Opt("/D=") ?? Path.GetDirectoryName(self)!);
                if (!silent && !Has("/yes") && MessageBox.Show(T("Удалить FALK Launcher? Игра, миры и скачанная сборка останутся.", "Remove FALK Launcher? The game, your worlds and the downloaded modpack will stay.", "Supprimer FALK Launcher ? Le jeu, vos mondes et le modpack téléchargé resteront.", "FALK Launcher entfernen? Das Spiel, Ihre Welten und das geladene Modpack bleiben."), App, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 2;
                if (self.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    // A running program cannot delete itself, so a copy in the temp folder does the work.
                    string copy = Path.Combine(Path.GetTempPath(), "falk-uninstall-" + Guid.NewGuid().ToString("N") + ".exe");
                    File.Copy(self, copy);
                    string rest = string.Join(" ", args.Where(a => !a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase)).Select(a => "\"" + a + "\""));
                    Process.Start(new ProcessStartInfo(copy, $"/uninstall /yes \"/D={dir}\" {rest}") { UseShellExecute = false });
                    return 0;
                }
                Remove(dir, shortcuts, registry);
                if (!silent) MessageBox.Show(T("FALK Launcher удалён.", "FALK Launcher has been removed.", "FALK Launcher a été supprimé.", "FALK Launcher wurde entfernt."), App);
                return 0;
            }
            string target = Opt("/D=") ?? Installed() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", App);
            if (silent) { Install(Path.GetFullPath(target), shortcuts, registry, _ => { }); return 0; }
            Application.EnableVisualStyles();
            using var w = new SetupWindow(target, (dir, p) => Install(dir, shortcuts, registry, p), Exe);
            Application.Run(w);
            return w.Done ? 0 : 2;
        }
        catch (Exception e)
        {
            if (silent) File.AppendAllText(Path.Combine(Path.GetTempPath(), "falk-setup.log"), $"[{DateTime.Now:s}] {e}\r\n");
            else MessageBox.Show(e.Message, App, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    static string? Installed()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RegPath);
        return k?.GetValue("InstallLocation") as string;
    }

    static void Install(string dir, string? shortcuts, bool registry, Action<int> progress)
    {
        using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")
            ?? throw new InvalidOperationException(T("Это программа удаления: в ней нет файлов лаунчера", "This is the uninstaller: it does not contain the launcher", "Ceci est le programme de désinstallation : il ne contient pas le launcher", "Dies ist das Deinstallationsprogramm: Es enthält den Launcher nicht"));
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read);
        Directory.CreateDirectory(dir);
        if (Required.FirstOrDefault(f => zip.GetEntry(f) == null) is { } lost) throw new InvalidDataException(T("В установщике нет файла ", "The installer lacks the file ", "Il manque un fichier dans l'installateur : ", "Im Installer fehlt die Datei ") + lost);
        var entries = Files.Select(f => zip.GetEntry(f)).Where(e => e != null).ToList();
        long total = entries.Sum(e => e.Length), done = 0;
        // Everything is unpacked first. The installed version is touched only when all new files are on the disk.
        try
        {
            foreach (var e in entries)
            {
                using var from = e.Open();
                using var to = File.Create(Path.Combine(dir, e.Name + ".new"));
                var buf = new byte[1 << 16];
                for (int n; (n = from.Read(buf, 0, buf.Length)) > 0; progress((int)(100 * done / total))) { to.Write(buf, 0, n); done += n; }
            }
            // Windows lets a running program be replaced, but leaves its old file behind. So wait until it is closed.
            foreach (string f in Files.Select(f => Path.Combine(dir, f)).Where(File.Exists)) Retry(() => File.Open(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            foreach (var e in entries) Retry(() => Swap(Path.Combine(dir, e.Name)));
        }
        finally { foreach (var e in entries) File.Delete(Path.Combine(dir, e.Name + ".new")); }

        string exe = Path.Combine(dir, Exe);
        foreach (string d in ShortcutDirs(shortcuts))
        {
            Directory.CreateDirectory(d);
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic link = shell.CreateShortcut(Path.Combine(d, App + ".lnk"));
            // An existing shortcut keeps its old options unless they are replaced.
            link.TargetPath = exe;
            link.Arguments = "";
            link.IconLocation = exe + ",0";
            link.WorkingDirectory = dir;
            link.Save();
        }
        if (!registry) return;
        using var k = Registry.CurrentUser.CreateSubKey(RegPath);
        k.SetValue("DisplayName", App);
        k.SetValue("DisplayVersion", FileVersionInfo.GetVersionInfo(exe).FileVersion ?? "");
        k.SetValue("DisplayIcon", exe);
        k.SetValue("Publisher", "FALK");
        k.SetValue("InstallLocation", dir);
        k.SetValue("UninstallString", $"\"{Path.Combine(dir, Uninstaller)}\"");
        k.SetValue("QuietUninstallString", $"\"{Path.Combine(dir, Uninstaller)}\" /S");
        k.SetValue("EstimatedSize", (int)(total / 1024), RegistryValueKind.DWord);
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    static void Swap(string path)
    {
        if (File.Exists(path)) File.Replace(path + ".new", path, null);
        else File.Move(path + ".new", path);
    }

    static void Remove(string dir, string? shortcuts, bool registry)
    {
        foreach (string f in Files) Retry(() => File.Delete(Path.Combine(dir, f)));
        foreach (string d in ShortcutDirs(shortcuts)) File.Delete(Path.Combine(d, App + ".lnk"));
        if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        if (registry) Registry.CurrentUser.DeleteSubKey(RegPath, false);
    }

    static IEnumerable<string> ShortcutDirs(string? custom) => custom != null ? new[] { Path.GetFullPath(custom) }
        : new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Programs) };

    /// <summary>The launcher that started this update, or the uninstaller, may need a moment to exit.</summary>
    static void Retry(Action a)
    {
        for (int i = 0; ; i++)
        {
            try { a(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (i == 40) throw new IOException(T("Файл занят. Закройте FALK Launcher и повторите. ", "The file is in use. Close FALK Launcher and try again. ", "Le fichier est utilisé. Fermez FALK Launcher et réessayez. ", "Die Datei wird verwendet. Schließen Sie FALK Launcher und versuchen Sie es erneut. ") + e.Message, e);
                Thread.Sleep(250);
            }
        }
    }
}

sealed class SetupWindow : Form
{
    public bool Done { get; private set; }

    public SetupWindow(string dir, Action<string, Action<int>> install, string exe)
    {
        Text = Program.T("Установка FALK Launcher", "FALK Launcher setup", "Installation de FALK Launcher", "FALK Launcher installieren");
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(520, 210);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(11, 22, 41);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 10);
        Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
        var title = new Label { Text = "FALK Launcher", Font = new Font("Segoe UI", 18, FontStyle.Bold), Location = new Point(20, 16), AutoSize = true };
        var hint = new Label { Text = Program.T("Папка установки. Права администратора не нужны.", "Installation folder. No administrator rights needed.", "Dossier d'installation. Aucun droit d'administrateur requis.", "Installationsordner. Keine Administratorrechte nötig."), Location = new Point(22, 62), AutoSize = true };
        var path = new TextBox { Text = dir, Location = new Point(24, 90), Width = 360 };
        Button Make(string text, int x, int y, int w, Color c) => new() { Text = text, Location = new Point(x, y), Size = new Size(w, 32), FlatStyle = FlatStyle.Flat, BackColor = c };
        var browse = Make(Program.T("Выбрать", "Browse", "Parcourir", "Wählen"), 394, 87, 102, Color.FromArgb(26, 51, 87));
        var go = Make(Program.T("Установить", "Install", "Installer", "Installieren"), 356, 154, 140, Color.FromArgb(22, 104, 216));
        var bar = new ProgressBar { Location = new Point(24, 160), Size = new Size(316, 20), Visible = false };
        Controls.AddRange(new Control[] { title, hint, path, browse, go, bar });
        AcceptButton = go;
        browse.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { SelectedPath = path.Text };
            if (d.ShowDialog(this) == DialogResult.OK) path.Text = Path.GetFileName(d.SelectedPath) == "FALK Launcher" ? d.SelectedPath : Path.Combine(d.SelectedPath, "FALK Launcher");
        };
        bool busy = false;
        FormClosing += (_, e) => e.Cancel = busy;
        go.Click += async (_, _) =>
        {
            if (Done) { Process.Start(new ProcessStartInfo(Path.Combine(path.Text, exe)) { UseShellExecute = true }); Close(); return; }
            busy = true;
            path.Enabled = browse.Enabled = go.Enabled = false;
            bar.Visible = true;
            try
            {
                string target = Path.GetFullPath(path.Text);
                path.Text = target;
                await Task.Run(() => install(target, p => BeginInvoke(new Action(() => bar.Value = Math.Min(100, p)))));
                Done = true;
                hint.Text = Program.T("Готово. Ярлык «FALK Launcher» на рабочем столе.", "Done. The FALK Launcher shortcut is on the desktop.", "Terminé. Le raccourci FALK Launcher est sur le bureau.", "Fertig. Die Verknüpfung FALK Launcher liegt auf dem Desktop.");
                go.Text = Program.T("Запустить", "Start", "Lancer", "Starten");
            }
            catch (Exception e) { MessageBox.Show(this, e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); path.Enabled = browse.Enabled = true; }
            finally { busy = false; go.Enabled = true; bar.Visible = false; }
        };
    }
}
