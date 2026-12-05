using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Cloakwing.Audit;
using Cloakwing.Decision;
using Cloakwing.Detection;
using Cloakwing.Detection.Rules;
using Cloakwing.Document;
using Cloakwing.Masking;
using Cloakwing.Model;

namespace Cloakwing.Engine;

/// <summary>
/// Orchestrates the full detect → resolve → mask → (rehydrate) pipeline. This is the object the
/// local service wraps; integrations never touch detectors directly.
/// </summary>
public sealed class MaskingEngine
{
    private readonly IReadOnlyList<IDetector> _detectors;
    private readonly Resolver _resolver;
    private readonly Pseudonymizer _pseudonymizer = new();
    private readonly IVault _vault;
    private readonly IAuditLog _audit;
    private readonly ILogger _log;
    private readonly Policy _policy;
    private readonly AdaptiveDecisionModel? _decision;
    private readonly LearnedPatterns? _learned;
    private readonly HashSet<string> _allowTokens;
    // Per-session in-memory caches (production: derived from the vault + audit).
    private readonly Dictionary<string, List<(string Placeholder, string Original)>> _sessionMap = new();
    private readonly Dictionary<string, List<DetectionHit>> _sessionDetections = new();
    private readonly Dictionary<string, SessionInfo> _sessionInfo = new();

    public MaskingEngine(IReadOnlyList<RulePack> packs, Policy policy, IVault vault, IAuditLog audit,
                         INameDetector? ner = null, AdaptiveDecisionModel? decision = null,
                         ILogger? logger = null, string? assetBaseDir = null, LearnedPatterns? learned = null)
    {
        _learned = learned;
        _policy = policy;
        _vault = vault;
        _audit = audit;
        _decision = decision;
        _log = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        var detectors = new List<IDetector>
        {
            new RegexRuleDetector(packs.SelectMany(p => p.Detectors)),
            new DictionaryDetector(packs.SelectMany(p => p.Dictionaries), assetBaseDir ?? AppContext.BaseDirectory),
            new ContextRuleDetector(packs.SelectMany(p => p.ContextRules)),
        };
        if (ner is not null) detectors.Add(ner);
        _detectors = detectors;

        var allowlist = packs.SelectMany(p => p.Allowlists.PublicTerms).ToList();
        _resolver = new Resolver(allowlist);
        _allowTokens = DetectionCleaner.TermTokens(allowlist);
    }

    /// <summary>
    /// Share of the last analysed text that name detection reached (1.0 = all of it). Below 1 when
    /// a very large file hit the time limit; the UI tells the user.
    /// </summary>
    public double NameCoverage { get; private set; } = 1.0;

    /// <summary>Run detection only (used by the review UI and the `scan` CLI).</summary>
    public IReadOnlyList<ResolvedDetection> Detect(string text, bool isOcrText = false)
    {
        var context = new DetectionContext(isOcrText, _policy.Name);
        var raw = _detectors.SelectMany(d => d.Detect(text, context)).ToList();
        NameCoverage = _detectors.OfType<INameDetector>().FirstOrDefault()?.LastCoverage ?? 1.0;
        var cleaned = DetectionCleaner.Clean(text, _resolver.Resolve(raw), _allowTokens);
        return DetectionCleaner.Propagate(text, cleaned, _allowTokens);
    }

    /// <summary>
    /// Shape raw detections to the document: tables are decided column by column, running text has
    /// neighbouring detections merged ("Dr. Mark Spielberg MD PhD" is one PERSON).
    /// </summary>
    private IReadOnlyList<ResolvedDetection> Shape(ReviewDocument doc, IReadOnlyList<ResolvedDetection> detections,
                                                    out TablePlan? plan)
    {
        plan = null;
        if (doc.HasTables)
        {
            var shaped = TableAnalyzer.Apply(doc.FullText, doc.Blocks, detections, out var p);
            plan = p;
            // A value masked in its own column is masked in free text as well ("Spouse Ingeborg
            // Wojcik called" in a Notes column). Cells already decided are left as they are.
            var known = new HashSet<ResolvedDetection>(shaped);
            detections = DetectionCleaner.Propagate(doc.FullText, shaped, _allowTokens)
                .Where(d => known.Contains(d) || !p.IsSettled(d.Start, d.End)).ToList();
            if (doc.Blocks.All(b => b.Tabular)) return detections;
        }
        return DetectionGrouper.GroupRuns(doc.FullText, detections, plan);
    }

