using System.Security.Cryptography;
using System.Text;

namespace Cloakwing;

/// <summary>Helpers for things newer runtimes have built in; the core targets netstandard2.0.</summary>
internal static class Compat
{
    public static string Sha256Hex(byte[] bytes)
    {
        using var sha = SHA256.Create();
        var sb = new StringBuilder(64);
        foreach (byte b in sha.ComputeHash(bytes)) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    public static byte[] Sha256(string text)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(Encoding.UTF8.GetBytes(text));
    }

    public static bool ContainsIgnoreCase(this string s, string value) =>
        s.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

    public static bool Has(this string s, string value, StringComparison comparison) =>
        s.IndexOf(value, comparison) >= 0;

    public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;
    public static double Clamp(double value, double min, double max) => value < min ? min : value > max ? max : value;

    public static void Deconstruct<TKey, TValue>(this KeyValuePair<TKey, TValue> pair, out TKey key, out TValue value)
    {
        key = pair.Key;
        value = pair.Value;
    }
}
