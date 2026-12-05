namespace Cloakwing.Detection.Rules;

/// <summary>
/// Deterministic post-match validators. Each returns a verdict that the regex detector uses to
/// reject, confirm, or downgrade a candidate match.
/// </summary>
public enum ValidatorVerdict
{
    Valid,   // checksum passes; keep/boost
    Invalid, // checksum fails; reject candidate
    Skip     // validator not applicable to this value
}

public static class CheckSumValidators
{
    /// <summary>Standard Luhn mod-10 (credit/account numbers, and the NPI check digit).</summary>
    public static ValidatorVerdict Luhn(string value)
    {
        var digits = value.Where(char.IsDigit).ToArray();
        if (digits.Length < 2) return ValidatorVerdict.Skip;

        int sum = 0;
        bool alt = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int d = digits[i] - '0';
            if (alt) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
            alt = !alt;
        }
        return sum % 10 == 0 ? ValidatorVerdict.Valid : ValidatorVerdict.Invalid;
    }

    /// <summary>
    /// DEA registration: 2 letters + 7 digits; check digit = last digit of
    /// (d1 + d3 + d5) + 2*(d2 + d4 + d6). The first letter is a registrant-type code (validated
    /// against a fixed set in production).
    /// </summary>
    public static ValidatorVerdict DeaCheckDigit(string value)
    {
        var digits = value.Where(char.IsDigit).ToArray();
        if (digits.Length != 7) return ValidatorVerdict.Skip;

        int sum = (digits[0] - '0') + (digits[2] - '0') + (digits[4] - '0')
                + 2 * ((digits[1] - '0') + (digits[3] - '0') + (digits[5] - '0'));
        int check = sum % 10;
        return check == digits[6] - '0' ? ValidatorVerdict.Valid : ValidatorVerdict.Invalid;
    }

    public static ValidatorVerdict NotAllSameDigit(string value)
    {
        var digits = value.Where(char.IsDigit).ToArray();
        if (digits.Length < 2) return ValidatorVerdict.Skip;
        return digits.All(d => d == digits[0]) ? ValidatorVerdict.Invalid : ValidatorVerdict.Valid;
    }

    public static ValidatorVerdict NotSequential(string value)
    {
        var digits = value.Where(char.IsDigit).ToArray();
        if (digits.Length < 3) return ValidatorVerdict.Skip;

        bool ascending = true, descending = true;
        for (int i = 1; i < digits.Length; i++)
        {
            int d = digits[i] - digits[i - 1];
            if (d != 1) ascending = false;
            if (d != -1) descending = false;
        }
        return (ascending || descending) ? ValidatorVerdict.Invalid : ValidatorVerdict.Valid;
    }

    /// <summary>Reject impossible calendar dates (e.g. 02/31). Handles M/D/Y and ISO Y-M-D.</summary>
    public static ValidatorVerdict RealCalendarDate(string value)
    {
        var parts = value.Split('/', '-');
        if (parts.Length != 3) return ValidatorVerdict.Skip;

        if (!int.TryParse(parts[0], out int a) || !int.TryParse(parts[1], out int b)
            || !int.TryParse(parts[2], out int c))
            return ValidatorVerdict.Skip;

        // ISO Y-M-D (4-digit year first).
        if (a >= 1900 && a <= 2100)
            return DateTime.TryParse($"{a:D4}-{b:D2}-{c:D2}", out _)
                ? ValidatorVerdict.Valid : ValidatorVerdict.Invalid;

        // en-US default: month/day/year
        int year = c < 100 ? c + 2000 : c;
        int month = a, day = b;
        if (month is < 1 or > 12) (month, day) = (b, a); // try day/month
        if (month is < 1 or > 12 || day is < 1 or > 31) return ValidatorVerdict.Invalid;

        return DateTime.TryParse($"{year:D4}-{month:D2}-{day:D2}", out _)
            ? ValidatorVerdict.Valid
            : ValidatorVerdict.Invalid;
    }

    /// <summary>Resolve a validator id from the rule pack to a function.</summary>
    public static Func<string, ValidatorVerdict>? Resolve(string? id) => id?.ToLowerInvariant() switch
    {
        "luhn" => Luhn,
        "luhn_credit" => Luhn,
        "dea_check_digit" => DeaCheckDigit,
        "not_all_same_digit" => NotAllSameDigit,
        "not_sequential" => NotSequential,
        "real_calendar_date" => RealCalendarDate,
        _ => null
    };
}