    /// <summary>Mask text. Returns the masked string, the session id, and detections for review.</summary>
    public MaskedTextResult MaskText(string text, string? sessionId = null, bool autoApproveRules = true,
                                     string maskStyle = "token")
    {
        // Same shaping as the review path, so pasted CSV is read as a table here too.
        IReadOnlyList<ResolvedDetection> resolved;
        using (var pasted = ReviewDocument.FromText(text))
            resolved = Shape(pasted, Detect(text), out _);
        _log.LogDebug("mask_text: {Count} resolved detections for session {Session}", resolved.Count, sessionId);

        // Decide mask/don't-mask per detection: the random forest (if present) or the deterministic
        // fallback (rule-only high-confidence hits auto-approve; model-only hits stay review-gated).
        var approved = resolved.Where(d => ShouldMask(d, null, autoApproveRules)).ToList();

        sessionId ??= _vault.CreateSession(_policy.Name, projectId: null, _policy.ExpiryDays, _policy.Fingerprint);

        var result = _pseudonymizer.Mask(text, approved, sessionId, maskStyle, _vault);

        // Cache for rehydration + review.
        if (!_sessionMap.ContainsKey(sessionId)) _sessionMap[sessionId] = new();
        if (!_sessionDetections.ContainsKey(sessionId)) _sessionDetections[sessionId] = new();
        _sessionMap[sessionId].AddRange(result.Mappings.Where(m => !Pseudonymizer.IsIrreversible(m.EntityType)).Select(m => (m.Placeholder, m.Original)));
        _sessionDetections[sessionId].AddRange(rawToDetections(resolved));

        var replacements = result.Mappings.Select(m => new Replacement(m.Start, m.End, m.Placeholder)).ToList();

        _audit.Append(new AuditEntry
        {
            User = Environment.UserName,
            TimestampUtc = DateTimeOffset.UtcNow,
            Action = "mask",
            SessionId = sessionId,
            InputHash = Sha256(text),
            OutputHash = Sha256(result.MaskedText),
            PolicyVersion = _policy.Version,
            ConfigFingerprint = _policy.Fingerprint,
            // Types and offsets only: original values must never enter the audit trail.
            DetectionsJson = System.Text.Json.JsonSerializer.Serialize(
                resolved.Select(r => new { r.EntityType, r.Start, r.End, r.NeedsReview })),
        });

        return new MaskedTextResult(result.MaskedText, sessionId, resolved, replacements);
    }

    /// <summary>
    /// Mask a structurally-parsed document (xlsx/docx/pdf). Detections are mapped to their structural
    /// context (column/row header, page location, heading/table) and passed to the decision layer so
    /// it can learn per-context masking preferences (e.g. "always mask the SSN column").
    /// </summary>
    public MaskedTextResult MaskStructured(StructuredDocument doc, string? sessionId = null,
                                           bool autoApproveRules = true, string maskStyle = "token")
    {
        var resolved = Detect(doc.FullText);
        var approved = resolved
            .Where(d => ShouldMask(d, FindContext(d, doc.Spans), autoApproveRules))
            .ToList();

        sessionId ??= _vault.CreateSession(_policy.Name, projectId: null, _policy.ExpiryDays, _policy.Fingerprint);
        var result = _pseudonymizer.Mask(doc.FullText, approved, sessionId, maskStyle, _vault);

        if (!_sessionMap.ContainsKey(sessionId)) _sessionMap[sessionId] = new();
        if (!_sessionDetections.ContainsKey(sessionId)) _sessionDetections[sessionId] = new();
        _sessionMap[sessionId].AddRange(result.Mappings.Where(m => !Pseudonymizer.IsIrreversible(m.EntityType)).Select(m => (m.Placeholder, m.Original)));
        _sessionDetections[sessionId].AddRange(rawToDetections(resolved));

        var replacements = result.Mappings.Select(m => new Replacement(m.Start, m.End, m.Placeholder)).ToList();

        _audit.Append(new AuditEntry
        {
            User = Environment.UserName,
            TimestampUtc = DateTimeOffset.UtcNow,
            Action = "mask",
            SessionId = sessionId,
            InputHash = Sha256(doc.FullText),
            OutputHash = Sha256(result.MaskedText),
            PolicyVersion = _policy.Version,
            ConfigFingerprint = _policy.Fingerprint,
            // Types and offsets only: original values must never enter the audit trail.
            DetectionsJson = System.Text.Json.JsonSerializer.Serialize(
                resolved.Select(r => new { r.EntityType, r.Start, r.End, r.NeedsReview })),
        });

        return new MaskedTextResult(result.MaskedText, sessionId, resolved, replacements);
    }

    /// <summary>
    /// Decide whether to mask a detection. Explicitly auto-approved detections (deterministic
    /// rule/dictionary policy) always mask — the validated core takes precedence and the adaptive
    /// layer does not override it. Only "needs review" detections go through the random forest.
    private bool ShouldMask(ResolvedDetection d, StructuralContext? ctx, bool autoApproveRules)
    {
        if (!d.NeedsReview) return true;

        if (_decision is not null)
        {
            var hit = new DetectionHit
            {
                EntityType = d.EntityType,
                Start = d.Start,
                End = d.End,
                Value = d.Value,
                Source = d.Evidence.FirstOrDefault()?.Source ?? DetectionSource.Rules,
                Confidence = d.Confidence,
                OcrConfidence = d.OcrConfidence,
            };
            var (shouldMask, _) = _decision.Predict(DecisionFeatures.From(hit, ctx).ToArray());
            return shouldMask;
        }

        // No decision layer: conservative default — review-gated detections are not auto-masked.
        return false;
    }

