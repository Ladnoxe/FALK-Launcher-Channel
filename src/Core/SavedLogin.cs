using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Falk.Core;

/// <summary>Fills in the sign-in window. The password is encrypted by Windows (DPAPI): only the same Windows user on the same PC can read it.
/// Kept apart from accounts.json, so an older launcher still reads that file after a rollback.</summary>
public sealed class SavedLogin(string file)
{
    sealed record Data(string Name, string? Secret);

    public (string Name, string Password) Read()
    {
        try
        {
            if (Json.ReadFile<Data>(file) is not { Name: { } name } d) return ("", "");
            return (name, d.Secret == null ? "" : Encoding.UTF8.GetString(Crypt(Convert.FromBase64String(d.Secret), protect: false)));
        }
        // Damaged, or copied from another PC: the player simply types the password again.
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or CryptographicException) { return ("", ""); }
    }

    /// <param name="password">null: remember the nickname only.</param>
    public void Write(string name, string? password) =>
        Json.WriteFile(file, new Data(name, password == null || !OperatingSystem.IsWindows() ? null : Convert.ToBase64String(Crypt(Encoding.UTF8.GetBytes(password), protect: true))));

    static byte[] Crypt(byte[] data, bool protect)
    {
        const int noPrompt = 1;
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = data.Length, Data = pin.AddrOfPinnedObject() };
            if (!(protect ? CryptProtectData(ref input, null, 0, 0, 0, noPrompt, out var output) : CryptUnprotectData(ref input, 0, 0, 0, 0, noPrompt, out output)))
                throw new CryptographicException(Marshal.GetLastPInvokeError());
            try { var result = new byte[output.Size]; Marshal.Copy(output.Data, result, 0, result.Length); return result; }
            finally { LocalFree(output.Data); }
        }
        finally { pin.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Blob { public int Size; public nint Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CryptProtectData(ref Blob input, string? description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    static extern nint LocalFree(nint memory);
}
