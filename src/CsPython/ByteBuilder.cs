using System.Buffers.Binary;
using System.Text;

namespace CsPython;

/// <summary>A growable byte buffer with the little-endian and protobuf writers the bridge needs.</summary>
internal sealed class ByteBuilder
{
    private byte[] _buf;
    private int _len;

    public ByteBuilder(int capacity = 64) => _buf = new byte[capacity];

    public int Length => _len;

    public ReadOnlySpan<byte> Span => _buf.AsSpan(0, _len);

    public byte[] ToArray() => _buf.AsSpan(0, _len).ToArray();

    private Span<byte> Reserve(int n)
    {
        if (_len + n > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _len + n));
        var s = _buf.AsSpan(_len, n);
        _len += n;
        return s;
    }

    public void U8(byte v) => Reserve(1)[0] = v;
    public void U16(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), v);
    public void U32(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), v);
    public void U64(ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), v);
    public void F64(double v) => BinaryPrimitives.WriteDoubleLittleEndian(Reserve(8), v);
    public void Bytes(ReadOnlySpan<byte> v) => v.CopyTo(Reserve(v.Length));

    /// <summary>A u32 length followed by the bytes.</summary>
    public void LenBytes(ReadOnlySpan<byte> v)
    {
        U32((uint)v.Length);
        Bytes(v);
    }

    // ---- protobuf wire format ------------------------------------------------

    public void Varint(ulong v)
    {
        while (v >= 0x80)
        {
            U8((byte)(v | 0x80));
            v >>= 7;
        }
        U8((byte)v);
    }

    public void PbUInt64(uint field, ulong v)
    {
        Varint(field << 3);
        Varint(v);
    }

    public void PbInt32(uint field, int v)
    {
        Varint(field << 3);
        Varint(unchecked((ulong)(long)v));
    }

    public void PbBytes(uint field, ReadOnlySpan<byte> v)
    {
        Varint(field << 3 | 2);
        Varint((ulong)v.Length);
        Bytes(v);
    }

    public void PbString(uint field, string s)
    {
        int n = Encoding.UTF8.GetByteCount(s);
        Varint(field << 3 | 2);
        Varint((ulong)n);
        Encoding.UTF8.GetBytes(s, Reserve(n));
    }

    /// <summary>A (pointer, length) parameter pair: the bytes at <paramref name="field"/> and their length at the next field.</summary>
    public void PbBuffer(uint field, ReadOnlySpan<byte> v)
    {
        PbBytes(field, v);
        PbUInt64(field + 1, (ulong)v.Length);
    }

    /// <summary>A (pointer, length) identifier pair.</summary>
    public void PbName(uint field, string s)
    {
        int n = Encoding.UTF8.GetByteCount(s);
        PbString(field, s);
        PbUInt64(field + 1, (ulong)n);
    }
}

/// <summary>Reads the fields of a protobuf response.</summary>
internal static class Pb
{
    private static ulong Varint(ReadOnlySpan<byte> d, ref int pos)
    {
        ulong v = 0;
        int shift = 0;
        while (pos < d.Length)
        {
            byte b = d[pos++];
            v |= (ulong)(b & 0x7f) << shift;
            if (b < 0x80) break;
            shift += 7;
        }
        return v;
    }

    /// <summary>Finds <paramref name="field"/>: its varint value, or the range of its length-delimited payload.</summary>
    private static bool Find(ReadOnlySpan<byte> d, uint field, out ulong varint, out Range payload)
    {
        varint = 0;
        payload = default;
        int pos = 0;
        while (pos < d.Length)
        {
            ulong tag = Varint(d, ref pos);
            uint f = (uint)(tag >> 3);
            switch ((int)(tag & 7))
            {
                case 0:
                    ulong v = Varint(d, ref pos);
                    if (f == field)
                    {
                        varint = v;
                        return true;
                    }
                    break;
                case 1:
                    pos += 8;
                    break;
                case 2:
                    int n = (int)Math.Min(Varint(d, ref pos), (ulong)(d.Length - pos));
                    if (f == field)
                    {
                        payload = pos..(pos + n);
                        return true;
                    }
                    pos += n;
                    break;
                case 5:
                    pos += 4;
                    break;
                default:
                    return false;
            }
        }
        return false;
    }

    /// <summary>The error string of a response (field 15), or null.</summary>
    public static string? Error(byte[] resp) =>
        Find(resp, 15, out _, out var r) ? Encoding.UTF8.GetString(resp.AsSpan(r)) : null;

    public static ulong UInt64(byte[] resp, uint field) => Find(resp, field, out ulong v, out _) ? v : 0;

    public static byte[] Bytes(byte[] resp, uint field) => Find(resp, field, out _, out var r) ? resp[r] : [];
}
