using System.Text.Json;

namespace Cloakwing.Decision;

/// <summary>
/// The adaptive decision model: a random forest seeded with a cold-start policy that retrains
/// itself automatically from user accept/reject feedback. Retraining is in-process (milliseconds)
/// and happens whenever a threshold of new feedback examples accumulates, so the model improves
/// the more the user works with it — with no external runtime and no manual step.
///
/// Persistence (optional): the forest and feedback buffer are saved under a per-user folder so the
/// learned preferences survive restarts.
/// </summary>
public sealed class AdaptiveDecisionModel
{
    private readonly object _lock = new();
    private readonly int _retrainThreshold;
    private readonly int _nTrees;
    private readonly int _maxDepth;
    private readonly string? _dir;

    private RandomForest _forest;
    private readonly List<FeedbackExample> _feedback = new();

    public AdaptiveDecisionModel(int retrainThreshold = 20, string? persistDir = null,
                                 int nTrees = 30, int maxDepth = 8)
    {
        _retrainThreshold = retrainThreshold;
        _nTrees = nTrees;
        _maxDepth = maxDepth;
        _dir = persistDir;
        _forest = Train(Seed);
        Load();
    }

    public int FeedbackCount { get { lock (_lock) return _feedback.Count; } }

    public (bool ShouldMask, double Confidence) Predict(float[] features)
    {
        lock (_lock)
        {
            var p = _forest.PredictProbabilities(features);
            return (p[1] >= 0.5f, p[1]);
        }
    }

    /// <summary>Record a labeled example (mask = user approved masking). Triggers auto-retrain.</summary>
    public void RecordFeedback(float[] features, bool mask)
    {
        lock (_lock)
        {
            _feedback.Add(new FeedbackExample { Features = features, Mask = mask });
            SaveFeedback();

            if (_feedback.Count >= _retrainThreshold)
            {
                // Retrain on the cold-start seed + accumulated feedback (seed acts as a prior).
                var examples = Seed.Concat(_feedback).ToList();
                _forest = Train(examples);
                SaveModel();
            }
        }
    }

    private RandomForest Train(IEnumerable<FeedbackExample> examples)
    {
        var list = examples.ToList();
        if (list.Count == 0) list = Seed.ToList();
        var x = list.Select(e => e.Features).ToArray();
        var y = list.Select(e => e.Mask ? 1 : 0).ToArray();
        return RandomForest.Train(x, y, _nTrees, _maxDepth, minSamplesLeaf: 1, seed: 42);
    }

    // --- persistence ---

    private void Load()
    {
        if (_dir is null) return;
        try
        {
            Directory.CreateDirectory(_dir);
            var modelPath = Path.Combine(_dir, "decision-model.json");
            if (File.Exists(modelPath))
                _forest = RandomForest.FromJson(File.ReadAllText(modelPath));

            var feedbackPath = Path.Combine(_dir, "feedback.jsonl");
            if (File.Exists(feedbackPath))
                foreach (var line in File.ReadLines(feedbackPath))
                    if (JsonSerializer.Deserialize<FeedbackExample>(line) is { } e)
                        _feedback.Add(e);
        }
        catch { /* persistence is best-effort */ }
    }

    private void SaveModel()
    {
        if (_dir is null) return;
        try { File.WriteAllText(Path.Combine(_dir, "decision-model.json"), _forest.ToJson()); }
        catch { /* best-effort */ }
    }

    private void SaveFeedback()
    {
        if (_dir is null) return;
        try
        {
            var path = Path.Combine(_dir, "feedback.jsonl");
            var e = _feedback[^1];
            File.AppendAllText(path, JsonSerializer.Serialize(e) + Environment.NewLine);
        }
        catch { /* best-effort */ }
    }

    private sealed class FeedbackExample
    {
        public float[] Features { get; set; } = Array.Empty<float>();
        public bool Mask { get; set; }
    }

    // --- cold-start seed policy ---

    // 14-feature order (see DecisionFeatures): source, confidence, ner_conf, ocr_conf, format,
    // is_table_cell, is_heading, is_header, cell_type, page, pos_x, pos_y, header_keyword, category.
    private static readonly FeedbackExample[] Seed = new[]
    {
        // High-confidence rules hits -> mask, in any context (plain text and structured).
        SeedEx(new[] { 0f, 0.97f, 0f, 0f, 0f, 0f, 0f, 0f, 4f, 0f, 0f, 0f, 0f, 3f }, true), // SSN in plain text
        SeedEx(new[] { 0f, 0.95f, 0f, 0f, 0f, 0f, 0f, 0f, 4f, 0f, 0f, 0f, 0f, 4f }, true), // phone in plain text
        SeedEx(new[] { 0f, 0.96f, 0f, 0f, 0f, 0f, 0f, 0f, 4f, 0f, 0f, 0f, 0f, 4f }, true), // email in plain text
        SeedEx(new[] { 0f, 0.98f, 0f, 0f, 1f, 1f, 0f, 0f, 0f, 0f, 0f, 0f, 1f, 3f }, true), // SSN in xlsx "SSN" col
        SeedEx(new[] { 0f, 0.95f, 0f, 0f, 1f, 1f, 0f, 0f, 2f, 0f, 0f, 0f, 1f, 5f }, true), // date in "DOB" col
        SeedEx(new[] { 0f, 0.90f, 0f, 0f, 2f, 1f, 0f, 0f, 0f, 0f, 0f, 0f, 1f, 0f }, true), // person in docx table
        SeedEx(new[] { 0f, 0.92f, 0f, 0f, 1f, 1f, 0f, 0f, 0f, 0f, 0f, 0f, 1f, 4f }, true), // phone in "Phone" col
        // Model-only low-confidence hits -> review (don't auto-mask).
        SeedEx(new[] { 3f, 0.55f, 0.55f, 0f, 0f, 0f, 0f, 0f, 4f, 0f, 0f, 0f, 0f, 0f }, false), // low-conf NER
        SeedEx(new[] { 3f, 0.60f, 0.60f, 0f, 0f, 0f, 1f, 0f, 4f, 0f, 0f, 0f, 0f, 1f }, false),
        SeedEx(new[] { 3f, 0.50f, 0.50f, 0f, 0f, 0f, 0f, 0f, 4f, 0f, 0f, 0f, 0f, 6f }, false),
        SeedEx(new[] { 4f, 0.40f, 0f, 0.40f, 3f, 0f, 0f, 0f, 4f, 1f, 0.2f, 0.8f, 0f, 6f }, false), // low-conf OCR
    };

    private static FeedbackExample SeedEx(float[] features, bool mask) => new() { Features = features, Mask = mask };
}
