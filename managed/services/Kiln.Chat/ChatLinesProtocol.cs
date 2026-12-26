// SPDX-License-Identifier: MIT
// kiln:chatlines v1 (GitHub issue 44 phase 2; DESIGN section 7, the wire contract shared with the client renderer): the
// message bodies and their strict codec, plus a source-generated JSON form of a line's text (tests, the Admin API).
// Little-endian Kiln codec; strings are a varint byte count + UTF-8, checked strictly (valid UTF-8, no control characters).
//
//   1 Caps     C->S  u8 version (1), u32 flags (1 rich, 2 linecolor, 4 click, 8 log, 16 name colours)
//   2 RichLine S->C  u32 id, u8 category, str owner (<= 64 B), Component root, u8 action count (<= 16), Action[count]
//   3 Click    C->S  u32 id (bit 31), u8 action index (< 16): the player clicked a run or callback action of that line
//                    (#44 phase 3, WIRE-DECISIONS.md "Phase 3"; the server runs only what it issued to that connection)
//   Component: u8 kind (0 text, 1 item, 2 entity, 3 player, 4 key, 5 img), str text (<= 1024 B), u8 flags (1 bold, 2 italic,
//              4 underline, 8 strike, 0x10 hover is an index), u32 colour (0 inherit, 0x01RRGGBB, 0x02000000 | 0..15),
//              hover: u16 index into the pre-order component list when flag 0x10, else str (<= 512 B, plain; empty = none),
//              u8 action index (0xFF none), varint child count, children
//   (encoding points DESIGN 7 left open: out/chat-design/WIRE-DECISIONS.md, agreed by both lanes 12-02; this encoder
//   always writes the hover as a str)
//   Action:    u8 kind (0 run, 1 suggest, 2 copy, 3 url, 4 callback, 5 internal), str value (run 256, suggest 1024, copy 4096,
//              url 2048, callback/internal 256), u16 ttl seconds (0 unless callback)
// Caps per line: 16 KiB message, depth 8, 256 components, 4 KiB of component text, 16 actions. The decoder refuses the whole
// message on any cap, malformed UTF-8, a control character, an unknown kind or flag, a bad colour, an action index past the
// list, an id without bit 31, an unknown category, or trailing bytes (up to 3 zero bytes of the game transport's frame
// padding excepted). A Caps of a later version (> 1) is read for its flags and the rest is ignored.
//   5 NameColors S->C  the name colour table (phase 5, ChatNameColors.cs): u16 count (<= 256), count x {u64 account, u32 colour}
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>What a client's chat can do, as it tells the server (<c>kiln:chatlines</c> Caps). Since 0.2.0-dev.32.11.</summary>
[Flags]
public enum ChatClientFeatures
{
    /// <summary>Nothing rich: plain lines only (vanilla clients, other loaders, a Kiln without rich chat or with it off).</summary>
    None = 0,
    /// <summary>Rich lines (<see cref="ChatText"/>): styled pieces, images.</summary>
    Rich = 1,
    /// <summary>A rich line's exact colour on the whole line.</summary>
    LineColor = 2,
    /// <summary>Click and hover on rich lines.</summary>
    Click = 4,
    /// <summary>Kiln's chat log (scrollback with search).</summary>
    Log = 8,
    /// <summary>Players' names in the colours mods give them (<see cref="Chat.Styles.NameColor"/>).</summary>
    NameColor = 16,
}

/// <summary>What kind of line a RichLine is (the reader may file or filter by it).</summary>
internal enum ChatLineCategory : byte
{
    System = 0,
    Mod = 1,
    CommandReply = 2,
    Player = 3,
    Whisper = 4,
}

/// <summary>Caps (1, client to server): what the client's chat can draw. Sent when the channel becomes ready and on any change.</summary>
internal sealed record ChatLinesCaps(byte Version, ChatClientFeatures Features)
{
    internal const ushort MessageId = 1;
    internal const ChatClientFeatures Known = ChatClientFeatures.Rich | ChatClientFeatures.LineColor | ChatClientFeatures.Click | ChatClientFeatures.Log |
                                              ChatClientFeatures.NameColor;

