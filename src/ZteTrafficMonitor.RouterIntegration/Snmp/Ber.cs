using System.Globalization;

namespace ZteTrafficMonitor.RouterIntegration.Snmp;

/// <summary>Minimal ASN.1 BER encoder/decoder sufficient for SNMP v2c GET/GETNEXT and the v3 discovery probe.</summary>
internal static class Ber
{
    public const byte Integer = 0x02;
    public const byte OctetString = 0x04;
    public const byte Null = 0x05;
    public const byte ObjectIdentifier = 0x06;
    public const byte Sequence = 0x30;
    public const byte IpAddress = 0x40;
    public const byte Counter32 = 0x41;
    public const byte Gauge32 = 0x42;
    public const byte TimeTicks = 0x43;
    public const byte Opaque = 0x44;
    public const byte Counter64 = 0x46;
    public const byte NoSuchObject = 0x80;
    public const byte NoSuchInstance = 0x81;
    public const byte EndOfMibView = 0x82;
    public const byte GetRequest = 0xA0;
    public const byte GetNextRequest = 0xA1;
    public const byte Response = 0xA2;
    public const byte Report = 0xA8;

    public static byte[] Tlv(byte tag, byte[] value)
    {
        var length = EncodeLength(value.Length);
        var result = new byte[1 + length.Length + value.Length];
        result[0] = tag;
        Buffer.BlockCopy(length, 0, result, 1, length.Length);
        Buffer.BlockCopy(value, 0, result, 1 + length.Length, value.Length);
        return result;
    }

    public static byte[] Constructed(byte tag, params byte[][] items)
    {
        var total = items.Sum(i => i.Length);
        var value = new byte[total];
        var offset = 0;
        foreach (var item in items)
        {
            Buffer.BlockCopy(item, 0, value, offset, item.Length);
            offset += item.Length;
        }

        return Tlv(tag, value);
    }

    private static byte[] EncodeLength(int length)
    {
        if (length < 0x80)
        {
            return new[] { (byte)length };
        }

        var bytes = new List<byte>();
        var l = length;
        while (l > 0)
        {
            bytes.Insert(0, (byte)(l & 0xFF));
            l >>= 8;
        }

        bytes.Insert(0, (byte)(0x80 | bytes.Count));
        return bytes.ToArray();
    }

    public static byte[] EncodeInteger(long value)
    {
        var bytes = new List<byte>();
        var v = value;
        do
        {
            bytes.Insert(0, (byte)(v & 0xFF));
            v >>= 8;
        }
        while (!(v == 0 && (bytes[0] & 0x80) == 0) && !(v == -1 && (bytes[0] & 0x80) != 0));

        return Tlv(Integer, bytes.ToArray());
    }

    public static byte[] EncodeOctetString(byte[] value) => Tlv(OctetString, value);

    public static byte[] EncodeOctetString(string value) => Tlv(OctetString, System.Text.Encoding.ASCII.GetBytes(value));

    public static byte[] EncodeNull() => new byte[] { Null, 0x00 };

    public static byte[] EncodeOid(string dotted)
    {
        var parts = dotted.Trim('.').Split('.').Select(p => ulong.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        if (parts.Length < 2)
        {
            throw new ArgumentException("OID needs at least two arcs.", nameof(dotted));
        }

        var bytes = new List<byte> { (byte)(parts[0] * 40 + parts[1]) };
        for (var i = 2; i < parts.Length; i++)
        {
            var arc = parts[i];
            var stack = new Stack<byte>();
            stack.Push((byte)(arc & 0x7F));
            arc >>= 7;
            while (arc > 0)
            {
                stack.Push((byte)(0x80 | (arc & 0x7F)));
                arc >>= 7;
            }

            bytes.AddRange(stack);
        }

        return Tlv(ObjectIdentifier, bytes.ToArray());
    }

    public sealed class Node
    {
        public byte Tag { get; init; }

        public byte[] Value { get; init; } = Array.Empty<byte>();

        public List<Node> Children { get; } = new();

        public bool IsConstructed => (Tag & 0x20) != 0;
    }

    public static Node Decode(byte[] data)
    {
        var offset = 0;
        return Decode(data, ref offset, 0);
    }

    private static Node Decode(byte[] data, ref int offset, int depth)
    {
        if (depth > 20 || offset >= data.Length)
        {
            throw new FormatException("Invalid BER data.");
        }

        var tag = data[offset++];
        var length = ReadLength(data, ref offset);
        if (length < 0 || offset + length > data.Length)
        {
            throw new FormatException("BER length out of range.");
        }

        var value = new byte[length];
        Buffer.BlockCopy(data, offset, value, 0, length);
        var node = new Node { Tag = tag, Value = value };
        var end = offset + length;
        if ((tag & 0x20) != 0)
        {
            var inner = offset;
            while (inner < end)
            {
                node.Children.Add(Decode(data, ref inner, depth + 1));
            }
        }

        offset = end;
        return node;
    }

    private static int ReadLength(byte[] data, ref int offset)
    {
        if (offset >= data.Length)
        {
            return -1;
        }

        int first = data[offset++];
        if ((first & 0x80) == 0)
        {
            return first;
        }

        var count = first & 0x7F;
        if (count == 0 || count > 4)
        {
            return -1;
        }

        var length = 0;
        for (var i = 0; i < count; i++)
        {
            if (offset >= data.Length)
            {
                return -1;
            }

            length = (length << 8) | data[offset++];
        }

        return length;
    }

    public static long DecodeSigned(byte[] value)
    {
        long result = (value.Length > 0 && (value[0] & 0x80) != 0) ? -1 : 0;
        foreach (var b in value)
        {
            result = (result << 8) | b;
        }

        return result;
    }

    public static ulong DecodeUnsigned(byte[] value)
    {
        ulong result = 0;
        foreach (var b in value)
        {
            result = (result << 8) | b;
        }

        return result;
    }

    public static string DecodeOid(byte[] value)
    {
        if (value.Length == 0)
        {
            return string.Empty;
        }

        var parts = new List<ulong> { (ulong)(value[0] / 40), (ulong)(value[0] % 40) };
        ulong arc = 0;
        for (var i = 1; i < value.Length; i++)
        {
            arc = (arc << 7) | (ulong)(value[i] & 0x7F);
            if ((value[i] & 0x80) == 0)
            {
                parts.Add(arc);
                arc = 0;
            }
        }

        return string.Join(".", parts.Select(p => p.ToString(CultureInfo.InvariantCulture)));
    }
}
