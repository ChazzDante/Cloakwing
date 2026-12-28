using System.Text.Json.Nodes;
using Cloakwing.Audit;
using Cloakwing.Detection;
using Cloakwing.Document;
using Cloakwing.Engine;
using Cloakwing.Licensing;
using Cloakwing.Model;

namespace Cloakwing.Service;

/// <summary>
/// JSON-RPC 2.0 dispatcher. The host serves it over the named pipe; the Office add-in runs the
/// very same class in-process as its rules-only fallback, so both answer identically. Handlers
/// are thin; all logic lives in the engine. It lives in the core so it carries no native code.
/// </summary>
public sealed partial class JsonRpcDispatcher
{
    /// <summary>Bumped whenever a method is added, so the desktop app can detect an older service.</summary>
    public const int ApiVersion = 7;

    private readonly MaskingEngine _engine;
    private readonly Policy _policy;
    private readonly ServiceInfo _info;
    private readonly object _gate = new();

    public JsonRpcDispatcher(MaskingEngine engine, Policy policy, ServiceInfo? info = null)
    {
        _engine = engine;
        _policy = policy;
        _info = info ?? new ServiceInfo();
    }

    public JsonNode Handle(JsonNode request) => Handle(request, caller: null);

    /// <summary>Methods that produce masked output: the free allowance counts these, nothing else.</summary>
    private static readonly HashSet<string> OutputMethods = new(StringComparer.Ordinal) { "review_apply", "mask_text", "mask_file", "mask.text", "mask.file" };

    /// <summary>Characters of masked output the request being handled produced (what the allowance counts).</summary>
    private long _outputChars;

    /// <summary>The plan, the free allowance and the licence, for the app's Plan card and the MCP tools.</summary>
    private JsonObject LicenceStatusJson()
    {
        if (_info.Licence is null)
            return new JsonObject { ["plan"] = "unlimited", ["unlimited"] = true, ["message"] = "No plan limits in this copy.", ["pricing_url"] = LicenceManager.PricingUrl };
        var s = _info.Licence.Status();
        return new JsonObject
        {
            ["plan"] = s.Plan, ["unlimited"] = s.Unlimited, ["tokens_used"] = s.TokensUsed, ["free_tokens"] = s.FreeTokens,
            ["paid_until"] = s.PaidUntilUtc?.ToString("o"), ["licence_number"] = s.LicenceNumber, ["message"] = s.Message,
            ["pricing_url"] = LicenceManager.PricingUrl, ["find_url"] = LicenceManager.FindUrl,
        };
    }

    private JsonObject LicenceActivate(JsonObject p)
    {
        if (_info.Licence is null) throw new RpcException(-32000, "This copy has no plan limits, so it needs no licence.");
        string key = (string?)p["key"] ?? throw new RpcException(-32602, "key required");
        if (_info.Licence.Activate(key) is { } problem) throw new RpcException(-32011, problem);
        return LicenceStatusJson();
    }

    private JsonObject LicenceRemove()
    {
        _info.Licence?.Remove();
        return LicenceStatusJson();
    }

    /// <summary>Methods that read original values out of the vault.</summary>
    private static readonly HashSet<string> VaultMethods = new(StringComparer.Ordinal) { "rehydrate", "rehydrate_file", "rehydrate.text" };

