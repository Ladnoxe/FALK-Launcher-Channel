using System.Collections.Concurrent;

namespace Falk.Core;

/// <summary>Remembers hashes of files whose size and modification time have not changed, so an unchanged pack is not read from disk again.</summary>
public sealed class HashCache(string file)
{
    sealed record Entry(long Size, long Ticks, string Hash);
    ConcurrentDictionary<string, Entry>? entries;
    volatile bool dirty;

    ConcurrentDictionary<string, Entry> Entries => entries ?? Interlocked.CompareExchange(ref entries, Load(), null) ?? entries!;

    ConcurrentDictionary<string, Entry> Load()
    {
        try { return Json.ReadFile<ConcurrentDictionary<string, Entry>>(file) ?? new(); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { return new(); }
    }

    /// <param name="fresh">Read the file even when it looks unchanged.</param>
    public async Task<string> GetAsync(string path, string kind, bool fresh, Func<Task<string>> compute)
    {
        var info = new FileInfo(path);
        long size = info.Length, ticks = info.LastWriteTimeUtc.Ticks;
        string key = kind + "|" + path;
        if (!fresh && Entries.TryGetValue(key, out var known) && known.Size == size && known.Ticks == ticks) return known.Hash;
        var now = new Entry(size, ticks, await compute().ConfigureAwait(false));
        if (!Entries.TryGetValue(key, out var old) || old != now) { Entries[key] = now; dirty = true; }
        return now.Hash;
    }

    /// <summary>Losing this file only costs one more full check, so write errors are ignored.</summary>
    public void Save()
    {
        if (!dirty) return;
        dirty = false;
        foreach (string key in Entries.Keys)
            if (!File.Exists(key[(key.IndexOf('|') + 1)..])) Entries.TryRemove(key, out _);
        try { Json.WriteFile(file, Entries); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}