    /// <summary>
    /// Record a user accept/reject decision as feedback for the adaptive decision model. This is the
    /// "seamless training" hook: the model retrains itself automatically once enough feedback is
    /// collected. Called from the review UI / service when the user approves or rejects a detection.
    /// </summary>
    public void RecordFeedback(ResolvedDetection d, StructuralContext? ctx, bool mask)
    {
        if (_decision is null) return;
        var hit = new DetectionHit
        {
            EntityType = d.EntityType,
            Start = d.Start,
            End = d.End,
            Value = d.Value,
            Source = d.Evidence.FirstOrDefault()?.Source ?? DetectionSource.Rules,
            Confidence = d.Confidence,
            OcrConfidence = d.OcrConfidence,
        };
        _decision.RecordFeedback(DecisionFeatures.From(hit, ctx).ToArray(), mask);
    }

    private static StructuralContext? FindContext(ResolvedDetection d, IReadOnlyList<StructuredSpan> spans)
    {
        foreach (var s in spans)
            if (s.Start <= d.Start && d.End <= s.End) return s.Context;
        foreach (var s in spans)
            if (s.Start < d.End && d.Start < s.End) return s.Context;
        return null;
    }

    /// <summary>
    /// Mask a whole file and return the masked bytes. For .docx/.xlsx the placeholders are written
    /// back into the document (preserving formatting); for other formats the masked text is returned
    /// as-is. PDF/image redaction is intentionally deferred to a later update.
    /// </summary>
    public FileMaskResult MaskFileBytes(byte[] bytes, string extension, string? sessionId = null,
                                        bool autoApproveRules = true, string maskStyle = "token")
    {
        // Every supported type goes through the review path with a complete name check, so the
        // result does not depend on timing and text files keep their encoding.
        string ext = ReviewDocument.IsSupported(extension) ? extension : ".txt";
        using var doc = ReviewDocument.Open(bytes, ext);
        var spans = AnalyzeFull(doc).Where(r => r.MaskByDefault)
            .Select(r => new ReviewSpan(r.Detection.Start, r.Detection.End, r.Detection.EntityType));
        return MaskReviewed(doc, spans, sessionId, maskStyle);
    }

    // ---------------------------------------------------------------------------------------------
    // Interactive review (desktop UI): analyze once, let the user decide, then mask exactly the
    // spans the user approved.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Detect everything in a document and report, per detection, whether the engine would mask it
    /// by default. Nothing is written and no session is created.
    /// </summary>
    public IReadOnlyList<ReviewDetection> Analyze(ReviewDocument doc)
    {
        // First pass: rules on the whole file, names for a short moment only so the file opens at
        // once. The caller finishes the name check with AnalyzeNames while the user reviews.
        var ner = _detectors.OfType<INameDetector>().FirstOrDefault();
        var fullBudget = ner?.Budget ?? TimeSpan.Zero;
        // Tables get a longer first look: column decisions are better with the names in hand.
        if (ner is not null) ner.Budget = TimeSpan.FromSeconds(doc.HasTables ? 4 : 1);
        IReadOnlyList<ResolvedDetection> detections;
        try { detections = Detect(doc.FullText); }
        finally { if (ner is not null) ner.Budget = fullBudget; }
        NameNext = ner?.LastNext ?? doc.FullText.Length;
        // Same-format IDs: one flagged INCA1234 flags every XXXX#### value in the file.
        detections = PatternGroups.Propagate(doc.FullText, detections);
        detections = Shape(doc, detections, out _);
        var reviewed = detections
            .Select(d => new ReviewDetection(d, ShouldMask(d, null, _policy.AutoApproveRules)))
            .ToList();
        var (withLearned, groups) = Group(doc, reviewed);
        LastGroups = groups;
        return withLearned;
    }

    /// <summary>
    /// Complete, deterministic analysis: rules plus the whole name check with no time limit, then
    /// grouping over the full set. Used by the command line, mask_file and the tests; the review UI
    /// uses <see cref="Analyze"/> + <see cref="AnalyzeNames"/> so a large file opens at once.
    /// </summary>
    public IReadOnlyList<ReviewDetection> AnalyzeFull(ReviewDocument doc)
    {
        var ner = _detectors.OfType<INameDetector>().FirstOrDefault();
        var saved = ner?.Budget ?? TimeSpan.Zero;
        if (ner is not null) ner.Budget = TimeSpan.FromDays(1);
        IReadOnlyList<ResolvedDetection> detections;
        try { detections = Detect(doc.FullText); }
        finally { if (ner is not null) ner.Budget = saved; }
        NameNext = doc.FullText.Length;
        // Same-format IDs: one flagged INCA1234 flags every XXXX#### value in the file.
        detections = PatternGroups.Propagate(doc.FullText, detections);
        detections = Shape(doc, detections, out _);
        var reviewed = detections
            .Select(d => new ReviewDetection(d, ShouldMask(d, null, _policy.AutoApproveRules)))
            .ToList();
        var (withLearned, groups) = Group(doc, reviewed);
        LastGroups = groups;
        return withLearned;
    }

    /// <summary>The pattern groups of the last Analyze/AnalyzeFull call (indices into its result).</summary>
    public IReadOnlyList<PatternGroup> LastGroups { get; private set; } = Array.Empty<PatternGroup>();

