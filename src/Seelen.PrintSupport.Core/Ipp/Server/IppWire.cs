using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Seelen.PrintSupport.Core.Ipp.Server;

/// <summary>IPP value and delimiter tags (RFC 8010 section 3.5.2 and 3.5.2).</summary>
public enum IppTag : byte
{
    OperationAttributes = 0x01,
    JobAttributes = 0x02,
    EndOfAttributes = 0x03,
    PrinterAttributes = 0x04,
    UnsupportedAttributes = 0x05,

    Integer = 0x21,
    Boolean = 0x22,
    Enum = 0x23,
    OctetString = 0x30,
    DateTime = 0x31,
    Resolution = 0x32,
    RangeOfInteger = 0x33,
    BeginCollection = 0x34,
    TextWithLanguage = 0x35,
    NameWithLanguage = 0x36,
    EndCollection = 0x37,
    TextWithoutLanguage = 0x41,
    NameWithoutLanguage = 0x42,
    Keyword = 0x44,
    Uri = 0x45,
    UriScheme = 0x46,
    Charset = 0x47,
    NaturalLanguage = 0x48,
    MimeMediaType = 0x49,
    MemberAttributeName = 0x4A,
}

public readonly record struct IppValue(IppTag Tag, byte[] Data, IReadOnlyList<IppAttribute>? Members = null)
{
    public string AsString() => Encoding.UTF8.GetString(Data);

    public int AsInt32() => Data.Length == 4 ? BinaryPrimitives.ReadInt32BigEndian(Data) : 0;
}

public sealed class IppAttribute(string name, params IppValue[] values)
{
    public string Name { get; } = name;
    public List<IppValue> Values { get; } = [.. values];
}

public sealed class IppGroup(IppTag tag)
{
    public IppTag Tag { get; } = tag;
    public List<IppAttribute> Attributes { get; } = [];
}

public sealed class IppMessage
{
    public byte Major { get; set; } = 2;
    public byte Minor { get; set; }

    /// <summary>Operation id in a request, status code in a response.</summary>
    public ushort Code { get; set; }
    public int RequestId { get; set; }
    public List<IppGroup> Groups { get; } = [];

    public IppGroup? Group(IppTag tag) => Groups.FirstOrDefault(g => g.Tag == tag);

    public IppAttribute? Find(IppTag group, string name)
        => Group(group)?.Attributes.FirstOrDefault(a => a.Name == name);

    public string? GetString(IppTag group, string name)
        => Find(group, name)?.Values.FirstOrDefault().Data is { } d && d.Length > 0 ? Encoding.UTF8.GetString(d) : null;

    public IppGroup AddGroup(IppTag tag)
    {
        var g = new IppGroup(tag);
        Groups.Add(g);
        return g;
    }
}

/// <summary>Factory helpers that encode values in their IPP wire representation.</summary>
public static class IppValues
{
    public static IppValue Integer(int v) => new(IppTag.Integer, Int32(v));
    public static IppValue Enum(int v) => new(IppTag.Enum, Int32(v));
    public static IppValue Boolean(bool v) => new(IppTag.Boolean, [v ? (byte)1 : (byte)0]);
    public static IppValue Keyword(string v) => Str(IppTag.Keyword, v);
    public static IppValue Text(string v) => Str(IppTag.TextWithoutLanguage, v);
    public static IppValue Name(string v) => Str(IppTag.NameWithoutLanguage, v);
    public static IppValue Uri(string v) => Str(IppTag.Uri, v);
    public static IppValue UriScheme(string v) => Str(IppTag.UriScheme, v);
    public static IppValue Charset(string v) => Str(IppTag.Charset, v);
    public static IppValue NaturalLanguage(string v) => Str(IppTag.NaturalLanguage, v);
    public static IppValue MimeType(string v) => Str(IppTag.MimeMediaType, v);

    public static IppValue Range(int lower, int upper)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(b, lower);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(4), upper);
        return new IppValue(IppTag.RangeOfInteger, b);
    }

    /// <summary>Resolution in dots per inch (unit 3).</summary>
    public static IppValue ResolutionDpi(int cross, int feed)
    {
        var b = new byte[9];
        BinaryPrimitives.WriteInt32BigEndian(b, cross);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(4), feed);
        b[8] = 3;
        return new IppValue(IppTag.Resolution, b);
    }

    public static IppValue Collection(params IppAttribute[] members) => new(IppTag.BeginCollection, [], members);

    private static IppValue Str(IppTag tag, string v) => new(tag, Encoding.UTF8.GetBytes(v));

    private static byte[] Int32(int v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, v);
        return b;
    }
}