    internal static void Encode(ChatLinesCaps m, NetWriter w) => w.Byte(m.Version).UInt32((uint)m.Features);

    internal static ChatLinesCaps Decode(ref NetReader r)
    {
        var version = r.Byte();
        if (version == 0) throw new NetFormatException("chatlines caps version 0");
        var flags = r.UInt32();
        // version 1 is exact (but for the game transport's padding); a later version may add fields after the flags (ignored)
        if (version == 1) ChatLinesCodec.End(ref r);
        return new ChatLinesCaps(version, (ChatClientFeatures)flags & Known);
    }
}

/// <summary>RichLine (2, server to client): the components of the chat line whose tag2 is <see cref="Id"/>. Sent to that
/// reader just before the line itself, in the same tick.</summary>
internal sealed record ChatRichLine(uint Id, ChatLineCategory Category, string Owner, ChatText Root)
{
    internal const ushort MessageId = 2;

    internal static void Encode(ChatRichLine m, NetWriter w) => w.Raw(ChatLinesCodec.Write(m));

    internal static ChatRichLine Decode(ref NetReader r) => ChatLinesCodec.Read(r.Rest());
}

/// <summary>Click (3, client to server, #44 phase 3): the player clicked action <see cref="Index"/> of the line
/// <see cref="Id"/>. Sent only for run and callback actions; the server looks up what it issued to that connection.</summary>
internal sealed record ChatLinesClick(uint Id, byte Index)
{
    internal const ushort MessageId = 3;

    internal static void Encode(ChatLinesClick m, NetWriter w) => w.UInt32(m.Id).Byte(m.Index);

    internal static ChatLinesClick Decode(ref NetReader r)
    {
        var id = r.UInt32();
        if ((id & 0x80000000u) == 0) throw new NetFormatException("chatlines: click on an id without the Kiln bit");
        var index = r.Byte();
        if (index >= TextLimits.Actions) throw new NetFormatException("chatlines: click on an action index past 15");
        ChatLinesCodec.End(ref r);
        return new ChatLinesClick(id, index);
    }
}

internal static class ChatLinesCodec
{
    internal const string ChannelName = "kiln:chatlines";
    internal const int MaxMessageBytes = 16 * 1024, ChannelMaxBytes = 32 * 1024;
    // kiln-game-value: not a game value: Kiln's own wire format (kiln:chatlines v1, WIRE-DECISIONS.md)
    private const byte NoAction = 0xFF, HoverIsIndex = 0x10;
    private static readonly UTF8Encoding Strict = new(false, true);

    // the action kinds' value caps (wire kinds 0-5)
    private static readonly int[] ActionCaps = [TextLimits.RunBytes, TextLimits.SuggestBytes, TextLimits.CopyBytes, TextLimits.UrlBytes, 256, 256];

    /// <summary>The message body; throws <see cref="NetFormatException"/> when the line passes a cap (the caller sends it plain).</summary>
    internal static byte[] Write(ChatRichLine m) => Write(m, out _);

    /// <summary>As <see cref="Write(ChatRichLine)"/>; <paramref name="actions"/> is the line's action list in wire order
    /// (a Click's index points into it).</summary>
    internal static byte[] Write(ChatRichLine m, out List<ClickAction> actions)
    {
        actions = new List<ClickAction>();
        var w = new NetWriter(256);
        w.UInt32(m.Id).Byte((byte)m.Category);
        Str(w, m.Owner, TextLimits.OwnerBytes);
        var nodes = 0;
        Component(w, m.Root, actions, 1, ref nodes);
        if (actions.Count > TextLimits.Actions) throw new NetFormatException("chatlines: more than 16 actions");
        w.Byte((byte)actions.Count);
        foreach (var a in actions)
        {
            w.Byte(a.WireKind);
            Str(w, a.Value, ActionCaps[a.WireKind]);
            w.UInt16(a.TtlSeconds);
        }
        if (w.Length > MaxMessageBytes) throw new NetFormatException($"chatlines: a line of {w.Length} bytes (cap {MaxMessageBytes})");
        return w.ToArray();
    }