    /// <summary>
    /// Handle one request. <paramref name="caller"/> is the program that sent it (the host reads it
    /// from the pipe); when <see cref="ServiceInfo.VaultCallerAllowed"/> is set, vault methods are
    /// refused to any other program, and the refusal is recorded in the audit log.
    /// </summary>
    public JsonNode Handle(JsonNode request, string? caller)
    {
        var id = request["id"];
        var method = (string?)request["method"] ?? "";
        var p = request["params"] as JsonObject ?? new JsonObject();

        if (VaultMethods.Contains(method) && _info.VaultCallerAllowed is { } allowed && !allowed(caller))
        {
            _info.Audit?.Append(new AuditEntry
            {
                User = Environment.UserName,
                TimestampUtc = DateTimeOffset.UtcNow,
                Action = "vault_access_refused",
                SessionId = (string?)p["session_id"],
                Detail = "method " + method + " from " + (caller is null ? "an unknown program" : Path.GetFileName(caller)),
            });
            return Error(id, -32003, _info.VaultRefusal);
        }

        // The free allowance: checked before masked output is made, counted after it was.
        bool output = OutputMethods.Contains(method);
        if (output && _info.Licence is { } plan && !plan.CanUse())
            return Error(id, -32010, LicenceManager.LimitMessage);

        try
        {
            JsonObject result;
            long outputChars;
            // The engine keeps per-session state in plain collections; serve one request at a time.
            lock (_gate)
            {
                _outputChars = 0;
                result = method switch
                {
                    "mask_text" => MaskText(p),
                    "mask_file" => MaskFile(p),
                    "rehydrate" => Rehydrate(p),
                    "rehydrate_file" => RehydrateFile(p),
                    "list_detections" => ListDetections(p),
                    "get_policy" => GetPolicy(),
                    "scan" => Scan(p),
                    "get_info" => GetInfo(),
                    "review_open" => ReviewOpen(p),
                    "review_apply" => ReviewApply(p),
                    "review_names" => ReviewNames(p),
                    "review_feedback" => ReviewFeedback(p),
                    "review_similar" => ReviewSimilar(p),
                    "licence_status" => LicenceStatusJson(),
                    "licence_activate" => LicenceActivate(p),
                    "licence_remove" => LicenceRemove(),
                    _ => Spec(method, p) ?? throw new RpcException(-32601, "method not found")
                };
                outputChars = _outputChars;
            }
            if (output) _info.Licence?.Used(outputChars);
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
        }
        catch (RpcException ex)
        {
            return Error(id, ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
                                       or ArgumentException or InvalidOperationException
                                       or NotSupportedException or InvalidDataException)
        {
            // Unreadable, locked, or corrupt file: report it to the caller instead of dropping the connection.
            return Error(id, -32000, ex.Message);
        }
        catch (Exception ex)
        {
            // Anything else (a damaged Office package, for one): still an answer, never a dropped pipe.
            return Error(id, -32603, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private JsonObject MaskText(JsonObject p)
    {
        var text = (string?)p["text"] ?? throw new RpcException(-32602, "text required");
        var sessionId = (string?)p["session_id"];
        var autoApprove = p["auto_approve_rules"]?.GetValue<bool>() ?? _policy.AutoApproveRules;
        var maskStyle = (string?)p["mask_style"] ?? _policy.MaskStyle;

        var r = _engine.MaskText(text, sessionId, autoApprove, maskStyle);
        _outputChars = r.MaskedText.Length;
        return new JsonObject
        {
            ["masked_text"] = r.MaskedText,
            ["session_id"] = r.SessionId,
            ["detections"] = ToJson(r.Detections),
        };
    }

    private JsonObject MaskFile(JsonObject p)
    {
        var path = (string?)p["path"] ?? throw new RpcException(-32602, "path required");
        var ext = Path.GetExtension(path).ToLowerInvariant();

        // Supported: text formats, and docx/xlsx with write-back. PDF/image redaction deferred.
        if (ext is not (".txt" or ".md" or ".csv" or ".docx" or ".xlsx"))
            throw new RpcException(-32000, $"format '{ext}' is not supported yet (PDF/image redaction deferred)");

        var bytes = File.ReadAllBytes(path);
        var r = _engine.MaskFileBytes(bytes, ext);
        _outputChars = r.TextExtract?.Length ?? bytes.Length;
        var outPath = Path.ChangeExtension(path, ".masked" + ext);
        File.WriteAllBytes(outPath, r.MaskedBytes);

        return new JsonObject
        {
            ["masked_file_path"] = outPath,
            ["session_id"] = r.SessionId,
            ["detections"] = ToJson(r.Detections),
        };
    }

    private JsonObject Rehydrate(JsonObject p)
    {
        var text = (string?)p["text"] ?? throw new RpcException(-32602, "text required");
        if (!_info.VaultBacked) throw new RpcException(-32000, "Restoring needs the Cloakwing app's engine, which keeps the original values.");
        // No session given: the one that knows the placeholders in the text.
        var sessionId = (string?)p["session_id"] ?? _engine.FindSession(text);
        if (sessionId is null)
            return new JsonObject { ["original_text"] = text, ["session_id"] = null, ["local_only"] = true };
        return new JsonObject
        {
            ["original_text"] = _engine.Rehydrate(text, sessionId),
            ["session_id"] = sessionId,
            ["local_only"] = true,
        };
    }

    /// <summary>
    /// Restore a masked Word or Excel file into a new copy next to it (never over it). The session
    /// is the one given, else the one the masked copy records, else the one that knows the most
    /// of its placeholders.
    /// </summary>
    private JsonObject RehydrateFile(JsonObject p)
    {
        var path = (string?)p["path"] ?? throw new RpcException(-32602, "path required");
        if (!_info.VaultBacked) throw new RpcException(-32000, "Restoring needs the Cloakwing app's engine, which keeps the original values.");
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".docx" or ".xlsx" or ".txt" or ".md" or ".csv"))
            throw new RpcException(-32000, $"'{ext}' files cannot be restored. Supported: .docx .xlsx .txt .md .csv");
        if (!File.Exists(path)) throw new RpcException(-32000, "File not found: " + path);

        using var doc = ReviewDocument.Open(ReadShared(path), ext);
        var r = _engine.RehydrateDocument(doc, (string?)p["session_id"]);
        string? output = null;
        if (r.Restored > 0)
        {
            output = (string?)p["output_path"] ?? RestoredName(path);
            if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                throw new RpcException(-32602, "The restored copy cannot overwrite the masked file. Choose a different name.");
            File.WriteAllBytes(output, r.Bytes);
        }
        return new JsonObject
        {
            ["output_path"] = output,
            ["session_id"] = r.SessionId,
            ["restored"] = r.Restored,
            ["unknown"] = r.Unknown,
            ["local_only"] = true,
        };
    }

    /// <summary>report.masked.docx -> report.restored.docx (report.restored (2).docx if taken).</summary>
    internal static string RestoredName(string path)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        string ext = Path.GetExtension(path);
        string stem = Path.GetFileNameWithoutExtension(path);
        if (stem.EndsWith(".masked", StringComparison.OrdinalIgnoreCase)) stem = stem.Substring(0, stem.Length - ".masked".Length);
        string candidate = Path.Combine(dir, stem + ".restored" + ext);
        for (int n = 2; File.Exists(candidate) && IsLocked(candidate); n++)
            candidate = Path.Combine(dir, $"{stem}.restored ({n}){ext}");
        return candidate;
    }

    /// <summary>True when a file is open elsewhere (Word or Excel holds it) and cannot be replaced.</summary>
    private static bool IsLocked(string path)
    {
        try { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private JsonObject ListDetections(JsonObject p)
    {
        var sessionId = (string?)p["session_id"] ?? throw new RpcException(-32602, "session_id required");
        return new JsonObject { ["detections"] = ToJson(_engine.ListDetections(sessionId)) };
    }

    private JsonObject Scan(JsonObject p)
    {
        var text = (string?)p["text"] ?? throw new RpcException(-32602, "text required");
        var resolved = _engine.Detect(text);
        return new JsonObject { ["detections"] = ToJson(resolved) };
    }

    private JsonObject GetPolicy() => new()
    {
        ["name"] = _policy.Name,
        ["version"] = _policy.Version,
        ["fingerprint"] = _policy.Fingerprint,
        ["auto_approve_rules"] = _policy.AutoApproveRules,
        ["mask_style"] = _policy.MaskStyle,
        ["expiry_days"] = _policy.ExpiryDays,
    };

    // ---------------------------------------------------------------------------------------------
    // Desktop review API (used by the WPF app): open → the user decides → apply.
    // ---------------------------------------------------------------------------------------------

    private JsonObject GetInfo()
    {
        var sessions = new JsonArray();
        foreach (var s in _engine.ListSessions())
            sessions.Add(new JsonObject
            {
                ["id"] = s.Id,
                ["source"] = s.Source,
                ["created"] = s.CreatedUtc.ToString("o"),
                ["entries"] = s.Entries,
            });

        return new JsonObject
        {
            ["api_version"] = ApiVersion,
            ["policy"] = GetPolicy(),
            ["ner_enabled"] = _info.NerEnabled,
            ["rule_packs"] = ToJson(_info.RulePacks),
            ["audit_mode"] = _info.AuditMode,
            ["audit_records"] = _info.Audit?.Count ?? 0,
            ["audit_ok"] = _info.Audit?.Verify() ?? true,
            ["data_folder"] = _info.DataFolder,
            ["supported"] = ToJson(ReviewDocument.SupportedExtensions),
            ["sessions"] = sessions,
        };
    }

    /// <summary>Open a file (or pasted text) for review: full text, layout, and detections.</summary>
    private JsonObject ReviewOpen(JsonObject p)
    {
        using var doc = OpenForReview(p, out string name, out string ext, out string? path);

        // "complete": the whole name check now (the Office sidebar lists groups at once).
        var analyzed = p["complete"]?.GetValue<bool>() == true ? _engine.AnalyzeFull(doc) : _engine.Analyze(doc);
        var groupOf = new int[analyzed.Count];
        var groups = new JsonArray();
        foreach (var g in _engine.LastGroups)
        {
            foreach (int i in g.Members) groupOf[i] = g.Id;
            groups.Add(new JsonObject
            {
                ["id"] = g.Id, ["type"] = g.Type, ["shape"] = g.Shape, ["example"] = g.Example, ["count"] = g.Members.Count,
                ["context"] = g.Context, ["is_header"] = g.IsHeader, ["mask"] = g.Mask, ["learned"] = g.Learned,
            });
        }

        var detections = new JsonArray();
        int index = 0;
        foreach (var r in analyzed)
        {
            var d = r.Detection;
            detections.Add(new JsonObject
            {
                ["group"] = groupOf[index++],
                ["cell"] = CellOf(doc, d.Start),
                ["start"] = d.Start,
                ["end"] = d.End,
                ["type"] = d.EntityType,
                ["confidence"] = d.Confidence,
                ["needs_review"] = d.NeedsReview,
                ["mask"] = r.MaskByDefault,
                ["source"] = (d.Evidence.FirstOrDefault()?.Source ?? DetectionSource.Rules).ToString().ToLowerInvariant(),
            });
        }

        var sorted = analyzed.Select(r => r.Detection).OrderBy(d => d.Start).ToList();
        var blocks = new JsonArray();
        foreach (var b in doc.Blocks)
        {
            var units = new JsonArray();
            foreach (var u in b.Units)
                units.Add(new JsonArray(u.Row, u.Col, u.Start, u.End));
            // Tables: the header row (a banner above it skipped), or labels down the first column.
            var layout = b.Tabular && b.Units.Count > 0 ? TableAnalyzer.Layout(doc.FullText, b, sorted) : null;
            blocks.Add(new JsonObject
            {
                ["name"] = b.Name, ["tabular"] = b.Tabular, ["units"] = units,
                ["header_row"] = layout?.HeaderRow ?? 0,
                ["label_value"] = layout?.LabelValue ?? false,
                ["across"] = !b.Tabular || b.Units.Count == 0 || DetectionGrouper.HeadersRunAcross(doc.FullText, b, sorted),
            });
        }
        // Text the document holds but does not show (Word field codes), for lining up selections.
        var hidden = new JsonArray();
        foreach (var (start, end) in doc.HiddenRanges) hidden.Add(new JsonArray(start, end));

        return new JsonObject
        {
            ["name"] = name,
            ["ext"] = ext,
            ["path"] = path,
            ["full_text"] = doc.FullText,
            ["blocks"] = blocks,
            ["hidden"] = hidden,
            ["groups"] = groups,
            ["detections"] = detections,
            // Name check progress: the caller continues with review_names until "done".
            ["names"] = new JsonObject { ["next"] = _engine.NameNext, ["done"] = _engine.NameNext >= doc.FullText.Length },
        };
    }

    /// <summary>For spreadsheets: [sheet, row, column] of the cell holding this offset; else null.</summary>
    private static JsonArray? CellOf(ReviewDocument doc, int offset)
    {
        if (!string.Equals(doc.Extension, ".xlsx", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var block in doc.Blocks)
        {
            var units = block.Units;
            int lo = 0, hi = units.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (units[mid].End < offset) lo = mid + 1;
                else if (units[mid].Start > offset) hi = mid - 1;
                else return new JsonArray(block.Name, units[mid].Row, units[mid].Col);
            }
        }
        return null;
    }

    /// <summary>
    /// "Find similar": every value in the document written like the text the user selected, for the
    /// sidebar to preview before the user adds them to the mask. Nothing is masked here.
    /// </summary>
    private JsonObject ReviewSimilar(JsonObject p)
    {
        using var doc = OpenForReview(p, out _, out _, out _);
        bool close = p["close"]?.GetValue<bool>() == true;
        bool literal = p["literal"]?.GetValue<bool>() == true;   // "this value" only, not its format
        // "samples": every piece the user selected (several words, several cells) in one call.
        var samples = (p["samples"] as JsonArray)?.Select(n => (string?)n ?? "").Where(s => s.Trim().Length > 0).ToList()
                      ?? new List<string> { (string?)p["sample"] ?? "" };
        string sample = samples.FirstOrDefault() ?? "";
        var matches = new JsonArray();
        var seen = new HashSet<(int, int)>();
        for (int i = 0; i < samples.Count && i < 5000; i++)
            foreach (var (start, end) in PatternGroups.FindSimilar(doc.FullText, samples[i], close, literal: literal))
            {
                if (!seen.Add((start, end))) continue;
                matches.Add(new JsonObject
                {
                    ["start"] = start, ["end"] = end, ["value"] = doc.FullText.Substring(start, end - start),
                    ["cell"] = CellOf(doc, start), ["sample"] = i,
                });
            }
        foreach (var node in p["cells"] as JsonArray ?? new JsonArray())
        {
            if (node is not JsonArray c || c.Count != 3) continue;
            string sheet = (string?)c[0] ?? "";
            int row = c[1]!.GetValue<int>(), col = c[2]!.GetValue<int>();
            var block = doc.Blocks.FirstOrDefault(b => b.Tabular && string.Equals(b.Name, sheet, StringComparison.OrdinalIgnoreCase));
            var unit = block?.Units.FirstOrDefault(u => u.Row == row && u.Col == col);
            if (unit is null || !seen.Add((unit.Start, unit.End))) continue;
            matches.Add(new JsonObject
            {
                ["start"] = unit.Start, ["end"] = unit.End, ["value"] = doc.FullText.Substring(unit.Start, unit.End - unit.Start),
                ["cell"] = new JsonArray(block!.Name, row, col), ["sample"] = -1,
            });
        }

        string shape = PatternGroups.ShapeKey(sample.Trim());
        return new JsonObject
        {
            ["shape"] = shape == "*" ? sample.Trim() : shape,
            ["type"] = shape == "*" ? "TERM" : "ID",
            ["matches"] = matches,
        };
    }

    /// <summary>
    /// The user's group decisions from a review: remembered for next time and used as training
    /// examples. Formats and headers/preceding words only, never the values themselves.
    /// </summary>
    private JsonObject ReviewFeedback(JsonObject p)
    {
        string ext = (string?)p["ext"] ?? ".txt";
        int recorded = 0;
        foreach (var node in p["groups"] as JsonArray ?? new JsonArray())
        {
            if (node is not JsonObject g || (string?)g["type"] is not { } type) continue;
            _engine.RecordGroupFeedback(ext, type, (string?)g["shape"] ?? "*", (string?)g["context"] ?? "",
                                        g["is_header"]?.GetValue<bool>() == true, g["mask"]?.GetValue<bool>() == true,
                                        g["count"]?.GetValue<int>() ?? 1);
            recorded++;
        }

        // Manual edits ("Mask it", "Don't mask it"): learned by place and format, read from the file.
        int places = 0;
        if (p["edits"] is JsonArray editNodes && editNodes.Count > 0 && (string?)p["path"] is { } path && File.Exists(path))
        {
            var edits = editNodes.OfType<JsonObject>()
                .Where(e => e["start"] is not null && e["end"] is not null)
                .Select(e => (e["start"]!.GetValue<int>(), e["end"]!.GetValue<int>(), e["mask"]?.GetValue<bool>() == true))
                .ToList();
            using var doc = OpenForReview(new JsonObject { ["path"] = path }, out _, out _, out _);
            places = _engine.RecordEdits(doc, edits);
        }
        return new JsonObject { ["recorded"] = recorded, ["places"] = places, ["learned_total"] = _engine.LearnedCount };
    }

    /// <summary>Continue the name check of an opened document for about two seconds.</summary>
    private JsonObject ReviewNames(JsonObject p)
    {
        using var doc = OpenForReview(p, out _, out _, out _);
        int from = p["from"]?.GetValue<int>() ?? 0;
        var (found, next) = _engine.AnalyzeNames(doc, from, TimeSpan.FromSeconds(2));

        var detections = new JsonArray();
        foreach (var r in found)
        {
            var d = r.Detection;
            detections.Add(new JsonObject
            {
                ["start"] = d.Start, ["end"] = d.End, ["type"] = d.EntityType, ["confidence"] = d.Confidence,
                ["needs_review"] = d.NeedsReview, ["mask"] = r.MaskByDefault, ["source"] = "bertner",
            });
        }
        return new JsonObject
        {
            ["detections"] = detections,
            ["names"] = new JsonObject { ["next"] = next, ["done"] = next >= doc.FullText.Length, ["total"] = doc.FullText.Length },
        };
    }

    /// <summary>Mask the spans the user approved and (when a path is given) write the masked copy.</summary>
    private JsonObject ReviewApply(JsonObject p)
    {
        using var doc = OpenForReview(p, out string name, out _, out string? path);

        var spans = new List<ReviewSpan>();
        foreach (var s in p["spans"] as JsonArray ?? new JsonArray())
        {
            if (s is not JsonObject o || o["start"] is null || o["end"] is null) continue;
            spans.Add(new ReviewSpan(o["start"]!.GetValue<int>(), o["end"]!.GetValue<int>(), (string?)o["type"] ?? "VALUE"));
        }

        string? outputPath = (string?)p["output_path"];
        if (outputPath is not null && path is not null &&
            string.Equals(Path.GetFullPath(outputPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new RpcException(-32602, "The masked copy cannot overwrite the original file. Choose a different name.");

        var r = _engine.MaskReviewed(doc, spans, (string?)p["session_id"],
                                     (string?)p["mask_style"] ?? _policy.MaskStyle, name);
        _outputChars = r.TextExtract?.Length ?? 0;
        if (outputPath is not null)
            File.WriteAllBytes(outputPath, r.MaskedBytes);

        return new JsonObject
        {
            ["session_id"] = r.SessionId,
            ["masked_text"] = r.TextExtract,
            ["output_path"] = outputPath,
            ["masked"] = r.Detections.Count,
        };
    }

    private static ReviewDocument OpenForReview(JsonObject p, out string name, out string ext, out string? path)
    {
        path = (string?)p["path"];
        if (path is null)
        {
            var text = (string?)p["text"] ?? throw new RpcException(-32602, "path or text required");
            name = (string?)p["name"] ?? "Pasted text";
            ext = ".txt";
            return ReviewDocument.FromText(text);
        }

        ext = Path.GetExtension(path).ToLowerInvariant();
        name = Path.GetFileName(path);
        if (!ReviewDocument.IsSupported(ext))
            throw new RpcException(-32000, $"'{ext}' files are not supported yet. Supported: " +
                                           string.Join(" ", ReviewDocument.SupportedExtensions));
        if (!File.Exists(path))
            throw new RpcException(-32000, "File not found: " + path);
        return ReviewDocument.Open(ReadShared(path), ext);
    }

    /// <summary>Read a file that Word or Excel may currently have open.</summary>
    private static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[fs.Length];
        int read = 0;
        while (read < bytes.Length)
        {
            int n = fs.Read(bytes, read, bytes.Length - read);
            if (n == 0) break;
            read += n;
        }
        return bytes;
    }

    private static JsonArray ToJson(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return arr;
    }

    private static JsonArray ToJson(IEnumerable<ResolvedDetection> dets)
    {
        var arr = new JsonArray();
        foreach (var d in dets)
            arr.Add(new JsonObject
            {
                ["type"] = d.EntityType,
                ["start"] = d.Start,
                ["end"] = d.End,
                ["confidence"] = d.Confidence,
                ["ocr_confidence"] = d.OcrConfidence,
                ["needs_review"] = d.NeedsReview,
            });
        return arr;
    }

    private static JsonArray ToJson(IEnumerable<DetectionHit> dets)
    {
        var arr = new JsonArray();
        foreach (var d in dets)
            arr.Add(new JsonObject
            {
                ["type"] = d.EntityType,
                ["start"] = d.Start,
                ["end"] = d.End,
                ["source"] = d.Source.ToString().ToLowerInvariant(),
                ["confidence"] = d.Confidence,
                ["ocr_confidence"] = d.OcrConfidence,
                ["needs_review"] = d.NeedsReview,
                ["approved"] = d.Approved,
            });
        return arr;
    }

    private sealed class RpcException : Exception
    {
        public int Code { get; }
        public RpcException(int code, string message) : base(message) => Code = code;
    }
}

/// <summary>Static facts about the running service, shown on the app's Policy &amp; audit tab.</summary>
public sealed class ServiceInfo
{
    public bool NerEnabled { get; init; }
    public IReadOnlyList<string> RulePacks { get; init; } = Array.Empty<string>();
    public IAuditLog? Audit { get; init; }
    public string DataFolder { get; init; } = "";
    /// <summary>How the audit trail is kept, in words for the UI.</summary>
    public string AuditMode { get; init; } = "In memory";
    public string Version { get; init; } = "1.0.0";
    /// <summary>Hash of the name model file, or null when running rules only.</summary>
    public string? ModelVersion { get; init; }
    public string RulePackHash { get; init; } = "";
    /// <summary>True when placeholders are kept in the encrypted vault (restorable masking).</summary>
    public bool VaultBacked { get; init; }
    /// <summary>PDF / image redaction. Null in this build: see <see cref="IFileRedactor"/>.</summary>
    public IFileRedactor? Redactor { get; init; }
    /// <summary>
    /// Installed copies: which programs may read the vault (restore). Null = no restriction
    /// (development builds, the in-process Office fallback).
    /// </summary>
    public Func<string?, bool>? VaultCallerAllowed { get; init; }
    /// <summary>The free allowance and the subscription. Null = no limits (development, tests).</summary>
    public LicenceManager? Licence { get; init; }
    /// <summary>The message a refused caller receives.</summary>
    public string VaultRefusal { get; init; } = "Restoring is not available to this program.";
    /// <summary>Recompute the audit chain; null when the log cannot be verified.</summary>
    public Func<(bool Ok, int Entries, string Message)>? VerifyAudit { get; init; }
}

/// <summary>
/// Extension point for PDF and image redaction (OCR, rasterise-then-redact). Nothing implements it
/// in this build. To add it later: implement this in Sa.Pdf / Sa.Ocr, hand an instance to the host
/// through <see cref="ServiceInfo.Redactor"/>, and <c>redact.file</c> and the "pdfRedaction" /
/// "ocr" feature flags switch on by themselves. To read text out of a new file type for review,
/// register it with <see cref="Cloakwing.Document.ReviewDocument.RegisterFormat"/>.
/// </summary>
public interface IFileRedactor
{
    /// <summary>File extensions handled, lower case with the dot (".pdf", ".png").</summary>
    IReadOnlyList<string> Extensions { get; }
    /// <summary>True when images are read with OCR.</summary>
    bool UsesOcr { get; }
    FileRedactionResult Redact(string path, string outputPath);
}

/// <param name="Verified">True when no detected value could be read back from the output.</param>
public sealed record FileRedactionResult(string OutputPath, bool Verified, int Redactions, string Message);