public static class IppWire
{
    private const int MaxAttributeBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Reads the operation header and attribute groups, leaving the stream positioned at the first
    /// byte of the document data. Collections are kept as a flat sequence of raw values.
    /// </summary>
    public static async Task<IppMessage> ReadAsync(Stream s, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        var head = new byte[8];
        await s.ReadExactlyAsync(head, ct).ConfigureAwait(false);

        var msg = new IppMessage
        {
            Major = head[0],
            Minor = head[1],
            Code = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(2)),
            RequestId = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(4)),
        };

        IppGroup? group = null;
        IppAttribute? current = null;
        var one = new byte[1];
        var len = new byte[2];
        int budget = MaxAttributeBytes;

        while (true)
        {
            await s.ReadExactlyAsync(one, ct).ConfigureAwait(false);
            byte tag = one[0];
            if (tag == (byte)IppTag.EndOfAttributes) break;

            if (tag <= 0x0F) // delimiter tag: new attribute group
            {
                group = msg.AddGroup((IppTag)tag);
                current = null;
                continue;
            }
            if (group is null) throw new InvalidDataException("IPP attribute before any attribute group.");

            budget -= 5;
            if (budget < 0) throw new InvalidDataException("IPP attributes exceed the size limit.");

            await s.ReadExactlyAsync(len, ct).ConfigureAwait(false);
            int nameLen = BinaryPrimitives.ReadUInt16BigEndian(len);
            budget -= nameLen;
            if (budget < 0) throw new InvalidDataException("IPP attributes exceed the size limit.");
            string name = "";
            if (nameLen > 0)
            {
                var rented = ArrayPool<byte>.Shared.Rent(nameLen);
                try
                {
                    await s.ReadExactlyAsync(rented.AsMemory(0, nameLen), ct).ConfigureAwait(false);
                    name = Encoding.UTF8.GetString(rented.AsSpan(0, nameLen));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            await s.ReadExactlyAsync(len, ct).ConfigureAwait(false);
            int valueLen = BinaryPrimitives.ReadUInt16BigEndian(len);
            budget -= valueLen;
            if (budget < 0) throw new InvalidDataException("IPP attributes exceed the size limit.");
            var data = new byte[valueLen];
            if (valueLen > 0) await s.ReadExactlyAsync(data, ct).ConfigureAwait(false);

            if (nameLen > 0)
            {
                current = new IppAttribute(name);
                group.Attributes.Add(current);
            }
            else if (current is null)
            {
                throw new InvalidDataException("IPP additional value without an attribute.");
            }
            current.Values.Add(new IppValue((IppTag)tag, data));
        }
        return msg;
    }

    public static byte[] Write(IppMessage m)
    {
        ArgumentNullException.ThrowIfNull(m);
        var writer = new ArrayBufferWriter<byte>(256);
        var head = writer.GetSpan(8);
        head[0] = m.Major;
        head[1] = m.Minor;
        BinaryPrimitives.WriteUInt16BigEndian(head[2..], m.Code);
        BinaryPrimitives.WriteInt32BigEndian(head[4..], m.RequestId);
        writer.Advance(8);

        foreach (var g in m.Groups)
        {
            writer.GetSpan(1)[0] = (byte)g.Tag;
            writer.Advance(1);
            foreach (var a in g.Attributes)
            {
                for (int i = 0; i < a.Values.Count; i++)
                    WriteValue(writer, i == 0 ? a.Name : "", a.Values[i]);
            }
        }
        writer.GetSpan(1)[0] = (byte)IppTag.EndOfAttributes;
        writer.Advance(1);
        return writer.WrittenSpan.ToArray();
    }

    private static void WriteValue(ArrayBufferWriter<byte> w, string name, IppValue v)
    {
        if (v.Members is null)
        {
            WriteRaw(w, v.Tag, name, v.Data);
            return;
        }

        WriteRaw(w, IppTag.BeginCollection, name, []);
        foreach (var member in v.Members)
        {
            var memberBytes = Encoding.UTF8.GetBytes(member.Name);
            WriteRaw(w, IppTag.MemberAttributeName, "", memberBytes);
            foreach (var mv in member.Values) WriteValue(w, "", mv);
        }
        WriteRaw(w, IppTag.EndCollection, "", []);
    }

    private static void WriteRaw(ArrayBufferWriter<byte> w, IppTag tag, string name, byte[] data)
    {
        int nameByteCount = name.Length == 0 ? 0 : Encoding.UTF8.GetByteCount(name);
        var span = w.GetSpan(3 + nameByteCount + 2 + data.Length);
        span[0] = (byte)tag;
        BinaryPrimitives.WriteUInt16BigEndian(span[1..], (ushort)nameByteCount);
        int pos = 3;
        if (nameByteCount > 0)
        {
            Encoding.UTF8.GetBytes(name, span.Slice(pos, nameByteCount));
            pos += nameByteCount;
        }
        BinaryPrimitives.WriteUInt16BigEndian(span[pos..], (ushort)data.Length);
        pos += 2;
        if (data.Length > 0)
        {
            data.CopyTo(span[pos..]);
            pos += data.Length;
        }
        w.Advance(pos);
    }
}
