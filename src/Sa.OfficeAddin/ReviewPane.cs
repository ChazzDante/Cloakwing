using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Cloakwing.OfficeAddIn
{
    /// <summary>
    /// The sidebar shown inside Word and Excel. Scan lists what was found as groups (same type and
    /// format, e.g. every XXXX#### ID is one row), highlights the matches in the document, and
    /// Create masked copy writes a masked copy next to the original. The user's group decisions
    /// are sent back to the engine so the same choice is pre-selected next time.
    /// Highlights are temporary: they are removed again on rescan, when the sidebar closes and
    /// before the masked copy is made, and the document's saved state is left as it was.
    /// </summary>
    [ComVisible(true)]
    [Guid("C4A9D1E7-82B3-4E5F-A6C0-9D3B7F1E2A44")]
    [ProgId(ComProgId)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public class ReviewPane : UserControl
    {
        public const string ComProgId = "Cloakwing.ReviewPane";
        private static readonly Color Accent = Color.FromArgb(228, 106, 0);
        private static readonly Color Muted = Color.FromArgb(95, 107, 102);

        // Highlight colours. Word uses its highlight palette; Excel takes BGR colour values.
        private const int WordMasked = 7;          // wdYellow
        private const int WordKept = 16;           // wdGray25
        private const int WordNone = 0;            // wdNoHighlight
        private const int ExcelMasked = 0x66E6FF;  // soft yellow
        private const int ExcelKept = 0xD9D9D9;    // light grey
        private const int XlNone = -4142;
        private const int MaxMarks = 3000;         // Word: places highlighted one by one, capped so a huge document stays responsive
        private const int MaxExcelMarks = 200000;  // Excel: cells highlighted (coloured a run of cells at a time)
        private const int MaxValuesPerGroup = 60;
        private const int MaxPieces = 20000;       // paragraphs or table cells read from one selection
        private const long MaxLooked = 5000000;    // Excel cells looked at in one selection
        private const int ShortValue = 60;         // a selection up to this long is a value: masked or kept everywhere
        private const int EditHeight = 146;
        /// <summary>Display scale (1.5 at 150 %). Sizes below are written for 100 % and multiplied by it.</summary>
        public static readonly float Dpi = ReadDpi();
        private const string NotInFile = "Your selection was not found in the saved file. If you changed the document, save it and scan again.";

        private readonly Label _status = new Label();
        private readonly Label _badge = new Label();
        private readonly Button _scan = new Button();
        private readonly Button _mask = new Button();
        private readonly LinkLabel _restore = new LinkLabel();
        private readonly CheckBox _highlight = new CheckBox();
        private readonly ListView _list = new ListView();

        // "Edit masks": mask or keep what the user selects (a value, paragraphs, tables, rows,
        // columns, cells), or preview every value written like a selection before masking them.
        private readonly Button _edit = new Button();
        private readonly Panel _editPanel = new Panel();
        private readonly HashSet<Det> _kept = new HashSet<Det>();   // places the user chose not to mask
        private readonly CheckBox _close = new CheckBox();
        private readonly Panel _previewBar = new Panel();
        private readonly Label _previewText = new Label();
        private readonly List<Mark> _preview = new List<Mark>();
        private List<Det> _previewDets = new List<Det>();
        private string _previewType, _previewShape, _previewSample;
        private const int WordPreview = 3;          // wdTurquoise
        private const int ExcelPreview = 0xF5D9A6;  // light blue (BGR)

        private object _app;
        private string _path;
        private string _ext;
        private string _fullText = "";
        private List<(int Start, int End)> _hidden = new List<(int Start, int End)>();   // Word field codes
        private readonly Dictionary<string, SheetCells> _sheets = new Dictionary<string, SheetCells>(StringComparer.OrdinalIgnoreCase);
        private List<Det> _dets = new List<Det>();
        private List<Group> _groups = new List<Group>();
        private readonly List<Mark> _marks = new List<Mark>();
        private bool _marksShown;
        private bool _loading;

        private sealed class Det
        {
            public int Start, End, Group;
            public string Type, Value, Sheet;
            public int Row, Col;
            public object WordRange;   // Word: the paragraph or cell a piece masked by hand came from
        }

        private sealed class Group
        {
            public int Id, Count, Next;
            public string Type, Shape, Example, Context;
            public bool IsHeader, Mask, Learned;
            public bool Manual;         // added by "Mask it" / "Mask all like it": its places are learned
        }

        /// <summary>One highlighted range (Word) or cell (Excel) and what it looked like before.</summary>
        private sealed class Mark
        {
            public int Group;
            public Det Det;             // the detection at this place
            public List<Det> Dets;      // Excel: every detection in the cell
            public string Value = "";
            public object Target;       // Word Range (Excel cells are reached through Sheet, Row, Col)
            public object Sheet;        // Excel worksheet
            public string SheetName;
            public int Row, Col;
            public int OldWordColor;
            public int OldPattern;
            public object OldColor;
        }

        /// <summary>Excel: where each non-empty cell of a sheet is in the scanned text.</summary>
        private sealed class SheetCells
        {
            public string Name;
            public readonly Dictionary<long, int[]> Cells = new Dictionary<long, int[]>();   // cell -> [start, end]
            public readonly List<int[]> ByOffset = new List<int[]>();                        // [start, end, row, col]
            public int FirstRow = int.MaxValue, FirstCol = int.MaxValue;
            public bool Across = true;   // labels run across the first row (else down the first column)
            public int HeaderRow;        // the row of column labels (a banner above it skipped); 0 when none
            public bool LabelValue;      // a label | value sheet: the first column labels each row
            public static long Key(int row, int col) { return ((long)row << 20) | (uint)col; }
        }

        /// <summary>One part of a selection: a line of a paragraph or table cell (Word), or a cell (Excel).</summary>
        private sealed class Piece
        {
            public string Text = "";
            public object Range;                 // Word: the paragraph or cell it is in (none for Ctrl+click pieces)
            public string Sheet;                 // Excel: the cell
            public int Row, Col;
            public string Type;                  // Excel: the label of the cell's column (or row), as a type
            public int Start = -1, End = -1;     // where it is in the scanned text
        }

        /// <summary>A stretch of the document selected in one go, with the text just around it.</summary>
        private sealed class Stretch
        {
            public readonly List<Piece> Pieces = new List<Piece>();
            public string Before = "", After = "";
        }

        /// <summary>What the user selected.</summary>
        private sealed class Picked
        {
            public readonly List<Stretch> Stretches = new List<Stretch>();
            public bool Many;          // paragraphs, tables, rows, columns, several cells: those places only
            public int Labels;         // Excel: column (or row) label cells left out
            public bool Cut;           // more was selected than is read at once
            public List<Piece> Pieces() { return Stretches.SelectMany(s => s.Pieces).ToList(); }
        }

        public ReviewPane()
        {
            LibraryResolver.Install();   // the engine library (Sa.Core) is loaded from the add-in folder
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Color.White;
            Padding = new Padding(12);

            var title = new Label { Text = "Cloakwing", Font = new Font("Segoe UI Semibold", 12.5f), Dock = DockStyle.Top, Height = 30 };
            var note = new Label
            {
                Text = "Runs on this computer only. Each row is one kind of value; click a row to jump to it.",
                ForeColor = Muted, Dock = DockStyle.Top, Height = 38,
            };

            StyleButton(_scan, "Scan this document", false);
            _scan.Click += delegate { Scan(); };
            StyleButton(_mask, "Create masked copy", true);
            _mask.Dock = DockStyle.Bottom;
            _mask.Enabled = false;
            _mask.Click += delegate { CreateMaskedCopy(); };

            // Restore: this document is a masked copy (or a model's edit of one).
            _restore.Text = "Restore original values (masked copy)";
            _restore.LinkColor = Accent;
            _restore.Dock = DockStyle.Bottom;
            _restore.Height = 26;
            _restore.TextAlign = ContentAlignment.MiddleCenter;
            _restore.Click += delegate { RestoreOriginals(); };
            new ToolTip().SetToolTip(_restore, "This document holds placeholders like [PERSON_1]? Write a restored copy with the original values next to it and open it. Stays on this computer.");

            _highlight.Text = "Highlight in document";
            _highlight.Checked = true;
            _highlight.AutoSize = true;
            _highlight.CheckedChanged += delegate { if (_highlight.Checked) ShowHighlights(); else ClearHighlights(); };

            var all = new LinkLabel { Text = "Tick all", AutoSize = true, LinkColor = Accent };
            var none = new LinkLabel { Text = "Untick all", AutoSize = true, LinkColor = Accent };
            all.Click += delegate { SetAll(true); };
            none.Click += delegate { SetAll(false); };
            var links = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 26 };
            links.Controls.Add(_highlight);
            links.Controls.Add(all);
            links.Controls.Add(none);

            StyleButton(_edit, "Edit masks", false);
            _edit.Enabled = false;
            _edit.Click += delegate { ToggleEdit(); };
            new ToolTip().SetToolTip(_edit, "Mask what the scan missed, or unmask what it flagged, by selecting it in the document: words, paragraphs, tables, rows, columns or cells.");

            // The edit panel: what to do with what is selected in the document.
            _editPanel.Dock = DockStyle.Top;
            _editPanel.Height = EditHeight;
            _editPanel.Visible = false;
            _editPanel.BackColor = Color.FromArgb(247, 248, 246);
            _editPanel.Padding = new Padding(8, 6, 8, 6);
            var how = new Label
            {
                Text = "Select a value, text, a table, rows, columns or cells (as much as you like), then:",
                Dock = DockStyle.Top, Height = 36, ForeColor = Color.FromArgb(28, 35, 33),
            };
            var maskThis = EditButton("Mask it",
                "Mask what you selected. A single value is masked everywhere it appears; paragraphs, tables, rows, columns and cell ranges are masked where they are.", true);
            maskThis.Click += delegate { MaskSelection(); };
            var keepThis = EditButton("Don't mask it",
                "Unmask everything in your selection. A single value is kept everywhere it appears.", false);
            keepThis.Click += delegate { KeepSelection(); };
            var row1 = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34 };
            row1.Controls.Add(maskThis);
            row1.Controls.Add(keepThis);
            var maskLike = EditButton("Mask all like it...", "Preview every value written the same way (for example every ID shaped like INCA1234) before masking them.", false);
            maskLike.Width = 150;
            maskLike.Click += delegate { FindSimilar(); };
            _close.Text = "close formats too";
            _close.AutoSize = true;
            _close.Checked = true;
            _close.Margin = new Padding(6, 7, 0, 0);
            new ToolTip().SetToolTip(_close, "Also find values whose letter or digit runs are up to 2 characters shorter or longer (INCA1234 also finds AB12345).");
            var row2 = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34 };
            row2.Controls.Add(maskLike);
            row2.Controls.Add(_close);
            var legend = new Label
            {
                Text = "Yellow = masked, grey = kept, blue = preview.",
                Dock = DockStyle.Top, Height = 20, ForeColor = Muted,
            };
            // Docked top controls stack in reverse order of being added.
            _editPanel.Controls.Add(_previewBar);
            _editPanel.Controls.Add(legend);
            _editPanel.Controls.Add(row2);
            _editPanel.Controls.Add(row1);
            _editPanel.Controls.Add(how);

            _previewBar.Dock = DockStyle.Bottom;   // lives inside the edit panel, under its buttons
            _previewBar.Height = 84;
            _previewBar.Visible = false;
            _previewBar.BackColor = Color.FromArgb(222, 240, 250);
            _previewBar.Padding = new Padding(6, 4, 6, 4);
            _previewText.Dock = DockStyle.Top;
            _previewText.Height = 46;
            _previewText.ForeColor = Color.FromArgb(20, 60, 90);
            var add = new Button { Text = "Add to mask", Width = 110, Height = 26, FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White };
            add.FlatAppearance.BorderColor = Accent;
            add.Click += delegate { AddPreview(); };
            var cancel = new Button { Text = "Cancel", Width = 80, Height = 26, FlatStyle = FlatStyle.Flat, BackColor = Color.White };
            cancel.Click += delegate { ClearPreview(); _status.Text = "Preview cleared."; };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30 };
            buttons.Controls.Add(add);
            buttons.Controls.Add(cancel);
            _previewBar.Controls.Add(buttons);
            _previewBar.Controls.Add(_previewText);

            _list.View = View.Details;
            _list.CheckBoxes = true;
            _list.FullRowSelect = true;
            _list.ShowItemToolTips = true;
            _list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            _list.BorderStyle = BorderStyle.FixedSingle;
            _list.Dock = DockStyle.Fill;
            _list.Columns.Add("Type", 92);
            _list.Columns.Add("Format / value", 110);
            _list.Columns.Add("#", 38, HorizontalAlignment.Right);
            _list.Columns.Add("Context", 100);
            _list.ItemChecked += (s, e) => { if (!_loading) GroupChanged((Group)e.Item.Tag, e.Item.Checked); };
            _list.MouseClick += (s, e) => { var hit = _list.HitTest(e.Location); if (hit.Item != null && hit.Location != ListViewHitTestLocations.StateImage) JumpTo((Group)hit.Item.Tag); };
            _list.Resize += delegate { _list.Columns[3].Width = Math.Max(Px(80), _list.ClientSize.Width - _list.Columns[0].Width - _list.Columns[1].Width - _list.Columns[2].Width - Px(4)); };

            _status.Dock = DockStyle.Bottom;
            _status.Height = 58;
            _status.ForeColor = Muted;
            _status.Text = "Save the document, then press Scan.";

            _badge.Dock = DockStyle.Top;
            _badge.Height = 50;
            _badge.Visible = false;
            _badge.BackColor = Color.FromArgb(255, 244, 206);
            _badge.ForeColor = Color.FromArgb(102, 77, 3);
            _badge.Padding = new Padding(6, 4, 6, 4);
            _badge.Text = "Fallback: rules only. Names without a title may be missed, and the masked copy cannot be restored. Open the Cloakwing app for full checking.";

            // Docked controls stack in reverse order of being added: the list fills what is left.
            Controls.Add(_list);
            Controls.Add(links);
            Controls.Add(_editPanel);
            Controls.Add(_edit);
            Controls.Add(new Panel { Height = 6, Dock = DockStyle.Top });
            Controls.Add(new Panel { Height = 8, Dock = DockStyle.Top });
            Controls.Add(_scan);
            Controls.Add(_badge);
            Controls.Add(note);
            Controls.Add(title);
            Controls.Add(_status);
            Controls.Add(new Panel { Height = 8, Dock = DockStyle.Bottom });
            Controls.Add(_mask);
            Controls.Add(new Panel { Height = 4, Dock = DockStyle.Bottom });
            Controls.Add(_restore);

            // Text follows the display scale but the sizes above are pixels: scale them too, or at
            // 150 % labels and buttons cut their text off.
            if (Dpi > 1.05f)
            {
                Scale(new SizeF(Dpi, Dpi));
                foreach (ColumnHeader c in _list.Columns) c.Width = Px(c.Width);
            }
        }

        /// <summary>A size written for 100 % display scale, at the current scale.</summary>
        public static int Px(int pixels) { return (int)Math.Round(pixels * Dpi); }

        private static float ReadDpi()
        {
            try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return Math.Max(1f, g.DpiX / 96f); }
            catch (Exception) { return 1f; }
        }

        /// <summary>Called by the add-in with the Word or Excel application object.</summary>
        public void Attach(object application) { _app = application; }

        private static void StyleButton(Button b, string text, bool primary)
        {
            b.Text = text;
            b.Height = 36;
            b.Dock = DockStyle.Top;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(185, 191, 184);
            b.BackColor = primary ? Accent : Color.White;
            b.ForeColor = primary ? Color.White : Color.FromArgb(28, 35, 33);
            if (primary) b.Font = new Font("Segoe UI Semibold", 9.5f);
        }

        private bool IsExcel()
        {
            dynamic app = _app;
            return ((string)app.Name).IndexOf("Excel", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private dynamic ActiveFile()
        {
            dynamic app = _app;
            if (app == null) return null;
            return IsExcel() ? app.ActiveWorkbook : app.ActiveDocument;
        }

        // =========================================================================================
        // Scan
        // =========================================================================================

        private void Scan()
        {
            Run("Scanning...", delegate
            {
                ClearPreview();
                ClearHighlights();
                _marks.Clear();
                _kept.Clear();

                dynamic file = ActiveFile();
                if (file == null) { _status.Text = "Open a document first."; return; }
                if (string.IsNullOrEmpty((string)file.Path)) { _status.Text = "Save the document first. The scan reads the saved file."; return; }
                if (!(bool)file.Saved)
                {
                    var answer = MessageBox.Show("This document has unsaved changes. Save it now so the scan sees them?",
                                                 "Cloakwing", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (answer == DialogResult.Cancel) { _status.Text = "Scan cancelled."; return; }
                    if (answer == DialogResult.Yes) file.Save();
                }

                _path = (string)file.FullName;
                _ext = Path.GetExtension(_path).ToLowerInvariant();
                _status.Text = "Scanning the whole document, names included...";
                _status.Refresh();
                var result = EngineClient.Call("review_open", new Dictionary<string, object> { { "path", _path }, { "complete", true } });
                string fullText = (string)result["full_text"];
                _fullText = fullText;
                ReadLayout(result);

                _dets = ((object[])result["detections"]).Cast<Dictionary<string, object>>().Select(d =>
                {
                    var det = new Det
                    {
                        Start = Convert.ToInt32(d["start"]), End = Convert.ToInt32(d["end"]),
                        Group = Convert.ToInt32(d["group"]), Type = Convert.ToString(d["type"]),
                    };
                    det.Value = fullText.Substring(det.Start, det.End - det.Start);
                    object cell;
                    if (d.TryGetValue("cell", out cell) && cell is object[] c && c.Length == 3)
                    {
                        det.Sheet = Convert.ToString(c[0]); det.Row = Convert.ToInt32(c[1]); det.Col = Convert.ToInt32(c[2]);
                    }
                    return det;
                }).ToList();

                _groups = ((object[])result["groups"]).Cast<Dictionary<string, object>>().Select(g => new Group
                {
                    Id = Convert.ToInt32(g["id"]), Type = Convert.ToString(g["type"]), Shape = Convert.ToString(g["shape"]),
                    Example = Convert.ToString(g["example"]), Count = Convert.ToInt32(g["count"]),
                    Context = Convert.ToString(g["context"]), IsHeader = Convert.ToBoolean(g["is_header"]),
                    Mask = Convert.ToBoolean(g["mask"]), Learned = Convert.ToBoolean(g["learned"]),
                }).OrderByDescending(g => g.Count).ThenBy(g => g.Type).ToList();

                FillList();
                _mask.Enabled = true;
                _edit.Enabled = true;
                _status.Text = "Finding the matches in the document...";
                _status.Refresh();
                LocateMatches();
                if (_highlight.Checked) ShowHighlights();
                UpdateCount();
            });
        }

        /// <summary>Where the cells of each sheet are in the text, and which text Word does not show.</summary>
        private void ReadLayout(Dictionary<string, object> result)
        {
            _hidden = new List<(int Start, int End)>();
            object hidden;
            if (result.TryGetValue("hidden", out hidden) && hidden is object[] ranges)
                foreach (var r in ranges.OfType<object[]>().Where(r => r.Length == 2))
                    _hidden.Add((Convert.ToInt32(r[0]), Convert.ToInt32(r[1])));

            _sheets.Clear();
            object blocks;
            if (!result.TryGetValue("blocks", out blocks) || !(blocks is object[] list)) return;
            foreach (var b in list.OfType<Dictionary<string, object>>())
            {
                object across;
                if (!Convert.ToBoolean(b["tabular"])) continue;
                object headerRow, labelValue;
                var sheet = new SheetCells
                {
                    Name = Convert.ToString(b["name"]),
                    Across = !b.TryGetValue("across", out across) || Convert.ToBoolean(across),
                    HeaderRow = b.TryGetValue("header_row", out headerRow) ? Convert.ToInt32(headerRow) : 0,
                    LabelValue = b.TryGetValue("label_value", out labelValue) && Convert.ToBoolean(labelValue),
                };
                foreach (var u in ((object[])b["units"]).OfType<object[]>().Where(u => u.Length == 4))
                {
                    int row = Convert.ToInt32(u[0]), col = Convert.ToInt32(u[1]), start = Convert.ToInt32(u[2]), end = Convert.ToInt32(u[3]);
                    sheet.Cells[SheetCells.Key(row, col)] = new[] { start, end };
                    sheet.ByOffset.Add(new[] { start, end, row, col });
                    sheet.FirstRow = Math.Min(sheet.FirstRow, row);
                    sheet.FirstCol = Math.Min(sheet.FirstCol, col);
                }
                sheet.ByOffset.Sort((x, y) => x[0].CompareTo(y[0]));
                _sheets[sheet.Name] = sheet;
            }
        }

        private void FillList()
        {
            _loading = true;
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var g in _groups)
            {
                string format = g.Shape != "*" ? g.Shape : g.IsHeader && g.Count > 1 ? "all values" : Short(g.Example, 40);
                var item = new ListViewItem(new[] { g.Type, format, g.Count.ToString(), g.Context + (g.Learned ? "  (learned)" : "") });
                item.Checked = g.Mask;
                item.Tag = g;
                item.ToolTipText = "e.g. " + Short(g.Example, 60) +
                                   (g.Context.Length > 0 ? (g.IsHeader ? "\nHeader: " : "\nAfter: ") + g.Context : "") +
                                   (g.Learned ? "\nPre-selected from your earlier choice for this format and context." : "");
                if (g.Learned) item.ForeColor = Color.FromArgb(15, 107, 79);
                _list.Items.Add(item);
            }
            _list.EndUpdate();
            _loading = false;
        }

        private static string Short(string s, int max)
        {
            s = (s ?? "").Replace("\n", " ").Replace("\r", " ").Replace("\a", " ").Replace("\v", " ");
            return s.Length > max ? s.Substring(0, max - 3) + "..." : s;
        }

        private void UpdateCount()
        {
            int groups = _list.CheckedItems.Count;
            int items = MaskedSpans().Count;
            _status.Text = _groups.Count == 0
                ? "Nothing sensitive was found automatically."
                : groups + " of " + _groups.Count + " group(s) ticked, " + items + " item(s) will be masked." +
                  (_marks.Count >= (IsExcel() ? MaxExcelMarks : MaxMarks) ? " Only the first " + _marks.Count + " matches are highlighted." : "");
        }

        private void SetAll(bool value)
        {
            _loading = true;
            foreach (ListViewItem item in _list.Items) { item.Checked = value; ((Group)item.Tag).Mask = value; }
            _loading = false;
            Recolor();
            UpdateCount();
        }

        private void GroupChanged(Group g, bool mask)
        {
            g.Mask = mask;
            Recolor();
            UpdateCount();
        }

        // =========================================================================================
        // What gets masked
        // =========================================================================================

        /// <summary>Spans the masked copy will mask: every detection in a ticked row that is not
        /// kept, overlapping ones joined into one. Sorted and disjoint.</summary>
        private List<Det> MaskedSpans()
        {
            var ticked = new HashSet<int>(_groups.Where(g => g.Mask).Select(g => g.Id));
            return Join(_dets.Where(d => ticked.Contains(d.Group) && !_kept.Contains(d)));
        }

        /// <summary>Detections that end up masked: their own, or inside one that is masked.</summary>
        private HashSet<Det> MaskedPlaces()
        {
            var spans = MaskedSpans();
            return new HashSet<Det>(_dets.Where(d => Inside(spans, d.Start, d.End)));
        }

        /// <summary>Join overlapping spans (the longer one's type is kept); sorted and disjoint.</summary>
        private static List<Det> Join(IEnumerable<Det> dets)
        {
            var joined = new List<Det>();
            foreach (var d in dets.Where(x => x.End > x.Start).OrderBy(x => x.Start).ThenByDescending(x => x.End))
            {
                var last = joined.Count > 0 ? joined[joined.Count - 1] : null;
                if (last != null && d.Start < last.End)
                {
                    if (d.End - d.Start > last.End - last.Start) last.Type = d.Type;
                    last.End = Math.Max(last.End, d.End);
                }
                else joined.Add(new Det { Start = d.Start, End = d.End, Type = d.Type });
            }
            return joined;
        }

        /// <summary>Index of the last of the sorted spans that starts at or before offset, or -1.</summary>
        private static int LastAtOrBefore(List<Det> spans, int offset)
        {
            int lo = 0, hi = spans.Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (spans[mid].Start <= offset) { found = mid; lo = mid + 1; } else hi = mid - 1;
            }
            return found;
        }

        /// <summary>True when [start, end) lies inside one of the sorted, disjoint spans.</summary>
        private static bool Inside(List<Det> spans, int start, int end)
        {
            int i = LastAtOrBefore(spans, start);
            return end > start && i >= 0 && spans[i].End >= end;
        }

        /// <summary>True when [start, end) overlaps one of the sorted, disjoint spans.</summary>
        private static bool Touches(List<Det> spans, int start, int end)
        {
            int i = LastAtOrBefore(spans, end - 1);
            return end > start && i >= 0 && spans[i].End > start;
        }

        // =========================================================================================
        // Highlighting
        // =========================================================================================

        /// <summary>Find where each detection is in the open document (without colouring yet).</summary>
        private void LocateMatches()
        {
            _marks.Clear();
            if (IsExcel()) LocateExcel(); else LocateWord();
            // Larger places first, so a value inside a masked paragraph is coloured after it.
            var ordered = _marks.OrderByDescending(m => m.Det == null ? 0 : m.Det.End - m.Det.Start).ToList();
            _marks.Clear();
            _marks.AddRange(ordered);
        }

        private void LocateWord()
        {
            object doc = ActiveFile();
            foreach (var g in _groups)
            {
                var dets = _dets.Where(d => d.Group == g.Id).OrderBy(d => d.Start).ToList();
                // Pieces masked by hand from a selection: their own paragraph or cell.
                foreach (var d in dets.Where(d => d.WordRange != null))
                    if (!AddMark(g.Id, d.WordRange, d)) return;
                // Everything else: find each value in the document and tie each place to its detection.
                var byValue = dets.Where(d => d.WordRange == null).GroupBy(d => d.Value.Trim())
                                  .Where(v => v.Key.Length > 0 && v.Key.Length < 250 && v.Key.IndexOf('\n') < 0)
                                  .Take(MaxValuesPerGroup);
                foreach (var value in byValue)
                    if (!LinkHits(g.Id, value.Key, FindAll(doc, value.Key), value.ToList())) return;
            }
        }

        /// <summary>Every place Word finds the value (main text), in order.</summary>
        private static List<object> FindAll(object doc, string value)
        {
            var hits = new List<object>();
            dynamic range = ((dynamic)doc).Content;
            dynamic find = range.Find;
            find.ClearFormatting();
            find.Text = value.Replace("^", "^^");
            find.MatchCase = true;
            find.MatchWildcards = false;
            find.Forward = true;
            find.Wrap = 0; // wdFindStop
            int guard = 0;
            while ((bool)find.Execute() && guard++ < 500)
            {
                hits.Add(range.Duplicate);
                range.Collapse(0); // wdCollapseEnd
            }
            return hits;
        }

        /// <summary>
        /// Tie the places Word found to the detections of that value. With as many places as
        /// detections they pair up in order; otherwise (the value also occurs inside longer words, or
        /// in a header Word's search skips) each place is placed by the text around it, and places
        /// that are not a detection are left unmarked. False once the highlight cap is reached.
        /// </summary>
        private bool LinkHits(int group, string value, List<object> hits, List<Det> dets)
        {
            if (hits.Count == dets.Count)
            {
                for (int i = 0; i < hits.Count; i++)
                    if (!AddMark(group, hits[i], dets[i])) return false;
                return true;
            }
            var free = new HashSet<Det>(dets);
            var unplaced = new List<object>();
            foreach (var hit in hits)
            {
                var place = PlaceOf(hit, value);
                if (!place.HasValue) { unplaced.Add(hit); continue; }
                var det = dets.FirstOrDefault(d => free.Contains(d) && d.Start < place.Value.End && place.Value.Start < d.End);
                if (det == null) continue;   // that place is not one of the detections (part of a longer word, say)
                free.Remove(det);
                if (!AddMark(group, hit, det)) return false;
            }
            // Places that could not be judged: pair them with the detections left, in order.
            var left = dets.Where(free.Contains).ToList();
            for (int i = 0; i < unplaced.Count && i < left.Count; i++)
                if (!AddMark(group, unplaced[i], left[i])) return false;
            return true;
        }

        /// <summary>Where a range Word found is in the scanned text, judged by the text around it.</summary>
        private (int Start, int End)? PlaceOf(object hit, string value)
        {
            try
            {
                return Detection.SelectionLocator.Locate(_fullText, new List<string> { value }, TextBefore(hit, 120), TextAfter(hit, 120), _hidden)[0];
            }
            catch (Exception) { return null; }   // placed by order instead
        }

        private bool AddMark(int group, object target, Det det)
        {
            if (_marks.Count >= MaxMarks) return false;
            _marks.Add(new Mark { Group = group, Target = target, Det = det, Value = det.Value.Trim() });
            return true;
        }

        /// <summary>Excel: one mark per cell that holds detections (all of them; colouring is done a run of cells at a time).</summary>
        private void LocateExcel()
        {
            dynamic book = ActiveFile();
            var sheets = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var byCell = new Dictionary<string, Mark>(StringComparer.OrdinalIgnoreCase);
            var byGroup = _dets.Where(d => d.Sheet != null).ToLookup(d => d.Group);
            foreach (var g in _groups)   // rows at the top of the list first, in case of the cap
                foreach (var d in byGroup[g.Id])
                {
                    string key = d.Sheet + "!" + d.Row + "," + d.Col;
                    Mark mark;
                    if (byCell.TryGetValue(key, out mark)) { mark.Dets.Add(d); continue; }
                    if (_marks.Count >= MaxExcelMarks) continue;
                    object sheet;
                    if (!sheets.TryGetValue(d.Sheet, out sheet))
                    {
                        try { sheet = book.Worksheets.Item(d.Sheet); } catch (COMException) { sheet = null; }
                        sheets[d.Sheet] = sheet;
                    }
                    if (sheet == null) continue;
                    mark = new Mark
                    {
                        Group = d.Group, Det = d, Dets = new List<Det> { d }, Sheet = sheet, SheetName = d.Sheet,
                        Row = d.Row, Col = d.Col, Value = d.Value.Trim(),
                    };
                    byCell[key] = mark;
                    _marks.Add(mark);
                }
        }

        /// <summary>Excel: marks in runs down one column of one sheet (next rows) that share a key.</summary>
        private static List<List<Mark>> Runs(IEnumerable<Mark> marks, Func<Mark, string> key)
        {
            var runs = new List<List<Mark>>();
            List<Mark> run = null;
            Mark last = null;
            string lastKey = null;
            foreach (var m in marks.OrderBy(x => x.SheetName, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Col).ThenBy(x => x.Row))
            {
                string k = key(m);
                if (run != null && m.Col == last.Col && m.Row == last.Row + 1 && k == lastKey &&
                    string.Equals(m.SheetName, last.SheetName, StringComparison.OrdinalIgnoreCase))
                    run.Add(m);
                else
                {
                    run = new List<Mark> { m };
                    runs.Add(run);
                }
                last = m;
                lastKey = k;
            }
            return runs;
        }

        private static object RangeOf(List<Mark> run)
        {
            dynamic ws = run[0].Sheet;
            var first = run[0];
            var last = run[run.Count - 1];
            if (run.Count == 1) return ws.Cells.Item(first.Row, first.Col);
            return ws.Range(ws.Cells.Item(first.Row, first.Col), ws.Cells.Item(last.Row, last.Col));
        }

        private static bool IsValue(object v) { return v != null && !(v is DBNull); }

        /// <summary>Excel: remember each cell's fill (a whole run at once when it is the same throughout).</summary>
        private static void ExcelRemember(List<Mark> marks)
        {
            foreach (var run in Runs(marks, m => ""))
            {
                dynamic interior = ((dynamic)RangeOf(run)).Interior;
                object pattern = interior.Pattern, colour = interior.Color;
                if (IsValue(pattern) && IsValue(colour))
                {
                    foreach (var m in run) { m.OldPattern = Convert.ToInt32(pattern); m.OldColor = colour; }
                    continue;
                }
                foreach (var m in run)   // fills differ: cell by cell
                {
                    dynamic cell = ((dynamic)m.Sheet).Cells.Item(m.Row, m.Col);
                    m.OldPattern = (int)cell.Interior.Pattern;
                    m.OldColor = cell.Interior.Color;
                }
            }
        }

        /// <summary>Excel: colour cells, a run at a time.</summary>
        private static void ExcelPaint(List<Mark> marks, Func<Mark, int> colour)
        {
            foreach (var run in Runs(marks, m => colour(m).ToString()))
                try { ((dynamic)RangeOf(run)).Interior.Color = colour(run[0]); }
                catch (COMException) { /* the sheet was deleted */ }
        }

        /// <summary>Excel: put each cell's fill back, a run at a time.</summary>
        private static void ExcelRestore(List<Mark> marks)
        {
            foreach (var run in Runs(marks, m => m.OldPattern == XlNone ? "none" : m.OldPattern + ":" + Convert.ToString(m.OldColor)))
                try
                {
                    dynamic interior = ((dynamic)RangeOf(run)).Interior;
                    if (run[0].OldPattern == XlNone) interior.Pattern = XlNone;
                    else interior.Color = run[0].OldColor;
                }
                catch (COMException) { /* the sheet was deleted or the workbook closed */ }
        }

        /// <summary>Colour every match: yellow for groups that will be masked, grey for kept ones.</summary>
        public void ShowHighlights()
        {
            if (_marks.Count == 0 || _marksShown) return;
            Batch(delegate
            {
                if (IsExcel()) ExcelRemember(_marks);
                else
                    foreach (var m in _marks)
                    {
                        dynamic t = m.Target;
                        m.OldWordColor = (int)t.HighlightColorIndex;
                    }
                _marksShown = true;
                Recolor();
            });
        }

        /// <summary>Yellow where the masked copy will mask, grey where it will not.</summary>
        private void Recolor()
        {
            if (!_marksShown) return;
            var masked = MaskedPlaces();
            Batch(delegate
            {
                if (IsExcel())
                {
                    // A cell is yellow when anything in it will be masked.
                    ExcelPaint(_marks, m => m.Dets.Any(masked.Contains) ? ExcelMasked : ExcelKept);
                    return;
                }
                foreach (var m in _marks)
                {
                    bool on = m.Det != null && masked.Contains(m.Det);
                    dynamic t = m.Target;
                    try { t.HighlightColorIndex = on ? WordMasked : WordKept; }
                    catch (COMException) { /* the range was deleted */ }
                }
            });
        }

        /// <summary>Put every highlighted range or cell back the way it was.</summary>
        public void ClearHighlights()
        {
            ClearPreview();
            if (!_marksShown) return;
            try
            {
                Batch(delegate
                {
                    if (IsExcel()) { ExcelRestore(_marks); return; }
                    foreach (var m in _marks)
                    {
                        dynamic t = m.Target;
                        try { t.HighlightColorIndex = m.OldWordColor == 9999999 ? WordNone : m.OldWordColor; }
                        catch (COMException) { /* the range was deleted or the document closed */ }
                    }
                });
            }
            catch (COMException) { /* document already closed */ }
            _marksShown = false;
        }

        /// <summary>
        /// Run document changes with screen updating off and leave the "saved" state as it was, so
        /// highlighting never makes Word or Excel ask to save the original.
        /// </summary>
        private void Batch(Action action)
        {
            dynamic app = _app;
            dynamic file = ActiveFile();
            bool saved = file != null && (bool)file.Saved;
            app.ScreenUpdating = false;
            try { action(); }
            finally
            {
                app.ScreenUpdating = true;
                if (file != null && saved) file.Saved = true;
            }
        }

        /// <summary>Clicking a row selects the group's next match in the document.</summary>
        private void JumpTo(Group g)
        {
            var marks = _marks.Where(x => x.Dets != null ? x.Dets.Any(d => d.Group == g.Id) : x.Group == g.Id)
                              .OrderBy(x => x.Det == null ? 0 : x.Det.Start).ToList();
            if (marks.Count == 0) { _status.Text = "No match for this group could be located in the open document."; return; }
            var m = marks[g.Next % marks.Count];
            g.Next++;
            try
            {
                if (m.Sheet != null) { dynamic ws = m.Sheet; ws.Activate(); }
                dynamic t = m.Target ?? ((dynamic)m.Sheet).Cells.Item(m.Row, m.Col);
                t.Select();
                _status.Text = g.Type + ": match " + ((g.Next - 1) % marks.Count + 1) + " of " + marks.Count + ". Click again for the next one.";
            }
            catch (COMException ex) { _status.Text = ex.Message; }
        }

        // =========================================================================================
        // Edit masks: what the user selected
        // =========================================================================================

        private static Button EditButton(string text, string tip, bool primary)
        {
            var b = new Button
            {
                Text = text, Width = 120, Height = 28, FlatStyle = FlatStyle.Flat,
                BackColor = primary ? Accent : Color.White, ForeColor = primary ? Color.White : Color.FromArgb(28, 35, 33),
            };
            b.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(185, 191, 184);
            new ToolTip().SetToolTip(b, tip);
            return b;
        }

        private void ToggleEdit()
        {
            bool open = !_editPanel.Visible;
            _editPanel.Visible = open;
            _edit.Text = open ? "Done editing" : "Edit masks";
            if (!open) ClearPreview();
            _status.Text = open
                ? "Select a value, text, a table, rows, columns or cells, then choose Mask it, Don't mask it or Mask all like it."
                : _status.Text;
        }

        /// <summary>
        /// Run <paramref name="then"/> with what is selected. Excel: the selected cells. Word: the
        /// selected table cells, or the selected text paragraph by paragraph. A Ctrl+click selection
        /// in Word has several pieces, but Word's object model only reports the last one, so the
        /// pieces are read through UI Automation on a helper thread. Word answers UI Automation on
        /// its own thread, so this method returns at once and a timer continues when the answer is
        /// in (blocking here would deadlock Word). If UI Automation fails or takes over 4 seconds,
        /// the ordinary selection is used.
        /// </summary>
        private void WithSelection(Action<Picked> then)
        {
            if (_path == null) { _status.Text = "Scan the document first."; return; }
            if (IsExcel()) { Deliver(Safely(PickExcel), then); return; }

            // Cells, rows or columns of a table: read cell by cell from Word itself.
            var cells = Safely(PickWordCells);
            if (cells != null) { Deliver(cells, then); return; }

            IntPtr hwnd;
            try { dynamic app = _app; hwnd = new IntPtr((int)app.ActiveWindow.Hwnd); }
            catch (Exception) { Deliver(Safely(PickWordText), then); return; }

            var parts = new List<string[]>();   // each piece: its text, the text before it, the text after it
            bool done = false, failed = false;
            var worker = new System.Threading.Thread(() =>
            {
                try
                {
                    // Word's window handle may be the document pane itself or the frame around it.
                    var isDoc = new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty,
                                                                                System.Windows.Automation.ControlType.Document);
                    var root = System.Windows.Automation.AutomationElement.FromHandle(hwnd);
                    var doc = root.Current.ControlType == System.Windows.Automation.ControlType.Document
                        ? root
                        : root.FindFirst(System.Windows.Automation.TreeScope.Descendants, isDoc);
                    if (doc == null)
                    {
                        var top = root;
                        var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
                        for (var up = walker.GetParent(top); up != null && up != System.Windows.Automation.AutomationElement.RootElement; up = walker.GetParent(up))
                            top = up;
                        doc = top.FindFirst(System.Windows.Automation.TreeScope.Descendants, isDoc);
                    }
                    object pattern;
                    if (doc != null && doc.TryGetCurrentPattern(System.Windows.Automation.TextPattern.Pattern, out pattern))
                        foreach (var range in ((System.Windows.Automation.TextPattern)pattern).GetSelection())
                        {
                            string text = range.GetText(-1);
                            if (string.IsNullOrWhiteSpace(text)) continue;
                            string before = "", after = "";
                            try
                            {
                                var b = range.Clone();
                                b.MoveEndpointByRange(System.Windows.Automation.Text.TextPatternRangeEndpoint.End, range,
                                                      System.Windows.Automation.Text.TextPatternRangeEndpoint.Start);
                                b.MoveEndpointByUnit(System.Windows.Automation.Text.TextPatternRangeEndpoint.Start,
                                                     System.Windows.Automation.Text.TextUnit.Character, -200);
                                before = b.GetText(-1);
                                var a = range.Clone();
                                a.MoveEndpointByRange(System.Windows.Automation.Text.TextPatternRangeEndpoint.Start, range,
                                                      System.Windows.Automation.Text.TextPatternRangeEndpoint.End);
                                a.MoveEndpointByUnit(System.Windows.Automation.Text.TextPatternRangeEndpoint.End,
                                                     System.Windows.Automation.Text.TextUnit.Character, 200);
                                after = a.GetText(-1);
                            }
                            catch (Exception) { /* no context: the best match is taken */ }
                            lock (parts) parts.Add(new[] { text, before ?? "", after ?? "" });
                        }
                }
                catch (Exception) { failed = true; }
                finally { done = true; }
            });
            worker.SetApartmentState(System.Threading.ApartmentState.MTA);
            worker.IsBackground = true;

            _status.Text = "Reading your selection...";
            Cursor = Cursors.WaitCursor;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var timer = new Timer { Interval = 40 };
            timer.Tick += delegate
            {
                if (!done && clock.ElapsedMilliseconds < 4000) return;
                timer.Stop();
                timer.Dispose();
                Cursor = Cursors.Default;
                List<string[]> got;
                lock (parts) got = done && !failed ? new List<string[]>(parts) : new List<string[]>();
                // Several pieces that are not one stretch of text: a Ctrl+click selection.
                Deliver(Safely(() => got.Count > 1 && !OneStretch(got) ? PickParts(got) : PickWordText()), then);
            };
            worker.Start();
            timer.Start();
        }

        private Picked Safely(Func<Picked> pick)
        {
            try { return pick(); }
            catch (COMException ex) { _status.Text = ex.Message; return null; }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                _status.Text = "Select text or cells in the document (not a picture or chart).";
                return null;
            }
        }

        private void Deliver(Picked picked, Action<Picked> then)
        {
            Cursor = Cursors.Default;
            if (picked == null) return;   // the reason is in the status line
            if (picked.Pieces().Count == 0)
            {
                _status.Text = picked.Labels > 0
                    ? "Only column labels are selected. Select the values too, or a single label cell to mask it."
                    : "Select a value, text, table cells or cells (not empty ones) in the document first.";
                return;
            }
            then(picked);
        }

        private static readonly char[] LineBreaks = { '\r', '\n', '\v', '\a', '\f', (char)0x2028, (char)0x2029 };

        /// <summary>A piece per line of the text (a paragraph or a cell), skipping lines without letters or digits.</summary>
        private static void AddLines(Stretch stretch, string text, object range)
        {
            foreach (string line in (text ?? "").Split(LineBreaks))
                if (line.Any(char.IsLetterOrDigit)) stretch.Pieces.Add(new Piece { Text = line, Range = range });
        }

        private static string TextBefore(object range, int chars)
        {
            try { dynamic r = ((dynamic)range).Duplicate; r.Collapse(1); r.MoveStart(1, -chars); return Convert.ToString((object)r.Text) ?? ""; }
            catch (COMException) { return ""; }
        }

        private static string TextAfter(object range, int chars)
        {
            try { dynamic r = ((dynamic)range).Duplicate; r.Collapse(0); r.MoveEnd(1, chars); return Convert.ToString((object)r.Text) ?? ""; }
            catch (COMException) { return ""; }
        }

        /// <summary>Word: the selected text, a piece per line of each paragraph or cell it covers.</summary>
        private Picked PickWordText()
        {
            dynamic app = _app;
            dynamic sel = app.Selection;
            var picked = new Picked();
            if (sel == null || (int)sel.Type < 2) return picked;   // only a cursor
            dynamic range = sel.Range;
            int start = range.Start, end = range.End;
            if (end <= start) return picked;

            var stretch = new Stretch { Before = TextBefore((object)range, 200), After = TextAfter((object)range, 200) };
            int paragraphs = 0;
            foreach (dynamic paragraph in range.Paragraphs)
            {
                if (++paragraphs > MaxPieces) { picked.Cut = true; break; }
                dynamic part = paragraph.Range.Duplicate;
                if ((int)part.Start < start) part.Start = start;
                if ((int)part.End > end) part.End = end;
                AddLines(stretch, Convert.ToString((object)part.Text), (object)part);
            }
            picked.Stretches.Add(stretch);
            picked.Many = stretch.Pieces.Count > 1 || stretch.Pieces.Any(p => p.Text.Trim().Length > ShortValue);
            return picked;
        }

        /// <summary>Word: several cells of one table (cells, rows or a column), a piece per line of
        /// each cell. Null when the selection is not several cells of one table.</summary>
        private Picked PickWordCells()
        {
            dynamic app = _app;
            dynamic sel = app.Selection;
            if (sel == null || (int)sel.Type < 2 || !(bool)sel.Information[12]) return null;   // wdWithInTable
            dynamic cells = sel.Cells;
            if ((int)cells.Count < 2) return null;
            dynamic table = sel.Tables.Item(1);
            dynamic range = sel.Range;
            if ((int)range.Start < (int)table.Range.Start || (int)range.End > (int)table.Range.End) return null;   // runs on past the table

            var picked = new Picked { Many = true };
            var stretch = new Stretch();
            object first = null, last = null;
            int n = 0;
            foreach (dynamic cell in cells)
            {
                if (++n > MaxPieces) { picked.Cut = true; break; }
                dynamic r = cell.Range.Duplicate;
                r.MoveEnd(1, -1);   // leave out the end-of-cell mark
                AddLines(stretch, Convert.ToString((object)r.Text), (object)r);
                if (first == null) first = r;
                last = r;
            }
            if (first != null) stretch.Before = TextBefore(first, 200);
            if (last != null) stretch.After = TextAfter(last, 200);
            picked.Stretches.Add(stretch);
            return picked;
        }

        /// <summary>Word Ctrl+click selection, read through UI Automation: each piece with the text around it.</summary>
        private Picked PickParts(List<string[]> parts)
        {
            var picked = new Picked();
            foreach (var part in parts)
            {
                var stretch = new Stretch { Before = part[1], After = part[2] };
                AddLines(stretch, part[0], null);
                if (stretch.Pieces.Count == 0) continue;
                picked.Stretches.Add(stretch);
                if (stretch.Pieces.Count > 1 || stretch.Pieces.Any(p => p.Text.Trim().Length > ShortValue)) picked.Many = true;
            }
            return picked;
        }

        /// <summary>True when every piece UI Automation reported lies in Word's own selection
        /// (one stretch of text, not a Ctrl+click selection).</summary>
        private bool OneStretch(List<string[]> parts)
        {
            dynamic app = _app;
            string selected = Norm(Convert.ToString((object)app.Selection.Text));
            return parts.All(p => selected.Contains(Norm(p[0])));
        }

        /// <summary>
        /// Excel: the selected cells in use, placed by address. When two or more cells of a column
        /// are selected, the column's label cell (first row, text without digits, nothing found in
        /// it) is left out and names the values instead; likewise for rows when the labels run down
        /// the first column.
        /// </summary>
        private Picked PickExcel()
        {
            dynamic app = _app;
            dynamic ws = app.ActiveSheet;
            string name = Convert.ToString((object)ws.Name);
            var sheet = SheetFor(name);
            if (sheet == null) { _status.Text = "This sheet is not in the saved file. Save the workbook and scan again."; return null; }
            var picked = new Picked();
            // A whole column or row selects a million cells: keep to the part in use.
            dynamic area = app.Intersect(app.Selection, ws.UsedRange);
            if (area == null) return picked;

            var cells = new List<long>();
            var seen = new HashSet<long>();
            long looked = 0;
            foreach (dynamic part in area.Areas)
            {
                int r0 = part.Row, c0 = part.Column, rows = part.Rows.Count, cols = part.Columns.Count;
                for (int r = r0; r < r0 + rows && looked < MaxLooked; r++)
                    for (int c = c0; c < c0 + cols && looked < MaxLooked; c++, looked++)
                    {
                        long key = SheetCells.Key(r, c);
                        if (sheet.Cells.ContainsKey(key) && seen.Add(key)) cells.Add(key);
                    }
            }
            picked.Cut = looked >= MaxLooked;
            picked.Many = cells.Count > 1;

            // Labels: the sheet's header row (a banner or title above it skipped) names each column;
            // in a label | value sheet the first column names each row. A label cell, or a title
            // above it, is left out when values under (or beside) it are selected too.
            var found = Join(_dets);
            var labels = new Dictionary<long, string>();
            var columnsWithValues = new HashSet<int>();
            var rowsWithValues = new HashSet<int>();
            foreach (long key in cells)
            {
                int row = (int)(key >> 20), col = (int)(key & 0xFFFFF);
                if (sheet.HeaderRow > 0 && row > sheet.HeaderRow) columnsWithValues.Add(col);
                if (sheet.LabelValue && col > sheet.FirstCol) rowsWithValues.Add(row);
            }
            var stretch = new Stretch();
            foreach (long key in cells)
            {
                int row = (int)(key >> 20), col = (int)(key & 0xFFFFF);
                string label = null;
                bool labelCell = false;
                if (sheet.HeaderRow > 0)
                {
                    if (row <= sheet.HeaderRow) labelCell = columnsWithValues.Contains(col);
                    else label = LabelAt(sheet, sheet.HeaderRow, col, labels, found);
                }
                else if (sheet.LabelValue)
                {
                    if (col == sheet.FirstCol) labelCell = rowsWithValues.Contains(row);
                    else label = LabelAt(sheet, row, sheet.FirstCol, labels, found);
                }
                if (labelCell) { picked.Labels++; continue; }
                var span = sheet.Cells[key];
                stretch.Pieces.Add(new Piece
                {
                    Sheet = name, Row = row, Col = col, Start = span[0], End = span[1],
                    Text = _fullText.Substring(span[0], span[1] - span[0]),
                    Type = label == null ? null : TypeOfLabel(label),
                });
            }
            picked.Stretches.Add(stretch);
            return picked;
        }

        private SheetCells SheetFor(string name)
        {
            SheetCells sheet;
            if (_sheets.TryGetValue(name, out sheet)) return sheet;
            // A CSV file open in Excel is one table under another name.
            return _sheets.Count == 1 && _ext != ".xlsx" ? _sheets.Values.First() : null;
        }

        /// <summary>The text of a label cell, when it reads like a label: letters, not a number, nothing found in it.</summary>
        private string LabelAt(SheetCells sheet, int row, int col, Dictionary<long, string> cache, List<Det> found)
        {
            long key = SheetCells.Key(row, col);
            string label;
            if (cache.TryGetValue(key, out label)) return label;
            label = null;
            int[] span;
            double number;
            if (sheet.Cells.TryGetValue(key, out span))
            {
                string text = Clean(_fullText.Substring(span[0], span[1] - span[0]));
                if (text.Length > 0 && text.Length <= 60 && text.Any(char.IsLetter) && !Touches(found, span[0], span[1]) &&
                    !double.TryParse(text, System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowThousands,
                                     System.Globalization.CultureInfo.InvariantCulture, out number))
                    label = text;
            }
            cache[key] = label;
            return label;
        }

        /// <summary>"Date of Birth" -> DATE_OF_BIRTH, named the way the scan names whole columns.</summary>
        private static string TypeOfLabel(string label)
        {
            return Detection.TableAnalyzer.TypeFromHeader(label) ?? "TEXT";
        }

        /// <summary>The cell holding an offset of the scanned text (Excel), for a detection found by text.</summary>
        private void PlaceCell(Det d)
        {
            foreach (var sheet in _sheets.Values)
            {
                int lo = 0, hi = sheet.ByOffset.Count - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) / 2;
                    var u = sheet.ByOffset[mid];
                    if (u[1] < d.Start) lo = mid + 1;
                    else if (u[0] > d.Start) hi = mid - 1;
                    else { d.Sheet = sheet.Name; d.Row = u[2]; d.Col = u[3]; return; }
                }
            }
        }

        /// <summary>Find where each piece is in the scanned text (Excel cells are placed already).
        /// Spans grow to whole words and take in a hyperlink's hidden address right before them.</summary>
        private void Locate(Picked picked)
        {
            foreach (var stretch in picked.Stretches)
            {
                if (stretch.Pieces.All(p => p.Start >= 0)) continue;
                var spans = Detection.SelectionLocator.Locate(_fullText, stretch.Pieces.Select(p => p.Text).ToList(),
                                                              stretch.Before, stretch.After, _hidden);
                for (int i = 0; i < spans.Count; i++)
                {
                    if (!spans[i].HasValue) continue;
                    var words = Detection.SelectionLocator.ExpandToWords(_fullText, spans[i].Value.Start, spans[i].Value.End);
                    stretch.Pieces[i].Start = CodeBefore(words.Start);
                    stretch.Pieces[i].End = words.End;
                }
            }
        }

        /// <summary>Move a start back over field codes (a hyperlink's address) right before it, so
        /// masking a link's text masks its address too.</summary>
        private int CodeBefore(int start)
        {
            for (int i = _hidden.Count - 1; i >= 0; i--)
            {
                var h = _hidden[i];
                if (h.End > start) continue;
                string gap = _fullText.Substring(h.End, start - h.End);
                if (gap.IndexOf('\n') >= 0 || gap.Trim().Length > 0) break;
                start = h.Start;
            }
            return start;
        }

        private static string Norm(string text) =>
            new string((text ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        private static bool ContainsWord(string haystack, string needle) =>
            System.Text.RegularExpressions.Regex.IsMatch(haystack,
                @"(?<![\p{L}\d])" + System.Text.RegularExpressions.Regex.Escape(needle) + @"(?![\p{L}\d])",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static string Clean(string text) =>
            System.Text.RegularExpressions.Regex.Replace((text ?? "").Replace("\a", " ").Replace("\v", " "), @"\s+", " ").Trim();

        private static string TypeOf(string value) =>
            value.IndexOf(' ') >= 0 ? "TEXT" : Detection.PatternGroups.ShapeKey(value) == "*" ? "TERM" : "ID";

        // =========================================================================================
        // Edit masks: Mask it / Don't mask it
        // =========================================================================================

        /// <summary>
        /// "Mask it". A single value (a word, a name, an ID, a short phrase) is masked everywhere it
        /// appears, as a new ticked row. A larger selection (paragraphs, a table, rows, columns,
        /// several cells) is masked where it is: each paragraph line or cell becomes one masked
        /// item, so the masked copy keeps the layout. Items already masked inside it are folded in.
        /// </summary>
        private void MaskSelection() { WithSelection(MaskPicked); }

        private void MaskPicked(Picked picked)
        {
            Run("Masking your selection...", delegate
            {
                ClearPreview();
                Locate(picked);
                var pieces = picked.Pieces();
                var placed = pieces.Where(p => p.Start >= 0 && p.End > p.Start).ToList();
                int missed = pieces.Count - placed.Count;
                if (placed.Count == 0) { _status.Text = NotInFile; return; }

                bool excel = IsExcel();
                var spans = new List<Det>();
                foreach (var p in placed)
                {
                    string value = _fullText.Substring(p.Start, p.End - p.Start);
                    spans.Add(new Det
                    {
                        Start = p.Start, End = p.End, Value = value,
                        Type = p.Type ?? (picked.Many ? "TEXT" : TypeOf(value.Trim())),
                        Sheet = p.Sheet, Row = p.Row, Col = p.Col, WordRange = picked.Many ? p.Range : null,
                    });
                }

                // A value is masked everywhere it appears, like the scan's own rows.
                var values = picked.Many
                    ? new List<string>()
                    : spans.Select(d => d.Value.Trim()).Where(v => v.Length <= ShortValue && Norm(v).Length >= 2)
                           .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (string v in values)
                    foreach (var m in Detection.PatternGroups.FindSimilar(_fullText, v, false, literal: true))
                    {
                        var d = new Det { Start = m.Start, End = m.End, Value = _fullText.Substring(m.Start, m.End - m.Start), Type = TypeOf(v) };
                        if (excel) PlaceCell(d);
                        spans.Add(d);
                    }
                spans = spans.GroupBy(d => d.Start + ":" + d.End).Select(g => g.First()).OrderBy(d => d.Start).ToList();

                // Nothing the selection covers stays kept (and for a value, nowhere).
                var cover = Join(spans);
                int unkept = 0;
                foreach (var d in _kept.ToList())
                    if (Inside(cover, d.Start, d.End) || values.Contains(d.Value.Trim(), StringComparer.OrdinalIgnoreCase))
                    {
                        _kept.Remove(d);
                        unkept++;
                    }

                // Places masked as a whole already need no new item.
                var masked = MaskedSpans();
                var fresh = spans.Where(d => !Inside(masked, d.Start, d.End)).ToList();
                if (fresh.Count == 0)
                {
                    Recolor();
                    UpdateCount();
                    _status.Text = (unkept > 0 ? "Your selection will be masked again. " : "Your selection is masked already. ") + _status.Text;
                    return;
                }

                var types = fresh.Select(d => d.Type).Distinct().ToList();
                string example = Clean(fresh[0].Value);
                string label = picked.Many && types.Count == 1 && types[0] != "TEXT" ? LabelText(picked) : "";
                AddGroup(fresh, types.Count == 1 ? types[0] : "TEXT", example, label);
                string note = (picked.Labels > 0 ? " Left " + picked.Labels + " label cell(s) as they are." : "") +
                              (missed > 0 ? " " + missed + " piece(s) were not found in the saved file (save and scan again if you changed it)." : "") +
                              (picked.Cut ? " Only the first part of a very large selection was read." : "");
                _status.Text = (picked.Many
                                   ? "Masked " + fresh.Count + " piece(s) of your selection, as a new row at the top."
                                   : "Masking \"" + Short(example, 24) + "\" in " + fresh.Count + " place(s), as a new row at the top.") +
                               note + " " + _status.Text;
            });
        }

        /// <summary>The label shared by the selected Excel cells, if they have one.</summary>
        private string LabelText(Picked picked)
        {
            var first = picked.Pieces().FirstOrDefault(p => p.Sheet != null);
            if (first == null) return "";
            var sheet = SheetFor(first.Sheet);
            if (sheet == null) return "";
            var cache = new Dictionary<long, string>();
            string label = sheet.HeaderRow > 0 ? LabelAt(sheet, sheet.HeaderRow, first.Col, cache, Join(_dets))
                         : sheet.LabelValue ? LabelAt(sheet, first.Row, sheet.FirstCol, cache, Join(_dets))
                         : null;
            return label ?? "";
        }

        /// <summary>Add places to mask as a new ticked row at the top of the list, and highlight them.</summary>
        private void AddGroup(List<Det> dets, string type, string example, string context)
        {
            ClearPreview();
            ClearHighlights();
            var group = new Group
            {
                Id = _groups.Count == 0 ? 0 : _groups.Max(g => g.Id) + 1,
                Type = type, Shape = "*", Example = example, Count = dets.Count,
                Context = context ?? "", IsHeader = !string.IsNullOrEmpty(context), Mask = true, Manual = true,
            };
            foreach (var d in dets) d.Group = group.Id;
            _dets.AddRange(dets);
            _groups.Insert(0, group);
            FillList();
            LocateMatches();
            if (_highlight.Checked) ShowHighlights();
            UpdateCount();
        }

        /// <summary>
        /// "Don't mask it": unmask everything the selection touches (an item only partly selected is
        /// kept whole). A single value is kept everywhere it appears; a larger selection (paragraphs,
        /// a table, rows, columns, several cells) only where it is.
        /// </summary>
        private void KeepSelection() { WithSelection(KeepPicked); }

        private void KeepPicked(Picked picked)
        {
            Run("Finding the masked items in your selection...", delegate
            {
                Locate(picked);
                var pieces = picked.Pieces();
                var areas = Join(pieces.Where(p => p.Start >= 0).Select(p => new Det { Start = p.Start, End = p.End }));
                var hit = new HashSet<Det>(_dets.Where(d => Touches(areas, d.Start, d.End)));

                // Pieces that could not be placed: the items they contain, by text (whole words only).
                foreach (var p in pieces.Where(p => p.Start < 0))
                {
                    string text = Clean(p.Text);
                    foreach (var d in _dets)
                    {
                        string v = d.Value.Trim();
                        if ((v.Length >= 2 && ContainsWord(text, v)) || (text.Length >= 3 && ContainsWord(v, text))) hit.Add(d);
                    }
                }

                // A value is kept everywhere it appears.
                if (!picked.Many)
                {
                    var values = new HashSet<string>(hit.Select(d => d.Value.Trim()), StringComparer.OrdinalIgnoreCase);
                    foreach (var d in _dets.Where(d => values.Contains(d.Value.Trim()))) hit.Add(d);
                }

                var was = MaskedPlaces();
                int unmasked = Join(hit.Where(d => was.Contains(d))).Count;
                foreach (var d in hit) _kept.Add(d);
                Recolor();
                UpdateCount();
                if (unmasked == 0)
                {
                    _status.Text = areas.Count == 0 && hit.Count == 0
                        ? NotInFile
                        : "Nothing in the selection is masked. To keep a whole row, untick it in the list.";
                    return;
                }
                _status.Text = "Unmasked " + unmasked + " item(s)" + (picked.Many ? " in your selection" : " (everywhere they appear)") +
                               ", shown grey. Select and press Mask it to undo. " + _status.Text;
            });
        }

        // =========================================================================================
        // Mask all like it: preview every value written like the selection, add them as a row
        // =========================================================================================

        private void FindSimilar() { WithSelection(picked => FindSimilarTo(SampleOf(picked))); }

        /// <summary>The value to look for: the first selected piece (in Excel, the cell as shown).</summary>
        private string SampleOf(Picked picked)
        {
            var first = picked.Pieces().FirstOrDefault();
            if (first == null) return "";
            if (IsExcel())
                try { dynamic app = _app; return Clean(Convert.ToString((object)app.ActiveSheet.Cells.Item(first.Row, first.Col).Text)); }
                catch (COMException) { }
            return Clean(first.Text);
        }

        private void FindSimilarTo(string sample)
        {
            if (sample.Length == 0) { _status.Text = "Select a value in the document first (in Excel, click its cell)."; return; }
            if (sample.Length > 200) { _status.Text = "Select a single value, not a whole passage."; return; }

            Run("Looking for values like " + Short(sample, 30) + "...", delegate
            {
                ClearPreview();
                var result = EngineClient.Call("review_similar", new Dictionary<string, object>
                {
                    { "path", _path }, { "sample", sample }, { "close", _close.Checked },
                });
                LoadPreview(result, sample);
                if (_previewDets.Count == 0)
                {
                    _status.Text = "No other values like \"" + Short(sample, 30) + "\" that are not already masked.";
                    return;
                }

                LocatePreview();
                var examples = _previewDets.Select(d => d.Value.Trim()).Distinct().Take(4).ToList();
                _previewText.Text = "Found " + _previewDets.Count + " more value(s) shaped like " + _previewShape +
                                    " (blue in the document), e.g. " + string.Join(", ", examples.Select(e => Short(e, 18))) +
                                    (_preview.Count > 0 ? "" : ". Not found on screen, but they will be masked.");
                ShowPreviewBar(true);
                _status.Text = "Check the blue matches, then press Add to mask or Cancel.";
            });
        }

        /// <summary>Read the engine's matches into the preview, leaving out values already masked.</summary>
        private void LoadPreview(Dictionary<string, object> result, string sample)
        {
            _previewSample = sample;
            _previewType = Convert.ToString(result["type"]);
            _previewShape = Convert.ToString(result["shape"]);

            var masked = MaskedSpans();
            _previewDets = ((object[])result["matches"]).Cast<Dictionary<string, object>>().Select(m =>
            {
                var det = new Det
                {
                    Start = Convert.ToInt32(m["start"]), End = Convert.ToInt32(m["end"]),
                    Value = Convert.ToString(m["value"]), Type = _previewType, Group = -1,
                };
                object cell;
                if (m.TryGetValue("cell", out cell) && cell is object[] c && c.Length == 3)
                {
                    det.Sheet = Convert.ToString(c[0]); det.Row = Convert.ToInt32(c[1]); det.Col = Convert.ToInt32(c[2]);
                }
                return det;
            }).Where(d => !Touches(masked, d.Start, d.End)).ToList();
        }

        /// <summary>Colour the preview matches blue, remembering what each looked like before.</summary>
        private void LocatePreview()
        {
            _preview.Clear();
            Batch(delegate
            {
                bool excel = IsExcel();
                if (excel)
                {
                    dynamic book = ActiveFile();
                    var sheets = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var d in _previewDets.Where(x => x.Sheet != null).Take(MaxExcelMarks))
                    {
                        if (!seen.Add(d.Sheet + "!" + d.Row + "," + d.Col)) continue;
                        object ws;
                        if (!sheets.TryGetValue(d.Sheet, out ws))
                        {
                            try { ws = book.Worksheets.Item(d.Sheet); } catch (COMException) { ws = null; }
                            sheets[d.Sheet] = ws;
                        }
                        if (ws == null) continue;
                        _preview.Add(new Mark { Group = -1, Det = d, Dets = new List<Det> { d }, Sheet = ws, SheetName = d.Sheet, Row = d.Row, Col = d.Col });
                    }
                    ExcelRemember(_preview);
                    ExcelPaint(_preview, m => ExcelPreview);
                }
                else
                {
                    dynamic doc = ActiveFile();
                    foreach (string value in _previewDets.Select(d => d.Value.Trim()).Where(v => v.Length > 0 && v.Length < 250).Distinct().Take(MaxValuesPerGroup * 4))
                    {
                        dynamic range = doc.Content;
                        dynamic find = range.Find;
                        find.ClearFormatting();
                        find.Text = value.Replace("^", "^^");
                        find.MatchCase = true;
                        find.MatchWildcards = false;
                        find.Forward = true;
                        find.Wrap = 0;
                        int guard = 0;
                        while ((bool)find.Execute() && guard++ < 500 && _preview.Count < MaxMarks)
                        {
                            var m = new Mark { Group = -1, Target = range.Duplicate, OldWordColor = (int)range.HighlightColorIndex };
                            range.HighlightColorIndex = WordPreview;
                            _preview.Add(m);
                            range.Collapse(0);
                        }
                    }
                }
            });
        }

        private void ShowPreviewBar(bool show)
        {
            _previewBar.Visible = show;
            _editPanel.Height = Px(EditHeight) + (show ? _previewBar.Height : 0);
        }

        /// <summary>Remove the blue preview, putting back whatever colour was there before.</summary>
        private void ClearPreview()
        {
            ShowPreviewBar(false);
            if (_preview.Count == 0) return;
            try
            {
                Batch(delegate
                {
                    if (IsExcel()) { ExcelRestore(_preview); return; }
                    // Reverse order: a range found twice gets its first-seen colour back last.
                    for (int i = _preview.Count - 1; i >= 0; i--)
                    {
                        var m = _preview[i];
                        dynamic t = m.Target;
                        try { t.HighlightColorIndex = m.OldWordColor == 9999999 ? WordNone : m.OldWordColor; }
                        catch (COMException) { }
                    }
                });
            }
            catch (COMException) { }
            _preview.Clear();
        }

        /// <summary>Turn the previewed values into a new ticked group (masked like any other row).</summary>
        private void AddPreview()
        {
            if (_previewDets.Count == 0) return;
            var dets = _previewDets;
            _previewDets = new List<Det>();
            var cover = Join(dets);
            foreach (var d in _kept.Where(k => Inside(cover, k.Start, k.End)).ToList()) _kept.Remove(d);
            AddGroup(dets, _previewType, _previewSample, "");
            _groups[0].Shape = _previewShape == _previewSample ? "*" : _previewShape;
            FillList();
            _status.Text = "Masking " + dets.Count + " more value(s) (" + Short(_previewSample, 24) + "), added as a new row at the top. " + _status.Text;
        }

        // =========================================================================================
        // Masked copy + learning
        // =========================================================================================

        private void CreateMaskedCopy()
        {
            if (_path == null) return;
            Run("Creating masked copy...", delegate
            {
                ClearHighlights();
                var spans = MaskedSpans()
                    .Select(d => (object)new Dictionary<string, object> { { "start", d.Start }, { "end", d.End }, { "type", d.Type } })
                    .ToList();

                string output = Path.Combine(Path.GetDirectoryName(_path),
                                             Path.GetFileNameWithoutExtension(_path) + ".masked" + Path.GetExtension(_path));
                var result = EngineClient.Call("review_apply", new Dictionary<string, object>
                {
                    { "path", _path }, { "spans", spans }, { "mask_style", "token" }, { "output_path", output },
                });

                // Teach the engine: each group's decision with its format and context (no values).
                var feedback = _groups.Select(g => (object)new Dictionary<string, object>
                {
                    { "type", g.Type }, { "shape", g.Shape }, { "context", g.Context }, { "is_header", g.IsHeader },
                    { "mask", g.Mask }, { "count", g.Count },
                }).ToList();
                // And the manual edits by place: what was masked by hand, and what was kept by hand.
                // The engine reads where each one is (column header or label) and its format.
                var manual = new HashSet<int>(_groups.Where(g => g.Manual && g.Mask).Select(g => g.Id));
                var edits = _dets.Where(d => manual.Contains(d.Group) && !_kept.Contains(d))
                                 .Select(d => (object)new Dictionary<string, object> { { "start", d.Start }, { "end", d.End }, { "mask", true } })
                                 .Concat(_kept.Select(d => (object)new Dictionary<string, object> { { "start", d.Start }, { "end", d.End }, { "mask", false } }))
                                 .ToList();
                bool remembered = false;
                try
                {
                    EngineClient.Call("review_feedback", new Dictionary<string, object>
                    {
                        { "ext", _ext }, { "groups", feedback }, { "path", _path }, { "edits", edits },
                    });
                    remembered = !EngineClient.UsingFallback;
                }
                catch (InvalidOperationException) { /* learning is optional */ }

                dynamic app = _app;
                if (IsExcel()) app.Workbooks.Open(output); else app.Documents.Open(output);

                _status.Text = Convert.ToString(result["masked"]) + " item(s) masked. Opened " + Path.GetFileName(output) +
                               (remembered ? ". Your choices were remembered for next time." : ".");
            });
        }

        /// <summary>
        /// Put the original values back into this document (a masked copy, or a model's edit of
        /// one): a restored copy "name.restored.docx/.xlsx" is written next to it and opened. The
        /// engine finds the session from the copy itself or from its placeholders.
        /// </summary>
        private void RestoreOriginals()
        {
            Run("Restoring original values...", delegate
            {
                dynamic file = ActiveFile();
                if (file == null) { _status.Text = "Open the masked document first."; return; }
                if (string.IsNullOrEmpty((string)file.Path)) { _status.Text = "Save the document first. Restoring reads the saved file."; return; }
                if (!(bool)file.Saved)
                {
                    var answer = MessageBox.Show("This document has unsaved changes. Save it now so they are restored too?",
                                                 "Cloakwing", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (answer == DialogResult.Cancel) { _status.Text = "Restore cancelled."; return; }
                    if (answer == DialogResult.Yes) file.Save();
                }

                string path = (string)file.FullName;
                var result = EngineClient.Call("rehydrate_file", new Dictionary<string, object> { { "path", path } });
                int restored = Convert.ToInt32(result["restored"]);
                int unknown = Convert.ToInt32(result["unknown"]);
                string output = result.TryGetValue("output_path", out object o) ? o as string : null;
                if (restored == 0 || output == null)
                {
                    _status.Text = unknown > 0
                        ? unknown + " placeholder(s) found, but no masking session on this computer knows them."
                        : "No placeholders from a masking session were found in this document.";
                    return;
                }

                dynamic app = _app;
                if (IsExcel()) app.Workbooks.Open(output); else app.Documents.Open(output);
                _status.Text = restored + " value(s) restored. Opened " + Path.GetFileName(output) +
                               " (it holds the original values: keep it on this computer)." +
                               (unknown > 0 ? " " + unknown + " placeholder(s) were not from this session." : "");
            });
        }

        /// <summary>Run an engine action with a wait cursor and turn failures into a readable message.</summary>
        private void Run(string busyText, Action action)
        {
            _status.Text = busyText;
            Cursor = Cursors.WaitCursor;
            Refresh();
            try { action(); }
            catch (Exception ex)
            {
                if (ex is InvalidOperationException && ex.Message.Contains("free tokens on this computer"))
                {
                    // The free allowance is used: the copy was not made. Say so and offer the plan.
                    _status.Text = "Cloakwing's 1,000,000 free tokens are used. Scanning, editing and restoring still work.";
                    var answer = MessageBox.Show(
                        "You've used Cloakwing's 1,000,000 free tokens on this computer, so the masked copy was not created.\n\n" +
                        "Unlimited masking is $5 a month. Your licence key arrives by email; paste it in the Cloakwing app " +
                        "(Policy & audit tab, Plan).\n\nOpen the plan page now?",
                        "Cloakwing", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                    if (answer == DialogResult.Yes)
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://api.pantelis.us/cw/") { UseShellExecute = true }); }
                        catch (System.ComponentModel.Win32Exception) { }
                    }
                }
                else if (ex is InvalidOperationException || ex is COMException) _status.Text = ex.Message;
                else if (ex is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) _status.Text = "Word or Excel did not accept that: " + ex.Message;
                else if (ex is IOException || ex is TimeoutException)
                    _status.Text = "The Cloakwing engine is not running. Open the Cloakwing app once, then try again.";
                else throw;
            }
            finally { Cursor = Cursors.Default; _badge.Visible = EngineClient.UsingFallback; }
        }
    }
}
