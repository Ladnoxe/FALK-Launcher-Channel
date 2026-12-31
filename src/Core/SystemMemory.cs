using System.Runtime.InteropServices;

namespace Falk.Core;

/// <param name="TotalMb">Installed memory.</param>
/// <param name="FreeMb">What programs can still take right now without swapping.</param>
public sealed record SystemMemory(int TotalMb, int FreeMb)
{
    /// <summary>The most the game may be given: all installed memory, in whole gigabytes. How much is free now is not a limit:
    /// Java takes memory only as it needs it, and Windows frees it from other programs.</summary>
    public int LimitMb(int minimum) => Math.Max(minimum, TotalMb / 1024 * 1024);

    /// <summary>Enough for the pack on this PC: half of the memory, from 2 to 8 GB.</summary>
    public int AdviceMb => Math.Clamp(TotalMb / 2048, 2, 8) * 1024;

    /// <summary>Above this Windows itself is left with little memory. Allowed, but the player is told.</summary>
    public int ComfortMb => TotalMb - 4096;
    public static SystemMemory Read()
    {
        if (OperatingSystem.IsWindows())
        {
            var s = new Status { Length = (uint)Marshal.SizeOf<Status>() };
            if (GlobalMemoryStatusEx(ref s)) return new((int)(s.TotalPhys >> 20), (int)(s.AvailPhys >> 20));
        }
        else if (OperatingSystem.IsLinux())
        {
            var m = File.ReadLines("/proc/meminfo").Select(l => l.Split([' ', ':'], StringSplitOptions.RemoveEmptyEntries))
                .Where(p => p.Length > 1 && p[0] is "MemTotal" or "MemAvailable").ToDictionary(p => p[0], p => (int)(long.Parse(p[1]) >> 10));
            if (m.Count == 2) return new(m["MemTotal"], m["MemAvailable"]);
        }
        int total = (int)(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20);
        return new(total, total);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Status { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalMemoryStatusEx(ref Status status);
}