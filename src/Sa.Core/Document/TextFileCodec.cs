using System.Globalization;
using System.Text;

namespace Cloakwing.Document;

/// <summary>How a text file was stored, so a masked copy can be written back the same way.</summary>
/// <param name="Encoding">Encoder/decoder for the content (never emits its own byte-order mark).</param>
/// <param name="Preamble">The byte-order mark the file started with (empty when it had none).</param>
/// <param name="DisplayName">Name shown to the user, in Notepad's wording (e.g. "UTF-8 with BOM").</param>
public sealed record TextEncodingInfo(Encoding Encoding, byte[] Preamble, string DisplayName);

/// <summary>
/// Reads and writes plain-text files (CSV, TSV, TXT, Markdown) the way Notepad does: honour a
/// byte-order mark, otherwise accept valid UTF-8, otherwise fall back to the system ANSI code page.
/// Instruments and Excel regularly produce ANSI and UTF-16 files; decoding those as UTF-8 would
/// garble every accented character and write the damage into the masked copy.
/// </summary>
public static class TextFileCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static TextFileCodec()
    {
        // Windows code pages (1252 and friends) are not built into .NET; this provider adds them.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>Decode file bytes to text (without any byte-order mark) and report the encoding found.</summary>
    public static string Decode(byte[] bytes, out TextEncodingInfo info)
    {
        int n = bytes.Length;

        if (n >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            info = new TextEncodingInfo(new UTF8Encoding(false), new byte[] { 0xEF, 0xBB, 0xBF }, "UTF-8 with BOM");
            return info.Encoding.GetString(bytes, 3, n - 3);
        }
        if (n >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0)
        {
            info = new TextEncodingInfo(new UTF32Encoding(bigEndian: false, byteOrderMark: false), new byte[] { 0xFF, 0xFE, 0, 0 }, "UTF-32 LE");
            return info.Encoding.GetString(bytes, 4, n - 4);
        }
        if (n >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            info = new TextEncodingInfo(new UnicodeEncoding(bigEndian: false, byteOrderMark: false), new byte[] { 0xFF, 0xFE }, "UTF-16 LE");
            return info.Encoding.GetString(bytes, 2, n - 2);
        }
        if (n >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            info = new TextEncodingInfo(new UnicodeEncoding(bigEndian: true, byteOrderMark: false), new byte[] { 0xFE, 0xFF }, "UTF-16 BE");
            return info.Encoding.GetString(bytes, 2, n - 2);
        }

        if (LooksLikeUtf16(bytes, out bool bigEndian))
        {
            info = new TextEncodingInfo(new UnicodeEncoding(bigEndian, byteOrderMark: false), Array.Empty<byte>(),
                                        bigEndian ? "UTF-16 BE" : "UTF-16 LE");
            return info.Encoding.GetString(bytes);
        }

        try
        {
            string text = StrictUtf8.GetString(bytes);
            info = new TextEncodingInfo(new UTF8Encoding(false), Array.Empty<byte>(), "UTF-8");
            return text;
        }
        catch (DecoderFallbackException)
        {
            // Not valid UTF-8: a legacy single-byte file. Use the PC's ANSI code page, as Notepad does.
            var ansi = AnsiEncoding();
            info = new TextEncodingInfo(ansi, Array.Empty<byte>(), "ANSI");
            return ansi.GetString(bytes);
        }
    }

    public static string Decode(byte[] bytes) => Decode(bytes, out _);

    /// <summary>Encode text back to bytes in the original encoding, restoring the original byte-order mark.</summary>
    public static byte[] Encode(string text, TextEncodingInfo info)
    {
        byte[] body = info.Encoding.GetBytes(text);
        if (info.Preamble.Length == 0) return body;
        var all = new byte[info.Preamble.Length + body.Length];
        info.Preamble.CopyTo(all, 0);
        body.CopyTo(all, info.Preamble.Length);
        return all;
    }

    private static Encoding AnsiEncoding()
    {
        try
        {
            int codePage = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            return Encoding.GetEncoding(codePage > 0 ? codePage : 1252);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.GetEncoding(1252);
        }
    }

    /// <summary>
    /// UTF-16 without a byte-order mark: mostly-ASCII text shows up as a zero in every other byte.
    /// </summary>
    private static bool LooksLikeUtf16(byte[] bytes, out bool bigEndian)
    {
        bigEndian = false;
        int n = Math.Min(bytes.Length & ~1, 8192);
        if (n < 8) return false;

        int evenZeros = 0, oddZeros = 0;
        for (int i = 0; i < n; i += 2)
        {
            if (bytes[i] == 0) evenZeros++;
            if (bytes[i + 1] == 0) oddZeros++;
        }
        int pairs = n / 2;
        if (oddZeros > pairs * 0.4 && evenZeros < pairs * 0.05) { bigEndian = false; return true; }
        if (evenZeros > pairs * 0.4 && oddZeros < pairs * 0.05) { bigEndian = true; return true; }
        return false;
    }
}