    private static void Component(NetWriter w, ChatText t, List<ClickAction> actions, int depth, ref int nodes)
    {
        if (depth > TextLimits.Depth) throw new NetFormatException("chatlines: nested too deep");
        if (++nodes > TextLimits.Nodes) throw new NetFormatException("chatlines: too many components");
        w.Byte((byte)t.Kind);
        Str(w, t.Content, TextLimits.PieceBytes);
        w.Byte(t.Style.Flags).UInt32(t.Style.Color.Value);
        Str(w, t.Hover?.Plain ?? "", TextLimits.HoverBytes);
        var index = NoAction;
        if (t.Click is { } click)
        {
            var k = actions.IndexOf(click);
            if (k < 0)
            {
                k = actions.Count;
                actions.Add(click);
            }
            if (k >= TextLimits.Actions) throw new NetFormatException("chatlines: more than 16 actions");
            index = (byte)k;
        }
        w.Byte(index).VarUInt((ulong)t.Children.Count);
        foreach (var c in t.Children) Component(w, c, actions, depth + 1, ref nodes);
    }

    private static void Str(NetWriter w, string s, int cap)
    {
        byte[] bytes;
        try { bytes = Strict.GetBytes(s); }
        catch (EncoderFallbackException) { throw new NetFormatException("chatlines: text that is not valid Unicode"); }
        if (bytes.Length > cap) throw new NetFormatException($"chatlines: a string of {bytes.Length} bytes (cap {cap})");
        if (s.Any(char.IsControl)) throw new NetFormatException("chatlines: a control character");
        w.VarUInt((ulong)bytes.Length).Raw(bytes);
    }

    // ---- reading ----

    private sealed class Pending(byte kind, string text, ChatTextStyle style, string hover, int hoverIndex, byte action)
    {
        public readonly byte Kind = kind;
        public readonly string Text = text;
        public readonly ChatTextStyle Style = style;
        public string Hover = hover;
        public readonly int HoverIndex = hoverIndex;  // flag 0x10: the hover is that pre-order component's plain text
        public readonly byte Action = action;
        public readonly List<Pending> Children = [];
    }

    internal static ChatRichLine Read(ReadOnlySpan<byte> body) => Read(body, out _);

    /// <summary>As <see cref="Read(ReadOnlySpan{byte})"/>; <paramref name="actionList"/> is the line's action list in wire
    /// order (the components' <see cref="ChatText.Click"/> are these same objects).</summary>
    internal static ChatRichLine Read(ReadOnlySpan<byte> body, out ClickAction[] actionList)
    {
        if (body.Length > MaxMessageBytes) throw new NetFormatException("chatlines: line over 16 KiB");
        var r = new NetReader(body);
        var id = r.UInt32();
        // a Kiln line's id has bit 31 (DESIGN 4.1); categories are 0-4 (WIRE-DECISIONS 3): kiln.ui's decoder refuses both too
        if ((id & 0x80000000u) == 0) throw new NetFormatException("chatlines: id without the Kiln bit");
        var category = r.Byte();
        if (category > (byte)ChatLineCategory.Whisper) throw new NetFormatException("chatlines: unknown category");
        var owner = ReadStr(ref r, TextLimits.OwnerBytes);
        var nodes = 0;
        var textBytes = 0;
        var maxAction = -1;
        var root = ReadComponent(ref r, 1, ref nodes, ref textBytes, ref maxAction);
        var count = r.Byte();
        if (count > TextLimits.Actions) throw new NetFormatException("chatlines: more than 16 actions");
        var actions = new ClickAction[count];
        for (var i = 0; i < count; i++)
        {
            var kind = r.Byte();
            if (kind >= ActionCaps.Length) throw new NetFormatException("chatlines: unknown action kind");
            var value = ReadStr(ref r, ActionCaps[kind]);
            var ttl = r.UInt16();
            actions[i] = new ClickAction(kind, value, ttl);
        }
        if (maxAction >= count) throw new NetFormatException("chatlines: action index past the list");
        End(ref r);
        var order = new List<Pending>();
        Preorder(root, order);
        foreach (var p in order)
        {
            if (p.HoverIndex < 0) continue;
            if (p.HoverIndex >= order.Count) throw new NetFormatException("chatlines: hover index past the components");
            var plain = new StringBuilder();
            Plain(order[p.HoverIndex], plain);
            p.Hover = plain.ToString();
            if (Encoding.UTF8.GetByteCount(p.Hover) > TextLimits.HoverBytes) throw new NetFormatException("chatlines: hover over 512 bytes");
        }
        actionList = actions;
        return new ChatRichLine(id, (ChatLineCategory)category, owner, Build(root, actions));
    }

