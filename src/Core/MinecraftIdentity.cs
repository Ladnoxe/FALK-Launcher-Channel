using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

[assembly: InternalsVisibleTo("Falk.Tests")]
namespace Falk.Core;

/// <summary>A player by nickname, for servers with online-mode=false. It carries no Microsoft or Minecraft session.</summary>
public sealed record MinecraftIdentity(string Name, string Uuid)
{
    /// <summary>The usual placeholder of a launch without an online session. It opens nothing.</summary>
    public const string NoSession = "0";

    /// <summary>The same UUID an offline-mode server gives this name, so the inventory stays with the nickname.</summary>
    public static MinecraftIdentity Offline(string name)
    {
        AccountStore.CheckName(name);
        byte[] id = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        id[6] = (byte)(id[6] & 0x0F | 0x30);
        id[8] = (byte)(id[8] & 0x3F | 0x80);
        return new(name, Convert.ToHexStringLower(id));
    }

    public override string ToString() => Name;
}