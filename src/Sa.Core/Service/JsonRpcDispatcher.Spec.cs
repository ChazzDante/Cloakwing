using System.Text.Json.Nodes;
using Cloakwing.Detection;
using Cloakwing.Document;
using Cloakwing.Engine;

namespace Cloakwing.Service;

// The method set of the build spec (section 5). The older names (review_open, mask_file, ...)
// stay for the current desktop app and sidebar; new clients should use these.
public sealed partial class JsonRpcDispatcher
{
    private sealed class ReviewSession
    {
        public string Id = "", OriginalPath = "", PristinePath = "", ReviewPath = "", Sha256 = "", Folder = "";
    }
    private readonly Dictionary<string, ReviewSession> _reviews = new Dictionary<string, ReviewSession>(StringComparer.Ordinal);

    private JsonObject? Spec(string method, JsonObject p)
    {
        switch (method)
        {
            case "host.ping": return Ping();
            case "scan.units": return ScanUnits(p);
            case "scan.file": return ScanFile(p);
            case "session.start": return SessionStart(p);
            case "session.end": return SessionEnd(p);
            case "mask.file": return MaskFileSpec(p);
            case "mask.text": return MaskTextSpec(p);
            case "rehydrate.text": return RehydrateText(p);
            case "redact.file": return RedactFile(p);
            case "audit.verify": return AuditVerify();
            case "policy.get": return GetPolicy();
            case "vault.sessions": return new JsonObject { ["sessions"] = GetInfo()["sessions"]!.DeepClone() };
            default: return null;
        }
    }

    /// <summary>Health, versions and what this host can do. Clients decide from "features".</summary>
    private JsonObject Ping()
    {
        var supported = ReviewDocument.SupportedExtensions;
        return new JsonObject
        {
            ["version"] = _info.Version,
            ["apiVersion"] = ApiVersion,
            ["engineVersion"] = typeof(MaskingEngine).Assembly.GetName().Version?.ToString() ?? "",
            ["rulePackHash"] = _info.RulePackHash,
            ["modelVersion"] = _info.ModelVersion,
            ["features"] = new JsonObject
            {
                ["rules"] = true,
                ["ml"] = _info.NerEnabled,
                ["vault"] = _info.VaultBacked,          // false = one-way masking, cannot be restored
                ["audit"] = _info.VerifyAudit != null,
                ["docx"] = supported.Contains(".docx"),
                ["xlsx"] = supported.Contains(".xlsx"),
                ["pdfRedaction"] = _info.Redactor != null,
                ["ocr"] = _info.Redactor?.UsesOcr ?? false,
                ["licensing"] = _info.Licence != null,
            },
        };
    }

    /// <summary>
    /// Detect in text the client read itself (the sidebar reading cells or paragraphs live).
    /// Units with sheet/row/col are treated as table cells, so the column logic applies.
    /// Offsets in the answer are relative to each unit's own text.
    /// </summary>
    private JsonObject ScanUnits(JsonObject p)
    {
        var units = p["units"] as JsonArray ?? throw new RpcException(-32602, "units required");
        var sb = new System.Text.StringBuilder();
        var ids = new List<(string Id, int Start, int End)>();
        var cells = new Dictionary<string, List<ReviewUnit>>(StringComparer.Ordinal);
        var lines = new List<ReviewUnit>();
        int line = 0;
        foreach (var node in units)
        {
            if (node is not JsonObject u) continue;
            string text = (string?)u["text"] ?? "";
            string id = u["id"]?.ToString() ?? ids.Count.ToString();
            int start = sb.Length;
            sb.Append(text).Append('\n');
            ids.Add((id, start, start + text.Length));
            if (text.Length == 0) continue;
            if (u["row"] != null && u["col"] != null)
            {
                string sheet = (string?)u["sheet"] ?? "Sheet";
                if (!cells.TryGetValue(sheet, out var list)) cells[sheet] = list = new List<ReviewUnit>();
                list.Add(new ReviewUnit(u["row"]!.GetValue<int>(), u["col"]!.GetValue<int>(), start, start + text.Length));
            }
            else lines.Add(new ReviewUnit(++line, 0, start, start + text.Length));
        }
        var blocks = cells.Select(c => new ReviewBlock(c.Key, true, c.Value)).ToList();
        if (lines.Count > 0) blocks.Add(new ReviewBlock("Text", false, lines));

        using var doc = ReviewDocument.FromBlocks(sb.ToString(), blocks);
        var found = new JsonArray();
        foreach (var r in _engine.AnalyzeFull(doc))
        {
            var d = r.Detection;
            int k = ids.FindIndex(x => d.Start >= x.Start && d.Start <= x.End);
            if (k < 0) continue;
            var o = DetectionJson(r);
            o["unit"] = ids[k].Id;
            o["start"] = d.Start - ids[k].Start;
            o["end"] = Math.Min(d.End, ids[k].End) - ids[k].Start;
            found.Add(o);
        }
        return new JsonObject { ["detections"] = found, ["nameCoverage"] = _engine.NameCoverage };
    }

