using System.Text;

namespace Falk.Core;

/// <summary>Paths in a manifest are untrusted until they pass here, even when the signature is valid.</summary>
public static class SafePath
{
    /// <summary>Only these folders can be managed. Worlds, screenshots, skins, options.txt and the rest are out of reach by design.</summary>
    public static readonly string[] ManagedRoots =
        ["mods", "config", "defaultconfigs", "resourcepacks", "shaderpacks", "kubejs"];

    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "CONIN$", "CONOUT$",
    };

    /// <summary>How file names compare on this system.</summary>
    public static readonly StringComparer Comparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public static void Validate(string path)
    {
        string? why = Problem(path);
        if (why != null) throw new InvalidDataException($"Недопустимый путь в манифесте: «{path}» ({why})");
    }

    public static string? Problem(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "пустой";
        if (path.Length > 200) return "слишком длинный";
        if (path.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0) return "запрещённый символ";
        if (path.Any(char.IsControl)) return "управляющий символ";
        if (!path.IsNormalized(NormalizationForm.FormC)) return "не в форме NFC";
        string[] parts = path.Split('/');
        if (parts.Length < 2) return "файл в корне игры";
        foreach (string p in parts)
        {
            if (p.Length == 0) return "пустой сегмент";
            if (p is "." or "..") return "выход из папки";
            if (p[^1] is '.' or ' ' || p[0] == ' ') return "точка или пробел на краю имени";
            if (Reserved.Contains(p.Split('.')[0].TrimEnd())) return "зарезервированное имя Windows";
        }
        return ManagedRoots.Contains(parts[0], StringComparer.Ordinal) ? null : "папка не управляется лаунчером";
    }

    /// <summary>Absolute path inside <paramref name="root"/>. Refuses when a folder on the way is a link leading elsewhere.</summary>
    public static string Resolve(string root, string path)
    {
        Validate(path);
        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string full = Path.GetFullPath(Path.Combine(rootFull, path.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException($"Путь выходит за папку игры: «{path}»");
        for (string? dir = Path.GetDirectoryName(full); dir != null && dir.Length > rootFull.Length; dir = Path.GetDirectoryName(dir))
        {
            var info = new DirectoryInfo(dir);
            if (info.Exists && info.LinkTarget != null)
                throw new InvalidDataException($"Папка «{dir}» — ссылка на другое место, обновление остановлено");
        }
        return full;
    }
}
