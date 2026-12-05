using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Cloakwing.Detection.Nlp;

/// <summary>
/// BERT NER detector — the ML "recall safety net". Runs a fine-tuned token-classification model
/// (default: <c>dslim/bert-base-NER</c>, MIT, CoNLL-2003 PER/ORG/LOC/MISC) via ONNX Runtime on CPU.
/// Every model-only hit is flagged <c>NeedsReview = true</c>.
///
/// The model is swappable: MobileBERT (or any BERT with the WordPiece 30,522 vocab) can be
/// fine-tuned for NER and dropped in by pointing at its ONNX export + labels.json (see
/// docs/04-bert-lite-model.md).
/// </summary>
public sealed class BertNerDetector : INameDetector, IDisposable
{
    public string Name => "bert_ner";

    private static readonly Dictionary<string, string> TypeMap = new(StringComparer.Ordinal)
    {
        ["PER"] = "PERSON",
        ["ORG"] = "ORG",
        ["LOC"] = "LOC",
        ["MISC"] = "MISC",
    };

    private readonly InferenceSession _session;
    private readonly WordPieceTokenizer _tokenizer;
    private readonly string[] _labels;   // id -> label (e.g. "O", "B-PER", ...)
    private readonly int _maxLength;

    public BertNerDetector(string modelPath, string vocabPath, string labelsJsonPath, int maxLength = 256)
    {
        _session = new InferenceSession(modelPath);
        _tokenizer = new WordPieceTokenizer(vocabPath, lowercase: false); // dslim/bert-base-NER is cased
        _labels = LoadLabels(labelsJsonPath);
        _maxLength = maxLength;
    }

    /// <summary>Share of the last text that was analysed (1.0 = all of it; less when the time limit hit).</summary>
    public double LastCoverage { get; private set; } = 1.0;

    /// <summary>Upper bound on one detection run, so a very large file cannot hang the app.</summary>
    public TimeSpan Budget { get; set; } = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Detect names across the WHOLE text. The model reads at most <c>maxLength</c> tokens at a
    /// time, so the text is fed in consecutive windows, cut at line breaks where possible so a name
    /// is not split in two. Windows without any words (pure numbers) are skipped.
    /// </summary>
    public IEnumerable<DetectionHit> Detect(string text, DetectionContext context)
    {
        var hits = DetectFrom(text, 0, Budget, out int next);
        LastNext = next;
        LastCoverage = text.Length == 0 ? 1.0 : Math.Clamp((double)next / text.Length, 0, 1);
        return hits;
    }

    /// <summary>Where the last <see cref="Detect"/> run stopped (the text length when it finished).</summary>
    public int LastNext { get; private set; }

    /// <summary>
    /// Check for names starting at character <paramref name="from"/> and stop once
    /// <paramref name="budget"/> is used up. <paramref name="next"/> is where to resume, or the text
    /// length when the end was reached. Always makes progress, so repeated calls finish the file.
    /// </summary>
    public List<DetectionHit> DetectFrom(string text, int from, TimeSpan budget, out int next)
    {
        var hits = new List<DetectionHit>();
        next = text.Length;
        if (from >= text.Length || string.IsNullOrWhiteSpace(text)) return hits;

        // Work on the remainder; offsets are shifted back when the hits are returned.
        string rest = from == 0 ? text : text[from..];
        var content = WordTokens(_tokenizer.Tokenize(rest));
        int capacity = _maxLength - 2;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        int pos = 0;
        while (pos < content.Count)
        {
            if (pos > 0 && clock.Elapsed > budget)
            {
                next = from + content[pos].Start;
                break;
            }
            int end = Math.Min(pos + capacity, content.Count);
            if (end < content.Count) end = CutPoint(rest, content, pos, end);
            hits.AddRange(RunWindow(content, pos, end, rest));
            pos = end;
        }

        if (from == 0) return hits;
        return hits.Select(h => h with { Start = h.Start + from, End = h.End + from }).ToList();
    }

    /// <summary>
    /// Keep only the tokens that can be part of a name: words, plus one separator between groups of
    /// words. Numbers and symbols carry no name information and, in spreadsheets and CSV files, make
    /// up most of the text; dropping them makes detection several times faster.
    /// </summary>
    private static List<WordPieceToken> WordTokens(List<WordPieceToken> all)
    {
        var kept = new List<WordPieceToken>(all.Count / 2);
        bool lastWasSeparator = true;
        for (int i = 1; i < all.Count - 1; i++)
        {
            var t = all[i];
            bool hasLetter = false;
            foreach (char c in t.Token) if (char.IsLetter(c)) { hasLetter = true; break; }
            if (hasLetter) { kept.Add(t); lastWasSeparator = false; }
            else if (!lastWasSeparator && t.Token.StartsWith("##", StringComparison.Ordinal)) kept.Add(t); // rest of a word: INCA|##12|##34
            else if (!lastWasSeparator && t.Token is "," or "." or ";" or ":") { kept.Add(t); lastWasSeparator = true; }
        }
        return kept;
    }

