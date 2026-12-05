using System.Security.Cryptography;
using System.Text;

namespace Cloakwing.Masking;

/// <summary>
/// Deterministic synthetic-value generator ("realistic" placeholder style). Uses a hash of the
/// original value so the same value always yields the same synthetic value (consistent + reproducible),
/// while preserving type and shape.
/// </summary>
public sealed class RealisticValueGenerator
{
    private static readonly string[] FirstNames = { "Jordan", "Taylor", "Morgan", "Riley", "Casey", "Avery", "Quinn", "Reese" };
    private static readonly string[] LastNames = { "Whitfield", "Callahan", "Merrick", "Ashford", "Delgado", "Foster", "Branson", "Hale" };

    public string Generate(string entityType, string original, double confidence)
    {
        return entityType switch
        {
            "PERSON" => Name(original),
            "SSN" => Id(original, "###-##-####"),
            "MRN" => Id(original, "AA#######"),
            "PHONE" => Id(original, "(###) ###-####"),
            "EMAIL" => $"person{Hash(original) % 1000}@example.local",
            "DATE" => ShiftDate(original),
            "ZIP" => Id(original, "#####"),
            _ => Id(original, null), // preserve general shape
        };
    }

    private string Name(string original)
    {
        int h = Hash(original);
        return $"{FirstNames[h % FirstNames.Length]} {LastNames[(h >> 8) % LastNames.Length]}";
    }

    private string Id(string original, string? mask)
    {
        int h = Hash(original);
        var sb = new StringBuilder();
        foreach (var c in original)
        {
            if (char.IsDigit(c)) sb.Append((char)('0' + ((h + c) % 10)));
            else if (char.IsLetter(c))
            {
                char baseChar = char.IsUpper(c) ? 'A' : 'a';
                sb.Append((char)(baseChar + ((h + char.ToUpperInvariant(c)) % 26)));
                h = (h * 31 + c) & 0x7fffffff;
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static readonly string[] DateFormats =
    {
        "MM/dd/yyyy", "M/d/yyyy", "MM/dd/yy", "M/d/yy", "yyyy-MM-dd", "yyyy/MM/dd", "dd-MMM-yyyy", "d-MMM-yyyy",
        "MMM d, yyyy", "MMMM d, yyyy", "d MMM yyyy", "d MMMM yyyy", "MM-dd-yyyy", "M-d-yyyy", "dd.MM.yyyy",
    };

    // One offset per Windows account: every date moves by the same number of days, so the time
    // between two dates in a document is preserved while the real dates are hidden.
    private static readonly int DayOffset = 30 + Hash("date-shift|" + Environment.UserDomainName + "|" + Environment.UserName) % 300;

    /// <summary>
    /// Move a date back by the account's fixed offset, keeping the format it was written in.
    /// A date in a format not listed above is returned unchanged; the caller then uses a token.
    /// </summary>
    private static string ShiftDate(string original)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var format in DateFormats)
            if (DateTime.TryParseExact(original.Trim(), format, culture, System.Globalization.DateTimeStyles.None, out var date))
                return date.AddDays(-DayOffset).ToString(format, culture);
        return original;
    }

    private static int Hash(string value)
    {
        var bytes = Compat.Sha256(value);
        return BitConverter.ToInt32(bytes, 0) & 0x7fffffff;
    }
}