    /// <summary>
    /// Group detections by type and character format, and pre-select each group the way the user
    /// decided last time for the same type, format and context (header or preceding words).
    /// </summary>
    public (IReadOnlyList<ReviewDetection> Detections, List<PatternGroup> Groups) Group(ReviewDocument doc, IReadOnlyList<ReviewDetection> detections)
    {
        // Place decisions first add what the user masked by hand last time and the scan missed.
        var places = _learned?.Places() ?? Array.Empty<LearnedPattern>();
        if (places.Count > 0) detections = AddLearnedPlaces(doc, detections, places);

        var groups = PatternGroups.Build(doc, detections);
        if (_learned is null || _learned.Count == 0) return (detections, groups);

        var result = detections.ToArray();
        foreach (var g in groups)
        {
            if (_learned.Lookup(g.Type, g.Shape, g.Context) is not bool mask) continue;
            g.Mask = mask;
            g.Learned = true;
            foreach (int i in g.Members) result[i] = result[i] with { MaskByDefault = mask };
        }
        // Then place decisions: more specific than a whole row, so they win.
        if (places.Count > 0) ApplyLearnedPlaces(doc, result, groups, places);
        return (result, groups);
    }

    // ---------------------------------------------------------------------------------------------
    // Learning from manual edits: by place (column header, or the label words before a value) and
    // format, never by value.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Remember the user's manual edits ("Mask it", "Don't mask it") by where they are and how the
    /// value is written. Spreadsheet cells: their column header and format. Documents: a specific ID
    /// format to mask anywhere (XXXX######), otherwise the label words before the value and its
    /// format. Returns how many place decisions were recorded.
    /// </summary>
    public int RecordEdits(ReviewDocument doc, IEnumerable<(int Start, int End, bool Mask)> edits)
    {
        if (_learned is null) return 0;
        string text = doc.FullText;
        // The rules' detections give the table layout (header row) the scan used, and mark the
        // values that must not become label words.
        var rulesOnly = _resolver.Resolve(_detectors.Where(d => d is not INameDetector)
            .SelectMany(d => d.Detect(text, new DetectionContext(false, _policy.Name)))).ToList();
        var reviewed = rulesOnly.Select(d => new ReviewDetection(d, true)).ToList();
        var find = PatternGroups.ContextFinder(doc, reviewed);
        var editList = edits.Where(e => e.Start >= 0 && e.End <= text.Length && e.End > e.Start).ToList();
        var values = rulesOnly.Select(d => (d.Start, d.End)).Concat(editList.Select(e => (e.Start, e.End))).OrderBy(v => v.Item1).ToList();

        var tally = new Dictionary<(string Context, bool IsHeader, string Shape, bool Mask), (string Type, int Count)>();
        foreach (var e in editList)
        {
            int s = e.Start, end = e.End;
            while (s < end && char.IsWhiteSpace(text[s])) s++;
            while (end > s && char.IsWhiteSpace(text[end - 1])) end--;
            if (end <= s) continue;
            string value = text.Substring(s, end - s);
            var (ctx, isHeader) = Where(text, find, values, s);
            string shape = PatternGroups.ShapeKey(value);
            string type = rulesOnly.FirstOrDefault(d => d.Start < end && s < d.End)?.EntityType
                          ?? (isHeader ? TableAnalyzer.TypeFromHeader(ctx) : null)
                          ?? (value.Any(char.IsDigit) ? "ID" : "TEXT");

            (string, bool, string, bool) key;
            if (isHeader)
            {
                if (ctx.Length == 0) continue;                          // a header cell itself
                key = (ctx, true, shape, e.Mask);
            }
            else if (e.Mask && PatternGroups.IsSpecificShape(shape))
                key = ("", false, shape, true);                         // a specific ID format: anywhere
            else
            {
                if (ctx.Length == 0) continue;                          // nothing to tell the place by
                key = (ctx, false, shape, e.Mask);
            }
            tally[key] = tally.TryGetValue(key, out var t) ? (t.Type, t.Count + 1) : (type, 1);
        }

        foreach (var entry in tally)
            _learned.RecordPlace(entry.Key.Context, entry.Key.IsHeader, entry.Key.Shape, entry.Value.Type, entry.Key.Mask, entry.Value.Count);
        if (tally.Count > 0) _learned.Save();
        return tally.Count;
    }

    /// <summary>Spreadsheet cells: their header. Documents: up to three label words before the value
    /// on its line, leaving out words that are themselves detected or edited values.</summary>
    private static (string Context, bool IsHeader) Where(string text, Func<int, (string Context, bool IsHeader)> find,
                                                       List<(int Start, int End)> values, int start)
    {
        var (ctx, isHeader) = find(start);
        if (isHeader) return (ctx.Trim().ToLowerInvariant(), true);
        int lineStart = start == 0 ? 0 : text.LastIndexOfAny(new[] { '\n', '\r' }, start - 1) + 1;
        var words = LabelWords(text, values, lineStart, start);
        // A value that starts its line (a Word table cell is a paragraph of its own): the label is
        // the line just above, such as the "PI Institution" cell beside it. Only that one line: a
        // place with no label of its own is not learned, so a "keep" never spreads to other values.
        if (words.Count == 0 && lineStart > 0)
        {
            int prevEnd = lineStart - 1;
            while (prevEnd > 0 && (text[prevEnd] == '\n' || text[prevEnd] == '\r')) prevEnd--;
            int prevStart = prevEnd == 0 ? 0 : text.LastIndexOfAny(new[] { '\n', '\r' }, prevEnd) + 1;
            words = LabelWords(text, values, prevStart, prevEnd + 1);
        }
        return (string.Join(" ", words.Skip(Math.Max(0, words.Count - 3))), false);
    }