    /// <summary>Prefer to end a window at a line break, else at the start of a word.</summary>
    private static int CutPoint(string text, List<WordPieceToken> content, int pos, int end)
    {
        int floor = pos + (end - pos) / 2;
        for (int k = end; k > floor; k--)
            if (text.AsSpan(content[k - 1].End, content[k].Start - content[k - 1].End).Contains('\n')) return k;
        for (int k = end; k > floor; k--)
            if (!content[k].Token.StartsWith("##", StringComparison.Ordinal)) return k;
        return end;
    }

    private List<DetectionHit> RunWindow(List<WordPieceToken> content, int from, int to, string text)
    {
        var tokens = new List<WordPieceToken>(to - from + 2) { new("[CLS]", -1, -1) };
        tokens.AddRange(content.GetRange(from, to - from));
        tokens.Add(new WordPieceToken("[SEP]", -1, -1));
        int n = tokens.Count;
        var (inputIds, attentionMask, tokenTypeIds) = Encode(tokens, n);

        using var results = _session.Run(new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, new[] { 1, _maxLength })),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, new[] { 1, _maxLength })),
            NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(tokenTypeIds, new[] { 1, _maxLength })),
        });

        var logits = results.First(r => r.Name == "logits").AsTensor<float>();
        int numLabels = logits.Dimensions[2];

        var predictions = new string[n];
        var scores = new float[n];
        for (int t = 0; t < n; t++)
        {
            int best = 0;
            float max = float.NegativeInfinity;
            for (int l = 0; l < numLabels; l++)
            {
                float v = logits[0, t, l];
                if (v > max) { max = v; best = l; }
            }
            // Softmax probability of the predicted label: the real model confidence.
            float sum = 0f;
            for (int l = 0; l < numLabels; l++)
                sum += MathF.Exp(logits[0, t, l] - max);
            scores[t] = MathF.Exp(logits[0, t, best] - max) / sum;
            predictions[t] = best < _labels.Length ? _labels[best] : "O";
        }

        return Aggregate(tokens, predictions, scores, n, text).ToList();
    }

    private (long[], long[], long[]) Encode(List<WordPieceToken> tokens, int n)
    {
        var ids = new long[_maxLength];
        var mask = new long[_maxLength];
        var types = new long[_maxLength];
        for (int i = 0; i < n; i++)
        {
            ids[i] = _tokenizer.LookupId(tokens[i].Token);
            mask[i] = 1;
            types[i] = 0;
        }
        return (ids, mask, types);
    }

    /// <summary>
    /// Aggregate subword predictions into word-level BIO spans, mapping back to character offsets.
    /// Words are reconstructed using the "##" continuation prefix. PERSON names, ORG (institute)
    /// names, and LOC (address/location) are auto-approved so they are censored on the first pass;
    /// only the noisy MISC catch-all stays review-gated.
    /// </summary>
    private static IEnumerable<DetectionHit> Aggregate(List<WordPieceToken> tokens, string[] predictions,
                                                       float[] scores, int n, string text)
    {
        var words = new List<(int Start, int End, string Label, float Score)>();
        for (int i = 0; i < n; i++)
        {
            if (tokens[i].IsSpecial) continue;
            string tok = tokens[i].Token;
            if (tok.StartsWith("##", StringComparison.Ordinal))
            {
                if (words.Count > 0) words[^1] = (words[^1].Start, tokens[i].End, words[^1].Label, words[^1].Score);
            }
            else
            {
                words.Add((tokens[i].Start, tokens[i].End, predictions[i], scores[i]));
            }
        }

        for (int w = 0; w < words.Count; w++)
        {
            string label = words[w].Label;
            if (label.Length < 2 || !label.StartsWith("B-", StringComparison.Ordinal)) continue;
            string rawType = label[2..];
            int endW = w;
            while (endW + 1 < words.Count && words[endW + 1].Label == "I-" + rawType) endW++;

            string entityType = TypeMap.TryGetValue(rawType, out var mapped) ? mapped : rawType;

            yield return new DetectionHit
            {
                EntityType = entityType,
                Start = words[w].Start,
                End = words[endW].End,
                Value = text[words[w].Start..words[endW].End],
                Source = DetectionSource.BertNer,
                Confidence = Math.Clamp(words[w].Score, 0f, 1f),
                NeedsReview = entityType == "MISC", // names / institutes / addresses censored; misc reviewed
                RuleId = "bert_ner",
            };
            w = endW;
        }
    }

    private static string[] LoadLabels(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var map = new SortedDictionary<int, string>();
        foreach (var p in doc.RootElement.EnumerateObject())
            if (int.TryParse(p.Name, out var id)) map[id] = p.Value.GetString() ?? "O";
        return map.Values.ToArray();
    }

    public void Dispose() => _session.Dispose();
}
