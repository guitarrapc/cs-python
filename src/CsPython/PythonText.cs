using System.Text;
using System.Text.Unicode;

namespace CsPython;

/// <summary>
/// The text encoding of str nodes: UTF-8 with Python's "surrogatepass" handler, so a str that
/// holds a lone surrogate crosses as the three-byte form of that code unit and comes back as the
/// same UTF-16 code unit.
/// </summary>
internal static class PythonText
{
    private static readonly UTF8Encoding Strict = new(false, true);

    public static void Encode(ByteBuilder b, string s)
    {
        if (!HasLoneSurrogate(s))
        {
            byte[] plain = Strict.GetBytes(s);
            b.LenBytes(plain);
            return;
        }
        var tmp = new ByteBuilder(s.Length * 3);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                int cp = char.ConvertToUtf32(c, s[i + 1]);
                i++;
                tmp.U8((byte)(0xF0 | cp >> 18));
                tmp.U8((byte)(0x80 | cp >> 12 & 0x3F));
                tmp.U8((byte)(0x80 | cp >> 6 & 0x3F));
                tmp.U8((byte)(0x80 | cp & 0x3F));
            }
            else if (c < 0x80)
            {
                tmp.U8((byte)c);
            }
            else if (c < 0x800)
            {
                tmp.U8((byte)(0xC0 | c >> 6));
                tmp.U8((byte)(0x80 | c & 0x3F));
            }
            else
            {
                // Also a lone surrogate: its code unit as three bytes.
                tmp.U8((byte)(0xE0 | c >> 12));
                tmp.U8((byte)(0x80 | c >> 6 & 0x3F));
                tmp.U8((byte)(0x80 | c & 0x3F));
            }
        }
        b.LenBytes(tmp.Span);
    }

    private static bool HasLoneSurrogate(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!char.IsSurrogate(c)) continue;
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                i++;
                continue;
            }
            return true;
        }
        return false;
    }

    public static string Decode(ReadOnlySpan<byte> d)
    {
        if (Utf8.IsValid(d)) return Encoding.UTF8.GetString(d);
        var sb = new StringBuilder(d.Length);
        int i = 0;
        while (i < d.Length)
        {
            byte b0 = d[i];
            if (b0 < 0x80)
            {
                sb.Append((char)b0);
                i++;
            }
            else if (b0 >= 0xC2 && b0 < 0xE0 && i + 1 < d.Length && IsCont(d[i + 1]))
            {
                sb.Append((char)((b0 & 0x1F) << 6 | d[i + 1] & 0x3F));
                i += 2;
            }
            else if (b0 >= 0xE0 && b0 < 0xF0 && i + 2 < d.Length && IsCont(d[i + 1]) && IsCont(d[i + 2]))
            {
                // Includes the surrogate range U+D800..U+DFFF, which strict UTF-8 refuses.
                sb.Append((char)((b0 & 0x0F) << 12 | (d[i + 1] & 0x3F) << 6 | d[i + 2] & 0x3F));
                i += 3;
            }
            else if (b0 >= 0xF0 && b0 < 0xF5 && i + 3 < d.Length && IsCont(d[i + 1]) && IsCont(d[i + 2]) && IsCont(d[i + 3]))
            {
                int cp = (b0 & 0x07) << 18 | (d[i + 1] & 0x3F) << 12 | (d[i + 2] & 0x3F) << 6 | d[i + 3] & 0x3F;
                if (cp is >= 0x10000 and <= 0x10FFFF) sb.Append(char.ConvertFromUtf32(cp));
                else sb.Append('\uFFFD');
                i += 4;
            }
            else
            {
                sb.Append('\uFFFD');
                i++;
            }
        }
        return sb.ToString();
    }

    private static bool IsCont(byte b) => (b & 0xC0) == 0x80;

    /// <summary>Decodes output the guest printed: UTF-8, with a replacement character for anything else.</summary>
    public static string DecodeLossy(ReadOnlySpan<byte> d) => Encoding.UTF8.GetString(d);
}