    private static Pending ReadComponent(ref NetReader r, int depth, ref int nodes, ref int textBytes, ref int maxAction)
    {
        if (depth > TextLimits.Depth) throw new NetFormatException("chatlines: nested too deep");
        if (++nodes > TextLimits.Nodes) throw new NetFormatException("chatlines: too many components");
        var kind = r.Byte();
        if (kind > 5) throw new NetFormatException("chatlines: unknown component kind");
        var text = ReadStr(ref r, TextLimits.PieceBytes);
        textBytes += Encoding.UTF8.GetByteCount(text);
        if (textBytes > TextLimits.TextBytes) throw new NetFormatException("chatlines: over 4 KiB of text");
        var flags = r.Byte();
        if ((flags & ~0x1F) != 0) throw new NetFormatException("chatlines: unknown style flag");
        var color = r.UInt32();
        if (!TextColor.IsValid(color)) throw new NetFormatException("chatlines: bad colour");
        // flag 0x10 (WIRE-DECISIONS 1): the hover is a u16 index into the message's pre-order component list, else a str
        var hoverIndex = (flags & HoverIsIndex) != 0 ? r.UInt16() : -1;
        var hover = hoverIndex >= 0 ? "" : ReadStr(ref r, TextLimits.HoverBytes);
        var action = r.Byte();
        if (action != NoAction) maxAction = Math.Max(maxAction, action);
        var children = ReadLength(ref r);
        if (children > TextLimits.Nodes) throw new NetFormatException("chatlines: too many components");
        var p = new Pending(kind, text, ChatTextStyle.FromFlags(new TextColor(color), (byte)(flags & 0x0F)), hover, hoverIndex, action);
        for (var i = 0; i < children; i++) p.Children.Add(ReadComponent(ref r, depth + 1, ref nodes, ref textBytes, ref maxAction));
        return p;
    }

    private static void Preorder(Pending p, List<Pending> into)
    {
        into.Add(p);
        foreach (var c in p.Children) Preorder(c, into);
    }

    private static void Plain(Pending p, StringBuilder sb)
    {
        if (p.Kind == 4) sb.Append('[').Append(ChatText.KeyFallback(p.Text)).Append(']');
        else if (p.Kind != 5) sb.Append(p.Text);
        foreach (var c in p.Children) Plain(c, sb);
    }

    // An entity component (kind 2) has no factory in this Kiln: it reads as a name piece (its text is the name).
    private static ChatText Build(Pending p, ClickAction[] actions)
    {
        var kind = p.Kind == 2 ? TextKind.Player : (TextKind)p.Kind;
        var t = ChatText.Piece(kind, p.Text).With(p.Style);
        if (p.Action != NoAction) t = t.OnClick(actions[p.Action]);
        if (p.Hover.Length > 0) t = t.OnHover(ChatText.Of(p.Hover));
        foreach (var c in p.Children) t = t.Append(Build(c, actions));
        return t;
    }

    /// <summary>The body ends here. Up to 3 zero bytes may follow: kiln.net pads a game-transport frame to 4 bytes, and a
    /// message sent in one frame keeps that padding (Engine.ReceiveData). Anything else is refused.</summary>
    internal static void End(ref NetReader r)
    {
        if (!TransportPadding.Is(r.Rest())) throw new NetFormatException("chatlines: trailing bytes");
    }