    private static List<string> LabelWords(string text, List<(int Start, int End)> values, int from, int to) =>
        to <= from ? new List<string>() :
        Regex.Matches(text.Substring(from, to - from), @"\p{L}{2,}").Cast<Match>()
            .Where(m => !values.Any(v => v.Start < from + m.Index + m.Length && from + m.Index < v.End))
            .Select(m => m.Value.ToLowerInvariant()).ToList();

    private static string LastWord(string context) =>
        context.Length == 0 ? "" : context.Substring(context.LastIndexOf(' ') + 1);

    /// <summary>The newest place decision for a value at this place in this format, if any. Keeping
    /// needs the exact place; masking in a document needs only the last label word.</summary>
    private static LearnedPattern? PlaceRule(IReadOnlyList<LearnedPattern> places, string ctx, bool isHeader, string shape)
    {
        LearnedPattern? best = null;
        foreach (var p in places)
        {
            bool formatOk = p.Shape == "*" || p.Shape == shape;
            bool ok;
            if (p.Context.Length == 0 && !p.IsHeader) ok = p.Mask && p.Shape == shape;          // ID format, anywhere
            else if (p.IsHeader != isHeader || !formatOk) ok = false;
            else if (isHeader) ok = p.Context == ctx;
            else ok = p.Mask ? ctx.Length > 0 && LastWord(p.Context) == LastWord(ctx) : p.Context == ctx;
            if (ok && (best is null || p.UpdatedUtc > best.UpdatedUtc)) best = p;
        }
        return best;
    }

    /// <summary>Find what the user masked by hand last time and this scan did not flag.</summary>
    private static IReadOnlyList<ReviewDetection> AddLearnedPlaces(ReviewDocument doc, IReadOnlyList<ReviewDetection> detections,
                                                                   IReadOnlyList<LearnedPattern> places)
    {
        var masks = places.Where(p => p.Mask).ToList();
        if (masks.Count == 0) return detections;
        string text = doc.FullText;
        var find = PatternGroups.ContextFinder(doc, detections);
        var taken = detections.Select(r => (r.Detection.Start, r.Detection.End)).OrderBy(v => v.Item1).ToList();
        // Characters already flagged, and characters inside spreadsheet cells, for quick checks.
        var covered = new bool[text.Length + 1];
        foreach (var (s0, e0) in taken) for (int k = Math.Max(0, s0); k < Math.Min(e0, text.Length); k++) covered[k] = true;
        var inCell = new bool[text.Length + 1];
        foreach (var u in doc.Blocks.Where(b => b.Tabular).SelectMany(b => b.Units))
            for (int k = Math.Max(0, u.Start); k < Math.Min(u.End, text.Length); k++) inCell[k] = true;
        var added = new List<ReviewDetection>();
        bool Free(int s, int e) { for (int k = s; k < e; k++) if (covered[k]) return false; return true; }
        void Add(int s, int e, string type)
        {
            added.Add(new ReviewDetection(new ResolvedDetection
            {
                EntityType = type, Start = s, End = e, Value = text.Substring(s, e - s),
                Confidence = 0.9, OcrConfidence = null, NeedsReview = false,
            }, true));
            for (int k = s; k < e; k++) covered[k] = true;
        }

        // Spreadsheet columns the user masked: every cell under that header, in that format.
        if (masks.Any(p => p.IsHeader))
            foreach (var block in doc.Blocks.Where(b => b.Tabular))
                foreach (var u in block.Units)
                {
                    int s = u.Start, e = u.End;
                    while (s < e && char.IsWhiteSpace(text[s])) s++;
                    while (e > s && char.IsWhiteSpace(text[e - 1])) e--;
                    if (e <= s || !Free(s, e)) continue;
                    var (ctx, isHeader) = find(s);
                    if (!isHeader || ctx.Length == 0) continue;
                    var rule = PlaceRule(masks, ctx.Trim().ToLowerInvariant(), true, PatternGroups.ShapeKey(text.Substring(s, e - s)));
                    if (rule is not null) Add(s, e, rule.Type);
                }

        // Formats the user masked in documents: anywhere for a specific ID format, else after the
        // same label word.
        foreach (var rule in masks.Where(p => !p.IsHeader && p.Shape != "*"))
            foreach (Match m in PatternGroups.ShapeRegex(rule.Shape).Matches(text))
            {
                int s = m.Index, e = m.Index + m.Length;
                if (!Free(s, e)) continue;
                // A label rule belongs to running text; an ID format masked "anywhere" reaches cells too.
                if (rule.Context.Length > 0 && (inCell[s] || LastWord(Where(text, find, taken, s).Context) != LastWord(rule.Context))) continue;
                Add(s, e, rule.Type);
            }

        return added.Count == 0 ? detections : detections.Concat(added).OrderBy(r => r.Detection.Start).ToList();
    }