    /// <summary>Complete detection on a file in one call (no step-by-step name check).</summary>
    private JsonObject ScanFile(JsonObject p)
    {
        using var doc = OpenForReview(p, out string name, out string ext, out string? path);
        var found = new JsonArray();
        foreach (var r in _engine.AnalyzeFull(doc)) found.Add(DetectionJson(r));
        return new JsonObject { ["name"] = name, ["ext"] = ext, ["path"] = path, ["detections"] = found };
    }

    private static JsonObject DetectionJson(ReviewDetection r)
    {
        var d = r.Detection;
        return new JsonObject
        {
            ["start"] = d.Start,
            ["end"] = d.End,
            ["type"] = d.EntityType,
            ["confidence"] = d.Confidence,
            ["needs_review"] = d.NeedsReview,
            ["mask"] = r.MaskByDefault,
            ["source"] = (d.Evidence.FirstOrDefault()?.Source ?? DetectionSource.Rules).ToString().ToLowerInvariant(),
            // Lets a client match the same value in two places without ever being sent the value.
            ["value_hash"] = "sha256:" + Compat.Sha256Hex(d.Value),
        };
    }

    // ---------------------------------------------------------------------------------------------
    // Review sessions: the original is never touched. A pristine snapshot is what gets masked; a
    // second copy is the one the user looks at (and that may be highlighted).
    // ---------------------------------------------------------------------------------------------

