using System.Text;

namespace Cloakwing.Detection.Nlp;

/// <summary>A WordPiece subword token with its character offsets in the source text.</summary>
public sealed record WordPieceToken(string Token, int Start, int End)
{
    public bool IsSpecial => Start < 0;
}

/// <summary>
/// Minimal WordPiece tokenizer for the BERT-Lite model. Reads a <c>vocab.txt</c> (one token per
/// line). Mirrors the tokenizer used at ONNX export so subword boundaries match the training data.
/// </summary>
public sealed class WordPieceTokenizer
{
    private const string Unk = "[UNK]";
    private const string Cls = "[CLS]";
    private const string Sep = "[SEP]";
    private const string Prefix = "##";

    private readonly Dictionary<string, int> _vocab;
    private readonly Dictionary<int, string> _idToToken;
    private readonly bool _lowercase;

    public WordPieceTokenizer(string vocabPath, bool lowercase = true)
    {
        _lowercase = lowercase;
        _vocab = new Dictionary<string, int>(StringComparer.Ordinal);
        _idToToken = new Dictionary<int, string>();
        var lines = File.ReadLines(vocabPath);
        int id = 0;
        foreach (var line in lines)
        {
            var t = line.Trim();
            if (t.Length > 0 && !_vocab.ContainsKey(t)) { _vocab[t] = id; _idToToken[id] = t; id++; }
        }
    }

    public int VocabSize => _vocab.Count;

    /// <summary>Look up a token's vocab id (falls back to [UNK]).</summary>
    public int LookupId(string token) => _vocab.TryGetValue(token, out var id) ? id : _vocab[Unk];

    /// <summary>Decode a vocab id back to a token string (subword "##" prefix stripped).</summary>
    public string Decode(int id) => _idToToken.TryGetValue(id, out var t)
        ? (t.StartsWith(Prefix, StringComparison.Ordinal) ? t[Prefix.Length..] : t)
        : Unk;

    public int ClsId => LookupId(Cls);
    public int SepId => LookupId(Sep);
    public int PadId => LookupId("[PAD]");
    public int MaskId => LookupId("[MASK]");
    public int UnkId => LookupId(Unk);

    /// <summary>Tokenize text into subword tokens with offsets; special tokens have Start &lt; 0.</summary>
    public List<WordPieceToken> Tokenize(string text)
    {
        var result = new List<WordPieceToken> { new(Cls, -1, -1) };

        foreach (var basic in BasicTokens(text))
        {
            string token = basic.Value;
            // Preserve bracketed special tokens ([MASK], [CLS], ...) verbatim — they are case-sensitive.
            bool isSpecial = token.Length >= 2 && token[0] == '[' && token[^1] == ']';
            if (_lowercase && !isSpecial) token = token.ToLowerInvariant();

            if (_vocab.ContainsKey(token))
            {
                result.Add(new WordPieceToken(token, basic.Start, basic.End));
                continue;
            }

            // Very long "words" (hashes, base64) are unknown by definition; matching them is quadratic.
            if (token.Length > 100)
            {
                result.Add(new WordPieceToken(Unk, basic.Start, basic.End));
                continue;
            }

            // Greedy longest-match with "##" continuation.
            int wordFirst = result.Count;
            int start = 0;
            bool isFirst = true;
            while (start < token.Length)
            {
                int end = token.Length;
                string? sub = null;
                while (start < end)
                {
                    string candidate = (isFirst ? "" : Prefix) + token[start..end];
                    if (_vocab.ContainsKey(candidate)) { sub = candidate; break; }
                    end--;
                }
                if (sub is null)
                {
                    // As in BERT: a word that cannot be fully split becomes ONE [UNK], not a partial
                    // prefix plus [UNK] (which cut names after their first letter).
                    result.RemoveRange(wordFirst, result.Count - wordFirst);
                    result.Add(new WordPieceToken(Unk, basic.Start, basic.End));
                    break;
                }
                result.Add(new WordPieceToken(sub, basic.Start + start, basic.Start + end));
                start = end;
                isFirst = false;
            }
        }

        result.Add(new WordPieceToken(Sep, -1, -1));
        return result;
    }

    private static readonly HashSet<string> Specials = new(StringComparer.Ordinal) { "[CLS]", "[SEP]", "[MASK]", "[PAD]", "[UNK]" };

    private static IEnumerable<RawToken> BasicTokens(string text)
    {
        // Whitespace/punctuation split with offset tracking. Bracketed tokens ([MASK]) stay whole.
        int start = 0, i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '[')
            {
                // Only real special tokens such as [MASK] stay whole; any other bracket is punctuation.
                int close = text.IndexOf(']', i, Math.Min(12, text.Length - i));
                if (close >= 0 && Specials.Contains(text[i..(close + 1)]))
                {
                    if (i > start) yield return new RawToken(text[start..i], start, i);
                    yield return new RawToken(text[i..(close + 1)], i, close + 1);
                    i = close + 1;
                    start = i;
                    continue;
                }
            }
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c) && c != '_')
            {
                if (i > start) yield return new RawToken(text[start..i], start, i);
                // Emit punctuation as its own token (except underscores kept in words).
                if (char.IsPunctuation(c) && c != '_') yield return new RawToken(c.ToString(), i, i + 1);
                i++;
                start = i;
            }
            else
            {
                i++;
            }
        }
        if (start < text.Length) yield return new RawToken(text[start..], start, text.Length);
    }

    private readonly record struct RawToken(string Value, int Start, int End);
}