    /// <summary>Mask or keep detections at places the user decided on by hand.</summary>
    private static void ApplyLearnedPlaces(ReviewDocument doc, ReviewDetection[] result, List<PatternGroup> groups,
                                           IReadOnlyList<LearnedPattern> places)
    {
        string text = doc.FullText;
        var find = PatternGroups.ContextFinder(doc, result);
        var values = result.Select(r => (r.Detection.Start, r.Detection.End)).OrderBy(v => v.Item1).ToList();
        var changed = new HashSet<int>();
        for (int i = 0; i < result.Length; i++)
        {
            var d = result[i].Detection;
            var (ctx, isHeader) = Where(text, find, values, d.Start);
            var rule = PlaceRule(places, ctx, isHeader, PatternGroups.ShapeKey(d.Value));
            if (rule is null) continue;
            if (result[i].MaskByDefault != rule.Mask) result[i] = result[i] with { MaskByDefault = rule.Mask };
            changed.Add(i);
        }
        if (changed.Count == 0) return;
        foreach (var g in groups.Where(g => g.Members.Any(changed.Contains)))
        {
            g.Mask = g.Members.Any(i => result[i].MaskByDefault);
            g.Learned = true;
        }
    }

    /// <summary>
    /// Learn from a group decision made in the review: remembered exactly (type + format + context)
    /// for next time, and given to the adaptive model with the context as its header, so the
    /// header-keyword feature is part of the training example.
    /// </summary>
    public void RecordGroupFeedback(string extension, string type, string shape, string context, bool isHeader, bool mask, int count)
    {
        _learned?.Record(type, shape, context, mask, count);
        _learned?.Save();

        if (_decision is null) return;
        var hit = new DetectionHit
        {
            EntityType = type, Start = 0, End = 0, Value = "", Source = DetectionSource.Rules, Confidence = 0.9,
        };
        var ctx = new StructuralContext
        {
            Format = extension.TrimStart('.').ToLowerInvariant(),
            IsTableCell = isHeader,
            ColumnHeader = context,
        };
        _decision.RecordFeedback(DecisionFeatures.From(hit, ctx).ToArray(), mask);
    }

    /// <summary>Number of remembered group decisions.</summary>
    public int LearnedCount => _learned?.Count ?? 0;

    /// <summary>Where the name check of the last <see cref="Analyze"/> stopped (text length = finished).</summary>
    public int NameNext { get; private set; }

    /// <summary>
    /// Continue the name check from <paramref name="from"/> for about <paramref name="budget"/>.
    /// Returns the names found in that stretch and where to resume (text length = finished).
    /// </summary>
    public (IReadOnlyList<ReviewDetection> Detections, int Next) AnalyzeNames(ReviewDocument doc, int from, TimeSpan budget)
    {
        var ner = _detectors.OfType<INameDetector>().FirstOrDefault();
        if (ner is null) return (Array.Empty<ReviewDetection>(), doc.FullText.Length);

        var hits = ner.DetectFrom(doc.FullText, from, budget, out int next);
        var resolved = DetectionCleaner.Clean(doc.FullText, _resolver.Resolve(hits), _allowTokens);
        if (doc.HasTables)
        {
            // Names found after the first look: cells the table logic already decided (masked
            // whole, kept, headers) stay as they are; names in free-text cells are added.
            var rulesOnly = _resolver.Resolve(_detectors.Where(d => !(d is INameDetector))
                .SelectMany(d => d.Detect(doc.FullText, new DetectionContext(false, _policy.Name))));
            TableAnalyzer.Apply(doc.FullText, doc.Blocks, rulesOnly, out var plan);
            resolved = TableAnalyzer.Apply(doc.FullText, doc.Blocks, resolved, out _)
                .Where(d => !plan.IsSettled(d.Start, d.End)).ToList();
        }
        else
        {
            resolved = DetectionGrouper.GroupRuns(doc.FullText, resolved);
        }
        var result = resolved.Select(d => new ReviewDetection(d, ShouldMask(d, null, _policy.AutoApproveRules))).ToList();
        return (result, next);
    }

