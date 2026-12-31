using System.Security.Cryptography;

namespace Falk.Core;

/// <summary>Nickname accounts of this PC. Passwords are kept only as salted PBKDF2 hashes and are never sent anywhere.</summary>
public sealed class AccountStore
{
    public const int MinPassword = 6, MaxPassword = 128;
    const int Iterations = 600_000;
    sealed record Account(string Name, string Salt, string Hash, int Iterations);
    sealed record Data(string? Active, List<Account> Accounts);
    readonly string file;
    Data data;

    public AccountStore(string file)
    {
        this.file = file;
        try { data = Json.ReadFile<Data>(file) ?? new(null, []); }
        catch (InvalidDataException)
        {
            File.Move(file, file + ".bad", true); // keep the damaged file for support
            data = new(null, []);
        }
    }

    /// <summary>The signed-in player, remembered between runs.</summary>
    public string? Active => data.Active is { } a ? Find(a)?.Name : null;
    public bool Any => data.Accounts.Count > 0;

    // The offline UUID depends on letter case, so "Falk" and "falk" must not become two players by accident.
    Account? Find(string name) => data.Accounts.Find(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static void CheckName(string name)
    {
        if (name.Length is < 3 or > 16 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new InvalidOperationException("Ник: от 3 до 16 символов, только латинские буквы, цифры и «_».");
    }

    public string Register(string name, string password)
    {
        name = name.Trim();
        CheckName(name);
        if (password.Length is < MinPassword or > MaxPassword) throw new InvalidOperationException($"Пароль должен быть не короче {MinPassword} символов.");
        if (Find(name) != null) throw new InvalidOperationException("Этот ник уже зарегистрирован на этом компьютере. Нажмите «Войти».");
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        var account = new Account(name, Convert.ToBase64String(salt), Convert.ToBase64String(Derive(password, salt, Iterations)), Iterations);
        Write(new(name, [.. data.Accounts, account]));
        return name;
    }

    public string SignIn(string name, string password)
    {
        var a = Find(name.Trim());
        if (a == null || password.Length > MaxPassword ||
            !CryptographicOperations.FixedTimeEquals(Derive(password, Convert.FromBase64String(a.Salt), a.Iterations), Convert.FromBase64String(a.Hash)))
            throw new InvalidOperationException("Неверный ник или пароль.");
        Write(data with { Active = a.Name });
        return a.Name;
    }

    public void SignOut() { if (data.Active != null) Write(data with { Active = null }); }

    void Write(Data next) { Json.WriteFile(file, next); data = next; }

    static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
}