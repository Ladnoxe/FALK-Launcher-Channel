using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Markup.Xaml;

namespace Falk.Launcher;

/// <summary>Language of the window. The code, the log and the command line stay Russian; the Russian text itself is the key,
/// so a message that comes from deep inside is translated only when it is shown.</summary>
public static partial class L
{
    public sealed record Lang(string Code, string Name);
    public static IReadOnlyList<Lang> All { get; } = [new("ru", "Русский"), new("en", "English"), new("fr", "Français"), new("de", "Deutsch")];
    public static event Action? Changed;
    /// <summary>Position in <see cref="All"/>.</summary>
    public static int Index { get; private set; }

    public static void Set(string? code)
    {
        int i = Math.Max(0, All.ToList().FindIndex(l => l.Code == code));
        if (i == Index) return;
        Index = i;
        Changed?.Invoke();
    }

    /// <summary>1,5 everywhere but in English.</summary>
    public static string Num(double value, string format)
    {
        string s = value.ToString(format, CultureInfo.InvariantCulture);
        return Index == 1 ? s : s.Replace('.', ',');
    }

    /// <summary>Language for a new player. Whoever can type Russian reads it, also on an English Windows.</summary>
    public static string Guess()
    {
        if (!OperatingSystem.IsWindows()) return "ru";
        var layouts = new nint[32];
        int n = Math.Min(GetKeyboardLayoutList(layouts.Length, layouts), layouts.Length);
        return Guess(GetUserDefaultUILanguage(), layouts.Take(n).Select(l => (ushort)l).Append(GetUserDefaultLangID()));
    }

    /// <param name="ui">Windows language number of the menus.</param>
    /// <param name="typed">Languages of the keyboards and of the dates.</param>
    internal static string Guess(ushort ui, IEnumerable<ushort> typed)
    {
        // Russian, Ukrainian, Belarusian, Kazakh, Kyrgyz, Tatar, Armenian, Azerbaijani, Uzbek.
        static bool Reads(ushort l) => (l & 0x3FF) is 0x19 or 0x22 or 0x23 or 0x3F or 0x40 or 0x44 or 0x2B or 0x2C or 0x43;
        return Reads(ui) || typed.Any(Reads) ? "ru" : (ui & 0x3FF) switch { 0x0C => "fr", 0x07 => "de", _ => "en" };
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)] static extern ushort GetUserDefaultUILanguage();
    [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)] static extern ushort GetUserDefaultLangID();
    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)] static extern int GetKeyboardLayoutList(int size, [System.Runtime.InteropServices.Out] nint[] list);

    public static string T(string russian) => Find(russian) ?? (Cyrillic().IsMatch(russian) ? Find("Что-то пошло не так. Подробности записаны в лог.")! : russian);

    [GeneratedRegex("[а-яА-ЯёЁ]")] private static partial Regex Cyrillic();

    static readonly Dictionary<string, string[]> Exact = [];
    static readonly List<(Regex Match, string[] To)> Patterns = [];

    static L()
    {
        foreach (var row in Rows)
            if (!row[0].Contains("{0}")) Exact.Add(row[0], row);
            else Patterns.Add((new("^" + Regex.Replace(Regex.Escape(row[0]), @"\\\{\d}", "(.+?)") + "$", RegexOptions.Singleline | RegexOptions.CultureInvariant), row));
    }

    /// <summary>Null: no translation is known. Parts put into a message are translated too when they are known.</summary>
    static string? Find(string text)
    {
        if (Index == 0) return text;
        if (Exact.TryGetValue(text, out var row)) return row[Index];
        foreach (var (match, to) in Patterns)
            if (match.Match(text) is { Success: true } m)
                return string.Format(CultureInfo.InvariantCulture, to[Index], m.Groups.Values.Skip(1).Select(g => (object)(Find(g.Value) ?? g.Value)).ToArray());
        return null;
    }
}

/// <summary>{l:Tr 'Русский текст'}: text of the window that follows the chosen language.</summary>
public sealed class Tr(string key) : MarkupExtension, IObservable<string>
{
    public override object ProvideValue(IServiceProvider _) => this.ToBinding();

    public IDisposable Subscribe(IObserver<string> to)
    {
        void Send() => to.OnNext(L.T(key));
        Send();
        L.Changed += Send;
        return new Stop(() => L.Changed -= Send);
    }
    sealed class Stop(Action stop) : IDisposable { public void Dispose() => stop(); }
}

public sealed class NavItem : INotifyPropertyChanged
{
    readonly string key;
    public Page Page { get; }
    public string Icon { get; }
    public string Title => L.T(key);
    public event PropertyChangedEventHandler? PropertyChanged;
    public NavItem(Page page, string key, string icon)
    {
        (Page, this.key, Icon) = (page, key, icon);
        L.Changed += () => PropertyChanged?.Invoke(this, new(nameof(Title)));
    }
}