    private JsonObject SessionStart(JsonObject p)
    {
        string path = (string?)p["path"] ?? throw new RpcException(-32602, "path required");
        if (!File.Exists(path)) throw new RpcException(-32000, "File not found: " + path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (!ReviewDocument.IsSupported(ext)) throw new RpcException(-32000, $"'{ext}' files are not supported.");

        byte[] bytes = ReadShared(path);
        var s = new ReviewSession
        {
            Id = "rev_" + Guid.NewGuid().ToString("N"),
            OriginalPath = Path.GetFullPath(path),
            Sha256 = Compat.Sha256Hex(bytes),
        };
        string root = _info.DataFolder.Length > 0 ? _info.DataFolder : Path.Combine(Path.GetTempPath(), "Cloakwing");
        s.Folder = Path.Combine(root, "tmp", s.Id);
        Directory.CreateDirectory(s.Folder);
        s.PristinePath = Path.Combine(s.Folder, "pristine" + ext);
        s.ReviewPath = Path.Combine(s.Folder, Path.GetFileNameWithoutExtension(path) + ".review" + ext);
        File.WriteAllBytes(s.PristinePath, bytes);
        File.WriteAllBytes(s.ReviewPath, bytes);
        _reviews[s.Id] = s;
        return new JsonObject
        {
            ["sessionId"] = s.Id, ["pristinePath"] = s.PristinePath, ["reviewPath"] = s.ReviewPath,
            ["sha256"] = s.Sha256, ["kind"] = ext.TrimStart('.'),
        };
    }

    /// <summary>End a review: the snapshot copies are overwritten, then deleted.</summary>
    private JsonObject SessionEnd(JsonObject p)
    {
        string id = (string?)p["sessionId"] ?? throw new RpcException(-32602, "sessionId required");
        if (!_reviews.TryGetValue(id, out var s)) return new JsonObject { ["ended"] = false };
        _reviews.Remove(id);
        bool clean = true;
        try
        {
            foreach (string f in Directory.GetFiles(s.Folder))
            {
                long len = new FileInfo(f).Length;
                using (var fs = new FileStream(f, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    var zeros = new byte[81920];
                    for (long done = 0; done < len; done += zeros.Length)
                        fs.Write(zeros, 0, (int)Math.Min(zeros.Length, len - done));
                    fs.Flush();
                }
                File.Delete(f);
            }
            Directory.Delete(s.Folder, true);
        }
        catch (IOException) { clean = false; }                    // still open in Word/Excel
        catch (UnauthorizedAccessException) { clean = false; }
        return new JsonObject { ["ended"] = true, ["deleted"] = clean };
    }

    /// <summary>
    /// Write a masked copy. With a sessionId the pristine snapshot is masked and the original is
    /// re-checked: if it changed since the snapshot the caller is warned. The original is never
    /// overwritten.
    /// </summary>
    private JsonObject MaskFileSpec(JsonObject p)
    {
        var warnings = new JsonArray();
        string source, original;
        if ((string?)p["sessionId"] is string id)
        {
            if (!_reviews.TryGetValue(id, out var s)) throw new RpcException(-32000, "Unknown review session.");
            source = s.PristinePath;
            original = s.OriginalPath;
            if (!File.Exists(original)) warnings.Add("The original file is no longer there.");
            else if (Compat.Sha256Hex(ReadShared(original)) != s.Sha256)
                warnings.Add("The original changed after the review started. The masked copy shows it as it was then.");
        }
        else
        {
            source = original = Path.GetFullPath((string?)p["path"] ?? throw new RpcException(-32602, "path or sessionId required"));
            if (!File.Exists(source)) throw new RpcException(-32000, "File not found: " + source);
        }

        string ext = Path.GetExtension(source).ToLowerInvariant();
        if (!ReviewDocument.IsSupported(ext)) throw new RpcException(-32000, $"'{ext}' files are not supported.");

        string output = (string?)p["outputPath"] ?? Path.Combine(
            (string?)p["outputDir"] ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Cloakwing", "Masked"),
            Path.GetFileNameWithoutExtension(original) + ".masked" + ext);
        output = Path.GetFullPath(output);
        if (string.Equals(output, original, StringComparison.OrdinalIgnoreCase))
            throw new RpcException(-32602, "The masked copy cannot overwrite the original file. Choose a different name.");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);

        var r = _engine.MaskFileBytes(ReadShared(source), ext, null, true, (string?)p["style"] ?? _policy.MaskStyle);
        _outputChars = r.TextExtract?.Length ?? 0;
        File.WriteAllBytes(output, r.MaskedBytes);
        if (_engine.NameCoverage < 1.0) warnings.Add("The name check did not reach the end of the file.");
        if (!_info.VaultBacked) warnings.Add("One-way masking: this copy cannot be restored.");

        var counts = new JsonObject();
        foreach (var g in r.Detections.GroupBy(d => d.EntityType).OrderBy(g => g.Key, StringComparer.Ordinal))
            counts[g.Key] = g.Count();
        return new JsonObject { ["outputPath"] = output, ["sessionId"] = r.SessionId, ["counts"] = counts, ["warnings"] = warnings };
    }

    private JsonObject MaskTextSpec(JsonObject p)
    {
        string text = (string?)p["text"] ?? throw new RpcException(-32602, "text required");
        var r = _engine.MaskText(text, null, true, (string?)p["style"] ?? _policy.MaskStyle);
        _outputChars = r.MaskedText.Length;
        return new JsonObject { ["masked"] = r.MaskedText, ["sessionId"] = r.SessionId };
    }

    /// <summary>
    /// Restore originals into a file on this computer. Only the path comes back, never the text,
    /// so the restored content cannot travel to whatever is on the other end of the client.
    /// </summary>
    private JsonObject RehydrateText(JsonObject p)
    {
        string text = (string?)p["text"] ?? throw new RpcException(-32602, "text required");
        string sessionId = (string?)p["sessionId"] ?? (string?)p["session_id"] ?? throw new RpcException(-32602, "sessionId required");
        if (!_info.VaultBacked) throw new RpcException(-32000, "This copy was masked one-way and cannot be restored.");
        string restored = _engine.Rehydrate(text, sessionId);
        string root = _info.DataFolder.Length > 0 ? _info.DataFolder : Path.Combine(Path.GetTempPath(), "Cloakwing");
        string output = (string?)p["outputPath"] ?? Path.Combine(root, "rehydrated",
            sessionId + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + ".txt");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, restored, new System.Text.UTF8Encoding(false));
        return new JsonObject { ["outputPath"] = Path.GetFullPath(output), ["local_only"] = true };
    }

    /// <summary>PDF / image redaction. Answers "not included" until an IFileRedactor is supplied.</summary>
    private JsonObject RedactFile(JsonObject p)
    {
        string path = (string?)p["path"] ?? throw new RpcException(-32602, "path required");
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (_info.Redactor is null || !_info.Redactor.Extensions.Contains(ext))
            throw new RpcException(-32004, "PDF and image redaction is not included in this build.");
        string output = (string?)p["outputPath"] ?? Path.ChangeExtension(path, ".redacted" + ext);
        var r = _info.Redactor.Redact(path, output);
        return new JsonObject
        {
            ["outputPath"] = r.OutputPath, ["redactions"] = r.Redactions,
            ["verification"] = new JsonObject { ["verified"] = r.Verified, ["message"] = r.Message },
        };
    }

    private JsonObject AuditVerify()
    {
        if (_info.VerifyAudit is null) return new JsonObject { ["ok"] = _info.Audit?.Verify() ?? true, ["entries"] = _info.Audit?.Count ?? 0, ["message"] = "in-memory log" };
        var (ok, entries, message) = _info.VerifyAudit();
        return new JsonObject { ["ok"] = ok, ["entries"] = entries, ["message"] = message };
    }
}
