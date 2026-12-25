using System.Buffers.Binary;
using System.Text;

namespace PrinterChooser.Ipp;

internal enum Tag : byte
{
    OperationGroup = 0x01, JobGroup = 0x02, End = 0x03, PrinterGroup = 0x04,
    NoValue = 0x13, Integer = 0x21, Boolean = 0x22, Enum = 0x23,
    Resolution = 0x32, Range = 0x33, BeginCollection = 0x34, EndCollection = 0x37,
    Text = 0x41, Name = 0x42, Keyword = 0x44, Uri = 0x45,
    Charset = 0x47, Language = 0x48, MimeType = 0x49, MemberName = 0x4A,
}

/// <summary>The parts of an IPP request (RFC 8010) that a simple printer needs.</summary>
internal sealed class IppRequest
{
    private const int MaxAttributes = 10_000;

    public byte MajorVersion { get; private init; }
    public byte MinorVersion { get; private init; }
    public ushort Operation { get; private init; }
    public int RequestId { get; private init; }

    /// <summary>First value of each top-level attribute; collections are skipped.</summary>
    private readonly Dictionary<string, byte[]> _attributes = [];

    private readonly List<string> _order = [];

    /// <summary>All values of "requested-attributes"; empty if the client did not send it.</summary>
    public List<string> RequestedAttributes { get; } = [];

    /// <summary>The checks RFC 8011 demands of every request: an id, charset and language first, and a target.</summary>
    public bool IsWellFormed =>
        RequestId > 0 && _order is ["attributes-charset", "attributes-natural-language", ..]
        && (_attributes.ContainsKey("printer-uri") || _attributes.ContainsKey("job-uri"));

    public bool Has(string name) => _attributes.ContainsKey(name);

    public string? GetString(string name) =>
        _attributes.TryGetValue(name, out var value) ? Encoding.UTF8.GetString(value) : null;

    public int? GetInt(string name) =>
        _attributes.TryGetValue(name, out var value) && value.Length == 4 ? BinaryPrimitives.ReadInt32BigEndian(value) : null;

    /// <summary>Reads the header and attributes, leaving the stream at the start of the document.</summary>
    public static async Task<IppRequest> ReadAsync(Stream stream)
    {
        var header = await ReadBytesAsync(stream, 8);
        var request = new IppRequest
        {
            MajorVersion = header[0],
            MinorVersion = header[1],
            Operation = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)),
            RequestId = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4)),
        };

        var depth = 0;
        var current = "";
        for (var i = 0; i < MaxAttributes; i++)
        {
            var tag = (await ReadBytesAsync(stream, 1))[0];
            if (tag == (byte)Tag.End) return request;
            if (tag < 0x10) continue; // start of another group

            var name = Encoding.UTF8.GetString(await ReadFieldAsync(stream));
            var value = await ReadFieldAsync(stream);
            if (depth == 0 && name.Length > 0) current = name; // further values have an empty name
            if (depth == 0 && current == "requested-attributes") request.RequestedAttributes.Add(Encoding.UTF8.GetString(value));

            if (tag == (byte)Tag.BeginCollection) depth++;
            else if (tag == (byte)Tag.EndCollection) depth--;
            else if (depth == 0 && name.Length > 0 && request._attributes.TryAdd(name, value)) request._order.Add(name);
        }
        throw new InvalidDataException("too many IPP attributes");
    }

    private static async Task<byte[]> ReadFieldAsync(Stream stream) =>
        await ReadBytesAsync(stream, BinaryPrimitives.ReadUInt16BigEndian(await ReadBytesAsync(stream, 2)));

    private static async Task<byte[]> ReadBytesAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer);
        return buffer;
    }
}

/// <summary>Builds an IPP response.</summary>
internal sealed class IppWriter
{
    private readonly MemoryStream _buffer = new();
    private readonly HashSet<string>? _only;
    private Stream _out;

    /// <param name="requested">Attributes to include after the operation group; everything else is dropped.</param>
    public IppWriter(IppRequest request, ushort status, IReadOnlyCollection<string>? requested = null)
    {
        _out = _buffer;
        _out.Write([request.MajorVersion, request.MinorVersion]);
        Short(status);
        Int(request.RequestId);
        Group(Tag.OperationGroup);
        String(Tag.Charset, "attributes-charset", "utf-8");
        String(Tag.Language, "attributes-natural-language", "en");

        // Group names such as "all" or "job-template" simply select everything.
        string[] groups = ["all", "printer-description", "job-description", "job-template"];
        if (requested is { Count: > 0 } && !requested.Any(groups.Contains)) _only = [.. requested];
    }

    public void Group(Tag tag)
    {
        _out = _buffer;
        _out.WriteByte((byte)tag);
    }

    public void String(Tag tag, string name, params ReadOnlySpan<string> values)
    {
        foreach (var value in values)
        {
            Header(tag, name);
            Text(value);
            name = ""; // further values of the same attribute have an empty name
        }
    }

    public void Number(Tag tag, string name, params ReadOnlySpan<int> values)
    {
        foreach (var value in values)
        {
            Header(tag, name);
            Short(4);
            Int(value);
            name = "";
        }
    }

    public void NoValue(string name)
    {
        Header(Tag.NoValue, name);
        Short(0);
    }

    public void Boolean(string name, bool value)
    {
        Header(Tag.Boolean, name);
        Short(1);
        _out.WriteByte(value ? (byte)1 : (byte)0);
    }

    public void Range(string name, int low, int high)
    {
        Header(Tag.Range, name);
        Short(8);
        Int(low);
        Int(high);
    }

    public void Resolution(string name, int dpi)
    {
        Header(Tag.Resolution, name);
        Short(9);
        Int(dpi);
        Int(dpi);
        _out.WriteByte(3); // dots per inch
    }

    public void Collection(string name, Action writeMembers)
    {
        Header(Tag.BeginCollection, name);
        Short(0);
        writeMembers();
        Header(Tag.EndCollection, "");
        Short(0);
    }

    /// <summary>Announces a collection member; its value follows with an empty name.</summary>
    public void Member(string name)
    {
        Header(Tag.MemberName, "");
        Text(name);
    }

    public byte[] Finish()
    {
        Group(Tag.End);
        return _buffer.ToArray();
    }

    private void Header(Tag tag, string name)
    {
        // Only top-level attributes have a name, so extra values and members follow their attribute.
        if (name.Length > 0 && _only is not null) _out = _only.Contains(name) ? _buffer : Stream.Null;
        _out.WriteByte((byte)tag);
        Text(name);
    }

    private void Text(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Short((ushort)bytes.Length);
        _out.Write(bytes);
    }

    private void Short(ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
        _out.Write(buffer);
    }

    private void Int(int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        _out.Write(buffer);
    }
}
