using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Falk.Core;

public sealed record ServerStatus(int PingMs, int Online, int Max, string Version);

/// <summary>Minecraft Server List Ping, the same request the multiplayer screen makes.</summary>
public static class ServerPing
{
    public static async Task<ServerStatus> QueryAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(host, port, limit.Token);
            var s = tcp.GetStream();
            byte[] name = Encoding.UTF8.GetBytes(host);
            await SendAsync(s, [0, .. VarInt(767), .. VarInt(name.Length), .. name, (byte)(port >> 8), (byte)port, 1], limit.Token);
            await SendAsync(s, [0], limit.Token);
            byte[] reply = await ReadPacketAsync(s, limit.Token);
            int at = 0;
            if (TakeVarInt(reply, ref at) != 0) throw new InvalidDataException("Неожиданный ответ сервера");
            int len = TakeVarInt(reply, ref at);
            if (len < 0 || len > reply.Length - at) throw new InvalidDataException("Неожиданный ответ сервера");
            using var doc = JsonDocument.Parse(reply.AsMemory(at, len));

            byte[] ping = new byte[9];
            ping[0] = 1;
            BinaryPrimitives.WriteInt64BigEndian(ping.AsSpan(1), Environment.TickCount64);
            var clock = Stopwatch.StartNew();
            await SendAsync(s, ping, limit.Token);
            await ReadPacketAsync(s, limit.Token);
            int ms = (int)Math.Max(1, clock.ElapsedMilliseconds);

            int online = 0, max = 0;
            if (doc.RootElement.TryGetProperty("players", out var p)) { online = p.GetProperty("online").GetInt32(); max = p.GetProperty("max").GetInt32(); }
            string version = doc.RootElement.TryGetProperty("version", out var v) ? v.GetProperty("name").GetString() ?? "" : "";
            return new(ms, online, max, version);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Сервер не ответил"); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Неожиданный ответ сервера", e);
        }
    }

    static async Task SendAsync(Stream s, byte[] body, CancellationToken ct) => await s.WriteAsync((byte[])[.. VarInt(body.Length), .. body], ct);

    static async Task<byte[]> ReadPacketAsync(Stream s, CancellationToken ct)
    {
        int len = 0;
        byte[] one = new byte[1];
        for (int shift = 0; ; shift += 7)
        {
            if (shift > 28) throw new InvalidDataException("Неожиданный ответ сервера");
            await s.ReadExactlyAsync(one, ct);
            len |= (one[0] & 0x7F) << shift;
            if ((one[0] & 0x80) == 0) break;
        }
        if (len is <= 0 or > 1 << 21) throw new InvalidDataException("Неожиданный ответ сервера");
        byte[] body = new byte[len];
        await s.ReadExactlyAsync(body, ct);
        return body;
    }

    static byte[] VarInt(int value)
    {
        var r = new List<byte>();
        uint v = (uint)value;
        do { byte b = (byte)(v & 0x7F); v >>= 7; r.Add(v != 0 ? (byte)(b | 0x80) : b); } while (v != 0);
        return [.. r];
    }

    static int TakeVarInt(byte[] d, ref int at)
    {
        int r = 0;
        for (int shift = 0; shift <= 28; shift += 7)
        {
            if (at >= d.Length) break;
            byte b = d[at++];
            r |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return r;
        }
        throw new InvalidDataException("Неожиданный ответ сервера");
    }
}
