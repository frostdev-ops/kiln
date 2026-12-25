// SPDX-License-Identifier: MIT
// A channel's way to the other players' games while the server cannot carry it (NetChannel.UseHiddenLines, since 1.0;
// docs/kiln/network.md "Without the mod on the server"). Kiln.Chat carries the bytes as hidden chat lines; it references
// this library, not the other way round, so it registers itself here.
//
// One message: u8 format (1), u8 name length, the channel's name, u8 version length, its version, u16 message id (little
// endian), the body. A hidden line arrives with the length it was sent with: nothing pads it, unlike kiln.net's frames.
using System.Text;

namespace Kiln;

internal static class NetHiddenFallback
{
    /// <summary>The hidden-line channel the messages travel on.</summary>
    internal const string Lines = "kiln.net";

    /// <summary>The most bytes of one hidden message (HiddenLines.MaxBytes), header included.</summary>
    internal const int MaxBytes = 4096;

    private const byte Format = 1;

    /// <summary>What Kiln.Chat provides.</summary>
    internal interface ICarrier
    {
        /// <summary>Hands arriving messages to <see cref="Receive"/> from now on; idempotent.</summary>
        void Listen();

        /// <summary>Queues one message to every other player's game. False when it cannot go.</summary>
        bool Send(byte[] message);
    }

    private static ICarrier? _carrier;
    private static volatile bool _asked;  // a channel asked: only then anything listens

    internal static ICarrier? Carrier
    {
        get => Volatile.Read(ref _carrier);
        set
        {
            Volatile.Write(ref _carrier, value);
            if (_asked) value?.Listen();
        }
    }

    internal static void Ask()
    {
        _asked = true;
        Carrier?.Listen();
    }

    /// <summary>Whether <paramref name="channel"/> goes over hidden lines now: it asked, and the server has no Kiln or lacks
    /// the channel. Not while the handshake runs. Only then are hidden messages taken for it, so that no player can send
    /// what a server with the mod would.</summary>
    internal static bool Applies(NetChannel channel, NetPeer? server) =>
        channel.UsesHiddenLines && !channel.Closed && server is not null &&
        (server.State == NetPeerState.Vanilla || (server.State == NetPeerState.Ready && !server.Channels.ContainsKey(channel.Name)));

    internal static bool Send(NetChannel channel, ushort messageId, ReadOnlySpan<byte> body) =>
        Carrier is { } carrier && Encode(channel.Name, channel.Version, messageId, body) is { } message && carrier.Send(message);

    /// <summary>One message that arrived from another player's game. The game client's main thread.</summary>
    internal static void Receive(ReadOnlyMemory<byte> message, EntityId sender)
    {
        if (NetEngine.ServerLink is not { } server) return;
        if (!TryDecode(message.Span, out var name, out var version, out var messageId, out var at)) return;
        if (NetEngine.ByName(name) is not { } channel || channel.Version != version || !Applies(channel, server)) return;
        NetEngine.ReceiveHidden(channel, server, sender, messageId, message[at..].ToArray());
    }

    /// <summary>Null when it does not fit one hidden message.</summary>
    internal static byte[]? Encode(string name, string version, ushort messageId, ReadOnlySpan<byte> body)
    {
        int n = Encoding.UTF8.GetByteCount(name), v = Encoding.UTF8.GetByteCount(version);
        if (n is 0 or > 255 || v > 255) return null;
        var length = 1 + 1 + n + 1 + v + 2 + body.Length;
        if (length > MaxBytes) return null;
        var message = new byte[length];
        message[0] = Format;
        message[1] = (byte)n;
        Encoding.UTF8.GetBytes(name, message.AsSpan(2));
        message[2 + n] = (byte)v;
        Encoding.UTF8.GetBytes(version, message.AsSpan(3 + n));
        message[3 + n + v] = (byte)messageId;
        message[4 + n + v] = (byte)(messageId >> 8);
        body.CopyTo(message.AsSpan(5 + n + v));
        return message;
    }

    // Bytes from a stranger's machine: every length is checked before it is used.
    internal static bool TryDecode(ReadOnlySpan<byte> message, out string name, out string version, out ushort messageId, out int body)
    {
        name = version = "";
        messageId = 0;
        body = 0;
        if (message.Length < 5 || message[0] != Format) return false;
        int n = message[1];
        if (n == 0 || message.Length < 3 + n) return false;
        int v = message[2 + n];
        if (message.Length < 5 + n + v) return false;
        name = Encoding.UTF8.GetString(message.Slice(2, n));
        version = Encoding.UTF8.GetString(message.Slice(3 + n, v));
        messageId = (ushort)(message[3 + n + v] | (message[4 + n + v] << 8));
        body = 5 + n + v;
        return true;
    }

    internal static void ResetForTests()
    {
        _carrier = null;
        _asked = false;
    }
}