    /// <summary>
    /// Mask exactly the given spans (the user's reviewed decisions) and write the placeholders back
    /// into the document. Spans are offsets into <see cref="ReviewDocument.FullText"/>; overlapping
    /// or empty spans are dropped. Reuses <paramref name="sessionId"/> when it still exists so that
    /// saving the same document twice yields the same placeholders.
    /// </summary>
    public FileMaskResult MaskReviewed(ReviewDocument doc, IEnumerable<ReviewSpan> spans,
                                       string? sessionId = null, string maskStyle = "token",
                                       string? sourceName = null)
    {
        string text = doc.FullText;
        var approved = new List<ResolvedDetection>();
        int lastEnd = 0;
        foreach (var s in spans.OrderBy(s => s.Start).ThenByDescending(s => s.End))
        {
            if (s.Start < lastEnd || s.Start < 0 || s.End > text.Length || s.End <= s.Start) continue;
            string value = text[s.Start..s.End];
            if (string.IsNullOrWhiteSpace(value)) continue;
            approved.Add(new ResolvedDetection
            {
                EntityType = NormalizeType(s.Type),
                Start = s.Start,
                End = s.End,
                Value = value,
                Confidence = 1.0,
                OcrConfidence = null,
                NeedsReview = false,
            });
            lastEnd = s.End;
        }

        if (sessionId is null || _vault.GetSession(sessionId) is null)
            sessionId = _vault.CreateSession(_policy.Name, projectId: null, _policy.ExpiryDays, _policy.Fingerprint);

        var result = _pseudonymizer.Mask(text, approved, sessionId, maskStyle, _vault);
        var replacements = result.Mappings.Select(m => new Replacement(m.Start, m.End, m.Placeholder)).ToList();
        byte[] maskedBytes = doc.Apply(replacements, sessionId, scrub: true);

        if (!_sessionMap.ContainsKey(sessionId)) _sessionMap[sessionId] = new();
        var seen = new HashSet<(string, string)>(_sessionMap[sessionId]);
        foreach (var m in result.Mappings)
            if (!Pseudonymizer.IsIrreversible(m.EntityType) && seen.Add((m.Placeholder, m.Original)))
                _sessionMap[sessionId].Add((m.Placeholder, m.Original));
        _sessionDetections[sessionId] = rawToDetections(approved).ToList();
        _sessionInfo[sessionId] = new SessionInfo(sessionId, sourceName ?? "text", DateTimeOffset.UtcNow,
                                                  _sessionMap[sessionId].Count);

        _audit.Append(new AuditEntry
        {
            User = Environment.UserName,
            TimestampUtc = DateTimeOffset.UtcNow,
            Action = "mask",
            SessionId = sessionId,
            InputHash = Sha256(text),
            OutputHash = Sha256(result.MaskedText),
            PolicyVersion = _policy.Version,
            ConfigFingerprint = _policy.Fingerprint,
            // Types and offsets only — original values never enter the audit trail.
            // Counts per type only: a large file would otherwise put megabytes in every entry.
            DetectionsJson = System.Text.Json.JsonSerializer.Serialize(
                approved.GroupBy(a => a.EntityType).ToDictionary(g => g.Key, g => g.Count())),
            Detail = $"reviewed: {approved.Count} span(s) masked",
        });

        return new FileMaskResult(maskedBytes, sessionId, approved, result.MaskedText);
    }

    /// <summary>Sessions created by reviewed masking since the service started (newest first).</summary>
    public IReadOnlyList<SessionInfo> ListSessions() =>
        _sessionInfo.Values.OrderByDescending(s => s.CreatedUtc).ToList();

    private static string NormalizeType(string? type)
    {
        var chars = (type ?? "").Trim().ToUpperInvariant()
            .Select(c => (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ? c : '_').ToArray();
        string t = Regex.Replace(new string(chars), "_+", "_").Trim('_');
        if (t.Length > 32) t = t[..32].Trim('_');
        return t.Length == 0 ? "VALUE" : t;
    }

    /// <summary>Restore originals in a masked text. LOCAL DISPLAY ONLY.</summary>
    public string Rehydrate(string text, string sessionId)
    {
        var map = _sessionMap.TryGetValue(sessionId, out var m) ? m : new List<(string, string)>();
        string output = text;

        // Exact placeholder → original.
        foreach (var (placeholder, original) in map)
        {
            output = output.Replace(placeholder, original);
        }

        // Sessions from before a service restart are not in the in-memory map; bracketed tokens can
        // still be resolved from the encrypted vault.
        output = Regex.Replace(output, @"\[[A-Z][A-Z0-9_]*_\d+\]",
            t => _vault.LookupOriginal(sessionId, t.Value) ?? t.Value);

        // Fuzzy: the LLM may have written "Person A" instead of "[PERSON_A]".
        var fuzzy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (placeholder, original) in map)
            fuzzy[Normalize(placeholder)] = original;

        output = FuzzyReplace(output, fuzzy);

        _audit.Append(new AuditEntry
        {
            User = Environment.UserName,
            TimestampUtc = DateTimeOffset.UtcNow,
            Action = "rehydrate",
            SessionId = sessionId,
            Detail = "local_only",
        });

        return output;
    }

    private static readonly Regex TokenPattern = new(@"\[[A-Za-z][A-Za-z0-9_]*_\d+\]", RegexOptions.Compiled);