    // Canonical varuint for this protocol's bounded lengths/counts; never let an overflowing count wrap to zero.
    private static int ReadLength(ref NetReader r)
    {
        var n = 0;
        for (var shift = 0; ; shift += 7)
        {
            if (shift > 14) throw new NetFormatException("chatlines: string length");
            var b = r.Byte();
            n |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                if (b == 0 && shift > 0) throw new NetFormatException("chatlines: overlong string length");
                break;
            }
        }
        return n;
    }

    // A strict string: canonical varint length (at most 3 bytes for these caps), valid UTF-8, no control characters.
    internal static string ReadStr(ref NetReader r, int cap)
    {
        var n = ReadLength(ref r);
        if (n > cap) throw new NetFormatException($"chatlines: a string of {n} bytes (cap {cap})");
        string s;
        try { s = Strict.GetString(r.Raw(n)); }
        catch (DecoderFallbackException) { throw new NetFormatException("chatlines: malformed UTF-8"); }
        if (s.Any(char.IsControl)) throw new NetFormatException("chatlines: a control character");
        return s;
    }

    // ---- JSON form (tests, the Admin API) ----

    // JSON's own escapes only: the default encoder writes "&", "<", "'" as \u0026 and so on, which markup is full of
    private static readonly ChatLinesJsonContext Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    internal static string ToJson(ChatText t) => JsonSerializer.Serialize(ToDto(t), Json.TextJson);

    internal static ChatText FromJson(string json)
    {
        var dto = JsonSerializer.Deserialize(json, Json.TextJson) ?? throw new FormatException("null text");
        return FromDto(dto, 1);
    }

    private static TextJson ToDto(ChatText t) => new()
    {
        Kind = t.Kind == TextKind.Text ? null : t.Kind.ToString().ToLowerInvariant(),
        Text = t.Content.Length == 0 ? null : t.Content,
        Color = t.Style.Color.IsInherit ? null : t.Style.Color.ToString(),
        Bold = t.Style.Bold ? true : null,
        Italic = t.Style.Italic ? true : null,
        Underline = t.Style.Underline ? true : null,
        Strikethrough = t.Style.Strikethrough ? true : null,
        Hover = t.Hover is null ? null : ToDto(t.Hover),
        Click = t.Click is null ? null : new ClickJson { Kind = t.Click.Kind.ToString().ToLowerInvariant(), Value = t.Click.Value },
        Children = t.Children.Count == 0 ? null : t.Children.Select(ToDto).ToList(),
    };

    private static ChatText FromDto(TextJson d, int depth)
    {
        if (depth > TextLimits.Depth) throw new FormatException("text nested too deep");
        var kind = d.Kind switch
        {
            null or "text" => TextKind.Text,
            "item" => TextKind.Item,
            "player" => TextKind.Player,
            "key" => TextKind.Key,
            "image" => TextKind.Image,
            _ => throw new FormatException($"unknown text kind '{d.Kind}'"),
        };
        var color = TextColor.Inherit;
        if (d.Color is { } c && !TextColor.TryParse(c, out color)) throw new FormatException($"'{c}' is not a colour");
        var t = ChatText.Piece(kind, d.Text ?? "").With(new ChatTextStyle(color, d.Bold == true, d.Italic == true, d.Underline == true, d.Strikethrough == true));
        if (d.Click is { } k)
        {
            t = t.OnClick(k.Kind switch
            {
                "run" => ClickAction.Run(k.Value ?? ""),
                "suggest" => ClickAction.Suggest(k.Value ?? ""),
                "copy" => ClickAction.Copy(k.Value ?? ""),
                "openurl" => ClickAction.OpenUrl(k.Value ?? ""),
                _ => throw new FormatException($"unknown click kind '{k.Kind}'"),
            });
        }
        if (d.Hover is { } h) t = t.OnHover(FromDto(h, depth + 1));
        if (d.Children is { } kids)
            foreach (var child in kids) t = t.Append(FromDto(child, depth + 1));
        return t;
    }
}

internal sealed class TextJson
{
    public string? Kind { get; set; }
    public string? Text { get; set; }
    public string? Color { get; set; }
    public bool? Bold { get; set; }
    public bool? Italic { get; set; }
    public bool? Underline { get; set; }
    public bool? Strikethrough { get; set; }
    public TextJson? Hover { get; set; }
    public ClickJson? Click { get; set; }
    public List<TextJson>? Children { get; set; }
}

internal sealed class ClickJson
{
    public string? Kind { get; set; }
    public string? Value { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TextJson))]
internal sealed partial class ChatLinesJsonContext : JsonSerializerContext
{
}