    /// <summary>
    /// The session a masked text or file came from: <paramref name="tagged"/> (the id a masked
    /// Word or Excel copy records) while the vault still has it, otherwise the session that knows
    /// the most of the placeholders found, the newest on a tie. Null when none knows any.
    /// </summary>
    public string? FindSession(string text, string? tagged = null)
    {
        if (tagged is not null && _vault.GetSession(tagged) is not null) return tagged;
        var tokens = TokenPattern.Matches(text).Cast<Match>()
            .Select(m => m.Value.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList();
        if (tokens.Count == 0) return null;
        return _vault.MatchSessions(tokens)
            .OrderByDescending(m => m.Known).ThenByDescending(m => m.CreatedUtc)
            .FirstOrDefault()?.SessionId;
    }

    /// <summary>
    /// Put the original values back into a masked Word or Excel file (the masked copy, or a
    /// version of it edited by a model or a person). Every placeholder of the session is replaced
    /// where it stands, so the layout and formatting stay as they are. LOCAL ONLY: the restored
    /// file holds the original values. <paramref name="sessionId"/> null finds the session.
    /// </summary>
    public DocumentRestoreResult RehydrateDocument(ReviewDocument doc, string? sessionId = null)
    {
        string text = doc.FullText;
        string? session = sessionId ?? FindSession(text, doc.SessionTag);
        var tokens = TokenPattern.Matches(text).Cast<Match>().ToList();

        var spans = new List<Replacement>();
        int unknown = 0;
        if (session is not null)
        {
            var mappings = _vault.ListMappings(session);
            var byToken = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var m in mappings) byToken[m.Placeholder.ToUpperInvariant()] = m.Value;
            foreach (var t in tokens)
            {
                if (byToken.TryGetValue(t.Value.ToUpperInvariant(), out var original))
                    spans.Add(new Replacement(t.Index, t.Index + t.Length, original));
                else unknown++;
            }

            // Realistic fake values (when that style was used) are restored where they stand too.
            foreach (var m in mappings)
            {
                if (m.Placeholder.Length < 3 || TokenPattern.IsMatch(m.Placeholder)) continue;
                for (int i = text.IndexOf(m.Placeholder, StringComparison.Ordinal); i >= 0;
                     i = text.IndexOf(m.Placeholder, i + m.Placeholder.Length, StringComparison.Ordinal))
                {
                    bool wordStart = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
                    int end = i + m.Placeholder.Length;
                    bool wordEnd = end >= text.Length || !char.IsLetterOrDigit(text[end]);
                    if (wordStart && wordEnd) spans.Add(new Replacement(i, end, m.Value));
                }
            }
        }
        else unknown = tokens.Count;

        // One replacement per place (a token wins over a fake value that overlaps it).
        var chosen = new List<Replacement>();
        int lastEnd = 0;
        foreach (var r in spans.OrderBy(r => r.Start).ThenByDescending(r => r.End - r.Start))
        {
            if (r.Start < lastEnd) continue;
            chosen.Add(r);
            lastEnd = r.End;
        }

        byte[] bytes = doc.Apply(chosen, sessionTag: null, scrub: false);

        _audit.Append(new AuditEntry
        {
            User = Environment.UserName,
            TimestampUtc = DateTimeOffset.UtcNow,
            Action = "rehydrate",
            SessionId = session,
            Detail = $"local_only file: {chosen.Count} restored, {unknown} unknown",
        });

        return new DocumentRestoreResult(bytes, session, chosen.Count, unknown);
    }

    public IReadOnlyList<DetectionHit> ListDetections(string sessionId) =>
        _sessionDetections.TryGetValue(sessionId, out var d) ? d : Array.Empty<DetectionHit>();

    private static string Normalize(string s) =>
        new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static string FuzzyReplace(string input, Dictionary<string, string> map)
    {
        // Replace bracketed tokens with any-letter/digit variance.
        return Regex.Replace(input, @"\[[A-Za-z0-9_]+\]|\b[A-Za-z]+(?:\s+[A-Za-z]+)?\b", m =>
        {
            var key = Normalize(m.Value);
            return map.TryGetValue(key, out var orig) ? orig : m.Value;
        });
    }

    private static IEnumerable<DetectionHit> rawToDetections(IReadOnlyList<ResolvedDetection> resolved) =>
        resolved.Select(r => new DetectionHit
        {
            EntityType = r.EntityType,
            Start = r.Start,
            End = r.End,
            Value = r.Value,
            Source = r.Evidence.FirstOrDefault()?.Source ?? DetectionSource.Rules,
            Confidence = r.Confidence,
            OcrConfidence = r.OcrConfidence,
            NeedsReview = r.NeedsReview,
            Approved = !r.NeedsReview,
        });

    private static string Sha256(string s) =>
        "sha256:" + Compat.Sha256Hex(s);
}

public sealed record MaskedTextResult(string MaskedText, string SessionId,
    IReadOnlyList<ResolvedDetection> Detections, IReadOnlyList<Replacement> Replacements);

/// <summary>A detection plus the engine's default decision, as shown in the review UI.</summary>
public sealed record ReviewDetection(ResolvedDetection Detection, bool MaskByDefault);

/// <summary>A span the user approved for masking. Offsets are into the document's full text.</summary>
public sealed record ReviewSpan(int Start, int End, string Type);

/// <summary>A restored Word or Excel file: its bytes, the session used, values restored, and
/// placeholders the session did not know.</summary>
public sealed record DocumentRestoreResult(byte[] Bytes, string? SessionId, int Restored, int Unknown);

/// <summary>Summary of a masking session, for the Rehydrate session picker.</summary>
public sealed record SessionInfo(string Id, string Source, DateTimeOffset CreatedUtc, int Entries);

/// <summary>A single write-back replacement: original offsets + the placeholder to substitute.</summary>
public sealed record Replacement(int Start, int End, string Placeholder);

/// <summary>Result of masking a whole file: masked bytes (with write-back), plus a text extract.</summary>
public sealed record FileMaskResult(byte[] MaskedBytes, string SessionId,
    IReadOnlyList<ResolvedDetection> Detections, string? TextExtract);
