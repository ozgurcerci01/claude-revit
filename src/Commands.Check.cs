using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>
    /// check_model: bütün modeli tarar, YALNIZ OKUR (Transaction açmaz). Dört kural:
    ///  clash  = iç içe giren elemanlar (gerçek katı geometriyle, litre olarak)
    ///  gap    = yarım kalmış duvar: ucu, üstü ya da altı ile komşusu arasında küçük boşluk
    ///  cover  = duvarın içinden giden çelik, görünen yüze çok yakın (sıva/kaplama kapatamaz)
    ///  change = kabul edilen taramadan (baseline) bu yana değişen elemanlar
    /// Neyin neyle karşılaştırılacağı aile adlarına değil sınıflara bağlıdır (CheckReport.cs); sınıflar ayar dosyasıyla değiştirilir.
    /// </summary>
    internal static partial class Commands
    {
        private static object CheckModel(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string settingsFile = Str(args, "settings") ?? Path.Combine(Log.Folder, "check_model.json");
            if (Str(args, "settings") != null && !File.Exists(settingsFile)) throw new ArgumentException("Ayar dosyası yok: " + settingsFile);
            var set = CheckSettings.Load(settingsFile);

            // Model başına klasör: dosya adıyla ("modelKey" ile "farklı kaydet"ten sonra da aynı klasör kullanılabilir)
            string key = Str(args, "modelKey") ?? (doc.PathName is { Length: > 0 } p ? Path.GetFileNameWithoutExtension(p) : doc.Title);
            key = string.Join("_", key.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
            if (key == "") throw new ArgumentException("modelKey boş olamaz.");
            string dir = Path.Combine(Log.Folder, "check_model", key);
            string fLast = Path.Combine(dir, "last.json"), fBase = Path.Combine(dir, "baseline.json"), fIgnore = Path.Combine(dir, "ignore.json"), fReport = Path.Combine(dir, "report.json");

            string action = (Str(args, "action") ?? "scan").ToLowerInvariant();
            switch (action)
            {
                case "scan": break;
                case "classes": return CheckClasses(doc, set, settingsFile);
                case "accept":
                {
                    var last = CheckReport.Read<CheckScan>(fLast) ?? throw new InvalidOperationException("Kabul edilecek tam tarama yok: önce bütün kurallarla action:'scan' çalıştır.");
                    if (File.Exists(fBase)) File.Copy(fBase, Path.Combine(dir, "baseline_prev.json"), true);
                    File.Copy(fLast, fBase, true);
                    return new { accepted = last.Date, elements = last.Snaps.Count, findings = last.Findings.Count, note = "Bu tarama artık bilinen hâl; sonraki taramalar buna göre değişenleri yazar." };
                }
                case "ignore":
                {
                    string reason = Str(args, "reason") ?? throw new ArgumentException("'reason' gerekli (neden sorun değil).");
                    int no = (int)Num(args, "no", 0);
                    var g = (CheckReport.Read<List<CheckGroup>>(fReport) ?? throw new InvalidOperationException("Önce action:'scan' çalıştır.")).FirstOrDefault(x => x.No == no) ?? throw new ArgumentException("Son raporda bu numara yok: " + no);
                    var list = CheckReport.Read<List<CheckIgnore>>(fIgnore) ?? new List<CheckIgnore>();
                    list.AddRange(g.Items.Select(i => new CheckIgnore { Key = i.Key(), What = g.What + ": " + g.A + " / " + g.B, Reason = reason, Date = DateTime.Now.ToString("yyyy-MM-dd") }));
                    CheckReport.Write(fIgnore, list);
                    return new { ignored = g.Items.Count, total = list.Count, file = fIgnore };
                }
                default: throw new ArgumentException("action: scan | classes | accept | ignore");
            }

            var rules = new HashSet<string>(StrList(args, "rules").Select(r => r.ToLowerInvariant()));
            if (rules.Any(r => r != "clash" && r != "gap" && r != "cover" && r != "change")) throw new ArgumentException("rules: clash, gap, cover, change");
            bool On(string r) => rules.Count == 0 || rules.Contains(r);
            int maxRows = (int)Num(args, "maxRows", 40);

            var c = new ModelChecker(doc, set, Num(args, "maxSeconds", 100));
            c.ReadAll();
            if (On("clash")) c.Clashes();
            if (On("cover")) c.SteelCover();
            if (On("gap")) c.Gaps();

            var scan = new CheckScan { Date = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), Snaps = c.Snaps, Findings = c.Findings };
            bool full = On("clash") && On("cover") && On("gap");
            var baseline = CheckReport.Read<CheckScan>(fBase);
            var ignore = new HashSet<string>((CheckReport.Read<List<CheckIgnore>>(fIgnore) ?? new List<CheckIgnore>()).Select(x => x.Key));
            var groups = CheckReport.Group(c.Findings, baseline, ignore, set, out int ignored);
            CheckReport.Write(fReport, groups);
            // Eksik tarama "bilinen hâl" yapılamasın; eskisi de kalmasın ki accept fark ettirmeden eski taramayı kabul etmesin
            bool canAccept = full && c.Unfinished == 0;
            if (canAccept) CheckReport.Write(fLast, scan); else if (File.Exists(fLast)) File.Delete(fLast);

            object changes = null;
            if (On("change") && baseline != null)
            {
                var expected = new HashSet<long>(LongList(args, "expectedIds"));
                var rows = CheckReport.Diff(baseline.Snaps, c.Snaps).GroupBy(d => (Expected: expected.Contains(d.Id), d.What, d.Cat, d.Type))
                    .Select(g => new { unexpected = !g.Key.Expected, what = g.Key.What, category = g.Key.Cat, type = g.Key.Type, count = g.Count(), example = g.ElementAt(g.Count() / 2).Detail, ids = g.Take(8).Select(x => x.Id).ToList() })
                    .OrderByDescending(x => x.unexpected).ThenByDescending(x => x.count).ToList();
                changes = new { since = baseline.Date, unexpected = rows.Where(r => r.unexpected).Sum(r => r.count), expected = rows.Where(r => !r.unexpected).Sum(r => r.count), rows = rows.Take(maxRows).ToList() };
            }

            var show = groups.Where(g => g.Severity != "minor" || g.New > 0 || Bool(args, "minor", false)).ToList();
            return new
            {
                elements = c.Snaps.Count, pairsChecked = c.Pairs, wallsChecked = c.Walls, seconds = Math.Round(c.Seconds, 1),
                unfinished = c.Unfinished, geometryErrors = c.Errors, canAccept,
                baseline = baseline?.Date ?? "yok: sonucu inceledikten sonra action:'accept' ile kaydet, sonraki taramalar değişenleri yazar",
                changes,
                findings = new
                {
                    rows = show.Count, minorHidden = groups.Count - show.Count, ignored,
                    list = show.Take(maxRows).Select(g => new
                    {
                        no = g.No, severity = g.Severity, isNew = g.New > 0 ? g.New : (int?)null, what = g.What, count = g.Count, a = g.A, b = g.B,
                        mm = g.Mm[0] == g.Mm[1] ? new[] { g.Mm[0] } : g.Mm, litres = g.Items[0].Rule == "clash" ? g.Lt : (double?)null,
                        ids = g.Items.Take(4).Select(i => new[] { i.A, i.B }).ToList(), boxMm = g.Items[0].Box
                    }).ToList()
                },
                report = fReport,
                note = c.Unfinished > 0 ? "Süre yetmedi, tarama EKSİK: maxSeconds'u artır (120 sn aşılırsa sonuç job_status ile alınır)." : "Göstermek için: create_3d_view minMm/maxMm = boxMm + pay, highlightIds = ids."
            };
        }

        /// <summary>action:'classes': hangi tip hangi sınıfa düşüyor. Yeni modelde önce buna bakıp ayar dosyasını düzeltmek için.</summary>
        private static object CheckClasses(Document doc, CheckSettings set, string settingsFile)
        {
            var items = new FilteredElementCollector(doc).WhereElementIsNotElementType().Where(ModelChecker.IsCandidate)
                .Select(e => (cls: ModelChecker.ClassOf(e, set), cat: e.Category.Name, type: ModelChecker.TypeText(e))).ToList();
            object Rows(IEnumerable<(string cls, string cat, string type)> l, int n) => l.GroupBy(x => x.cat + ": " + x.type).OrderByDescending(g => g.Count()).Take(n).Select(g => g.Count() + " × " + g.Key).ToList();
            return new
            {
                settingsFile, exists = File.Exists(settingsFile), classNames = CheckSettings.ClassNames,
                classes = items.Where(x => x.cls != "none").GroupBy(x => x.cls).OrderBy(g => Array.IndexOf(CheckSettings.ClassNames, g.Key)).Select(g => new { name = g.Key, count = g.Count(), types = Rows(g, 25) }).ToList(),
                notChecked = Rows(items.Where(x => x.cls == "none"), 25),
                example = "{ \"classes\": [ { \"class\": \"concrete\", \"categories\": [\"Walls\"], \"name\": \"shear|core\" }, { \"class\": \"none\", \"name\": \"^Temp\" } ], \"pairs\": { \"furniture|furniture\": 0 }, \"steelCoverMm\": 50 }"
            };
        }

        /// <summary>check_model'in geometri kısmı. Kutular mm: [x0,y0,z0,x1,y1,z1].</summary>
        private sealed class ModelChecker
        {
            private const double F = 304.8, Litre = 28.316846592;
            private const double Tol = 3;        // mm: bu kadar değme/ölçü payı çakışma sayılmaz
            private const int Cell = 2000;       // mm: komşu arama ızgarası

            private sealed class Item { public Element E; public string Cls, Type; public List<(Solid S, double[] K)> Solids; public double[] K; public long Root; }

            private readonly Document _doc; private readonly CheckSettings _set; private readonly double _max; private readonly Stopwatch _sw = Stopwatch.StartNew();
            private readonly List<Item> _items = new List<Item>();
            private readonly Dictionary<(int, int, int), List<int>> _grid = new Dictionary<(int, int, int), List<int>>();
            private readonly List<int> _huge = new List<int>();   // ızgaraya sığmayacak kadar büyükler: her aramada bakılır

            public List<CheckSnap> Snaps { get; } = new List<CheckSnap>();
            public List<CheckFinding> Findings { get; } = new List<CheckFinding>();
            public int Pairs { get; private set; }
            public int Walls { get; private set; }
            public int Errors { get; private set; }
            public int Unfinished { get; private set; }
            public double Seconds => _sw.Elapsed.TotalSeconds;

            public ModelChecker(Document doc, CheckSettings set, double maxSeconds) { _doc = doc; _set = set; _max = maxSeconds; }

            // ---------------------------------------------------------------- sınıflama

            public static bool IsCandidate(Element e)
            {
                if (e?.Category == null || e.Category.CategoryType != CategoryType.Model || e.ViewSpecific || e is RevitLinkInstance || e is ImportInstance) return false;
                var b = e.Category.BuiltInCategory;
                return b != BuiltInCategory.OST_Rooms && b != BuiltInCategory.OST_Areas && b != BuiltInCategory.OST_MEPSpaces;
            }

            public static string TypeText(Element e) => e is FamilyInstance fi && fi.Symbol != null && fi.Symbol.FamilyName != e.Name ? fi.Symbol.FamilyName + " " + e.Name : e.Name;

            private static string CommentOf(Element e) => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "";

            public static string ClassOf(Element e, CheckSettings set)
            {
                if (e is Wall sw && sw.IsStackedWall) return "none";                      // parçaları ayrı duvar olarak zaten taranıyor
                if (e.DesignOption != null && !e.DesignOption.IsPrimary) return "none";   // seçilmemiş tasarım seçeneği
                if (e.HasPhases() && e.DemolishedPhaseId != ElementId.InvalidElementId) return "none";   // yıkılacak
                var f = new CheckFacts { Category = CheckRule.Bare(e.Category.BuiltInCategory.ToString()), Name = TypeText(e) };
                if (e is Wall w)
                {
                    f.Curtain = w.WallType.Kind == WallKind.Curtain;
                    if (!f.Curtain) f.ThicknessMm = w.Width * F;
                    var m = w.Document.GetElement(w.WallType.get_Parameter(BuiltInParameter.STRUCTURAL_MATERIAL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId) as Material;
                    f.Concrete = w.StructuralUsage != StructuralWallUsage.NonBearing && m != null && CheckSettings.IsConcreteText(m.MaterialClass + " " + m.Name);
                }
                else if (e is Floor fl)
                {
                    f.Concrete = fl.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL)?.AsInteger() == 1;
                    f.ThicknessMm = fl.get_Parameter(BuiltInParameter.FLOOR_ATTR_THICKNESS_PARAM)?.AsDouble() * F;
                }
                else if (e is FamilyInstance fi) f.Concrete = fi.StructuralMaterialType == StructuralMaterialType.Concrete || fi.StructuralMaterialType == StructuralMaterialType.PrecastConcrete;
                return set.Classify(f);
            }

            // ---------------------------------------------------------------- okuma

            private static double[] Empty() => new[] { 1e9, 1e9, 1e9, -1e9, -1e9, -1e9 };
            private static void Grow(double[] k, XYZ p)
            {
                k[0] = Math.Min(k[0], p.X * F); k[1] = Math.Min(k[1], p.Y * F); k[2] = Math.Min(k[2], p.Z * F);
                k[3] = Math.Max(k[3], p.X * F); k[4] = Math.Max(k[4], p.Y * F); k[5] = Math.Max(k[5], p.Z * F);
            }
            private static void GrowSolid(double[] k, Solid s) { foreach (Edge ed in s.Edges) foreach (var p in ed.Tessellate()) Grow(k, p); }
            private static double[] Round(double[] k) => k.Select(v => Math.Round(v)).ToArray();

            private static void Collect(GeometryElement ge, List<Solid> into)
            {
                foreach (var o in ge)
                {
                    if (o is GeometryInstance gi) Collect(gi.GetInstanceGeometry(), into);
                    else if (o is Solid s && s.Volume > 1e-7) into.Add(s);
                }
            }

            public void ReadAll()
            {
                var opt = new Options();
                foreach (var e in new FilteredElementCollector(_doc).WhereElementIsNotElementType())
                {
                    if (!IsCandidate(e)) continue;
                    var all = new List<Solid>();
                    try { var ge = e.get_Geometry(opt); if (ge == null) continue; Collect(ge, all); } catch { Errors++; continue; }
                    if (all.Count == 0) continue;
                    var it = new Item { E = e, Type = TypeText(e), Solids = new List<(Solid, double[])>(), K = Empty() };
                    double lt = 0; int faces = 0; double l0 = 1e9, l1 = -1e9;
                    foreach (var s in all)
                    {
                        var k = Empty(); GrowSolid(k, s);
                        // görünmez ışık kaynağı gövde değildir: yalnız "change" kuralı görür
                        if ((_doc.GetElement(s.GraphicsStyleId) as GraphicsStyle)?.GraphicsStyleCategory?.BuiltInCategory == BuiltInCategory.OST_LightingFixtureSource)
                        { l0 = Math.Min(l0, k[2]); l1 = Math.Max(l1, k[5]); continue; }
                        it.Solids.Add((s, k)); lt += s.Volume * Litre; faces += s.Faces.Size;
                        for (int i = 0; i < 3; i++) { it.K[i] = Math.Min(it.K[i], k[i]); it.K[i + 3] = Math.Max(it.K[i + 3], k[i + 3]); }
                    }
                    bool body = it.Solids.Count > 0, light = l1 > l0;
                    Snaps.Add(new CheckSnap
                    {
                        Id = e.Id.Value, Cat = e.Category.Name, Type = it.Type, Box = body ? Round(it.K) : new double[6], Lt = Math.Round(lt, 1), Faces = faces,
                        Light = light && body ? new[] { Math.Round(l0 - it.K[2]), Math.Round(l1 - it.K[2]) } : Array.Empty<double>(), Comment = CommentOf(e)
                    });
                    if (!body) continue;
                    it.Cls = ClassOf(e, _set); if (it.Cls == "none") continue;
                    var root = e; while (root is FamilyInstance fi && fi.SuperComponent != null) root = fi.SuperComponent;   // iç içe aile: parçaları birbirine çarptırma
                    it.Root = root.Id.Value;
                    _items.Add(it); AddToGrid(_items.Count - 1, it.K);
                }
            }

            private static int G(double v) => (int)Math.Floor(v / Cell);

            private void AddToGrid(int i, double[] k)
            {
                double n = (G(k[3]) - G(k[0]) + 1.0) * (G(k[4]) - G(k[1]) + 1.0) * (G(k[5]) - G(k[2]) + 1.0);
                if (n > 20000) { _huge.Add(i); return; }
                for (int a = G(k[0]); a <= G(k[3]); a++) for (int b = G(k[1]); b <= G(k[4]); b++) for (int c = G(k[2]); c <= G(k[5]); c++)
                { if (!_grid.TryGetValue((a, b, c), out var l)) _grid[(a, b, c)] = l = new List<int>(); l.Add(i); }
            }

            private IEnumerable<int> Near(double[] k)
            {
                double n = (G(k[3]) - G(k[0]) + 1.0) * (G(k[4]) - G(k[1]) + 1.0) * (G(k[5]) - G(k[2]) + 1.0);
                if (n > 20000) return Enumerable.Range(0, _items.Count);
                var set = new HashSet<int>(_huge);
                for (int a = G(k[0]); a <= G(k[3]); a++) for (int b = G(k[1]); b <= G(k[4]); b++) for (int c = G(k[2]); c <= G(k[5]); c++)
                    if (_grid.TryGetValue((a, b, c), out var l)) set.UnionWith(l);
                return set;
            }

            private static bool Overlap(double[] a, double[] b, double p) =>
                a[0] < b[3] - p && b[0] < a[3] - p && a[1] < b[4] - p && b[1] < a[4] - p && a[2] < b[5] - p && b[2] < a[5] - p;

            /// <summary>Ortak hacim (litre); box verilirse ortak parçanın kutusu ona işlenir.</summary>
            private double Common(Item a, Item b, double[] box)
            {
                double v = 0;
                foreach (var (p, pk) in a.Solids) foreach (var (q, qk) in b.Solids)
                {
                    if (!Overlap(pk, qk, Tol)) continue;
                    try
                    {
                        var r = BooleanOperationsUtils.ExecuteBooleanOperation(p, q, BooleanOperationsType.Intersect);
                        if (r == null || r.Volume < 1e-7) continue;
                        v += r.Volume * Litre; if (box != null) GrowSolid(box, r);
                    }
                    catch { Errors++; }
                }
                return v;
            }

            // ---------------------------------------------------------------- clash

            public void Clashes()
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (Seconds > _max * 0.85) { Unfinished += _items.Count - i; return; }
                    var a = _items[i];
                    foreach (int j in Near(a.K))
                    {
                        if (j == i) continue; var b = _items[j];
                        if (!_set.Pairs.TryGetValue(a.Cls + "|" + b.Cls, out double min) || (a.Cls == b.Cls && j < i) || a.Root == b.Root || !Overlap(a.K, b.K, Tol)) continue;
                        if ((a.E as FamilyInstance)?.Host?.Id == b.E.Id || (b.E as FamilyInstance)?.Host?.Id == a.E.Id) continue;   // kapı kendi duvarında
                        Pairs++;
                        var k = Empty(); double lt = Common(a, b, k); if (lt < min) continue;
                        Findings.Add(new CheckFinding
                        {
                            Rule = "clash", Kind = a.Cls + "|" + b.Cls, A = a.E.Id.Value, B = b.E.Id.Value, AType = a.Type, BType = b.Type,
                            Lt = Math.Round(lt, 1), Mm = Math.Round(Math.Min(k[3] - k[0], Math.Min(k[4] - k[1], k[5] - k[2]))), Box = Round(k), Note = CommentOf(a.E)
                        });
                    }
                }
            }

            // ---------------------------------------------------------------- cover

            /// <summary>p→q doğru parçası bu sınıflardan bir elemana değiyor mu.</summary>
            private bool Hits(XYZ p, XYZ q, params string[] classes)
            {
                var k = Empty(); Grow(k, p); Grow(k, q); for (int i = 0; i < 3; i++) { k[i] -= 1; k[i + 3] += 1; }
                var ln = Line.CreateBound(p, q);
                foreach (int j in Near(k))
                {
                    var b = _items[j]; if (!classes.Contains(b.Cls) || !Overlap(k, b.K, 0)) continue;
                    foreach (var (s, sk) in b.Solids)
                    {
                        if (!Overlap(k, sk, 0)) continue;
                        try { if (s.IntersectWithCurve(ln, new SolidCurveIntersectionOptions()).SegmentCount > 0) return true; } catch { Errors++; }
                    }
                }
                return false;
            }

            /// <summary>
            /// Duvar boyunca giden çeliğin önünde, GÖRÜNEN yüze kadar SteelCoverMm'den az kalmışsa bildirir. Önü başka duvar/kaplama/dış kabukla
            /// kapalı ya da asma tavanın üstünde kalan taraf yazılmaz. Yalnız x ya da y eksenine paralel duvarlara bakar.
            /// </summary>
            public void SteelCover()
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    var a = _items[i]; if (a.Cls != "wall" || !((a.E as Wall)?.Location is LocationCurve lc) || !(lc.Curve is Line line)) continue;
                    if (Seconds > _max) { Unfinished++; continue; }
                    bool alongX = Math.Abs(line.Direction.X) > 0.999; if (!alongX && Math.Abs(line.Direction.Y) < 0.999) continue;
                    int n = alongX ? 1 : 0, u = 1 - n;   // n: duvara dik eksen, u: duvar boyunca
                    foreach (int j in Near(a.K))
                    {
                        var b = _items[j]; if (b.Cls != "steel" || !Overlap(a.K, b.K, Tol)) continue;
                        double u0 = Math.Max(a.K[u], b.K[u]), u1 = Math.Min(a.K[u + 3], b.K[u + 3]);
                        if (u1 - u0 < 300) continue;   // enine geçen değil, duvar boyunca giden çelik
                        double left = b.K[n] - a.K[n], right = a.K[n + 3] - b.K[n + 3];
                        if (left >= _set.SteelCoverMm && right >= _set.SteelCoverMm || Common(a, b, null) < 1) continue;
                        foreach (int side in new[] { -1, 1 })
                        {
                            double cover = side < 0 ? left : right; if (cover >= _set.SteelCoverMm) continue;
                            double face = side < 0 ? a.K[n] : a.K[n + 3], z = Math.Max(a.K[2], b.K[2]) + 60; int visible = 0;
                            foreach (double at in new[] { 0.2, 0.5, 0.8 })
                            {
                                double uu = u0 + (u1 - u0) * at;
                                XYZ N(double m, double zz) => alongX ? new XYZ(uu / F, (face + side * m) / F, zz / F) : new XYZ((face + side * m) / F, uu / F, zz / F);
                                if (Hits(N(4, z), N(250, z), "concrete", "wall", "cladding") || Hits(N(4, z), N(450, z), "envelope")) continue;   // önü kapalı
                                if (Hits(N(150, z), N(150, z - 1500), "ceiling", "concrete")) continue;                                         // asma tavanın üstünde
                                visible++;
                            }
                            if (visible < 2) continue;
                            var k = new double[6]; k[u] = u0; k[u + 3] = u1; k[n] = Math.Min(face, b.K[n]); k[n + 3] = Math.Max(face, b.K[n + 3]); k[2] = b.K[2]; k[5] = Math.Min(a.K[5], b.K[5]);
                            Findings.Add(new CheckFinding
                            {
                                Rule = "cover", Kind = "steel", A = a.E.Id.Value, B = b.E.Id.Value, AType = a.Type, BType = b.Type, Mm = Math.Round(cover), Box = Round(k),
                                Note = (n == 1 ? "y " : "x ") + Math.Round(face) + " yüzü"
                            });
                        }
                    }
                }
            }

            // ---------------------------------------------------------------- gap

            private static readonly string[] GapStops = { "concrete", "wall", "cladding", "steel", "ceiling", "opening" };

            /// <summary>p'den dir yönünde len mm'lik ışın: ilk çarpılan eleman ve uzaklığı (mm).</summary>
            private (double Dist, int Item) Ray(XYZ p, XYZ dir, double len, long self)
            {
                var q = p + dir * (len / F); var k = Empty(); Grow(k, p); Grow(k, q); for (int i = 0; i < 3; i++) { k[i] -= 1; k[i + 3] += 1; }
                double best = 1e9; int who = -1; var ln = Line.CreateBound(p, q); var opt = new SolidCurveIntersectionOptions();
                foreach (int j in Near(k))
                {
                    var b = _items[j]; if (b.E.Id.Value == self || !GapStops.Contains(b.Cls) || !Overlap(k, b.K, 0)) continue;
                    foreach (var (s, sk) in b.Solids)
                    {
                        if (!Overlap(k, sk, 0)) continue;
                        try
                        {
                            var r = s.IntersectWithCurve(ln, opt);
                            for (int m = 0; m < r.SegmentCount; m++)
                            { var c = r.GetCurveSegment(m); double d = Math.Min(c.GetEndPoint(0).DistanceTo(p), c.GetEndPoint(1).DistanceTo(p)) * F; if (d < best) { best = d; who = j; } }
                        }
                        catch { Errors++; }
                    }
                }
                return (best, who);
            }

            /// <summary>
            /// Yarım kalan duvarlar. Duvarın GERÇEK ucundan, üstünden ve altından üçer ışın: GapMinMm–GapMaxMm arasında bir şeye çarpıyorsa arada boşluk kalmıştır.
            /// Tam değen ya da bilerek serbest duran duvar yazılmaz.
            /// </summary>
            public void Gaps()
            {
                double max = _set.GapMaxMm, min = _set.GapMinMm;
                for (int i = 0; i < _items.Count; i++)
                {
                    var a = _items[i]; if (!(a.E is Wall w) || (a.Cls != "wall" && a.Cls != "cladding") || !((w.Location as LocationCurve)?.Curve is Line line)) continue;
                    if (Seconds > _max) { Unfinished++; continue; }
                    // Gövdenin gerçek boyu ve ekseni: birleşimler ucu kısaltır, konum çizgisi eksende olmayabilir
                    XYZ d = line.Direction.Normalize(), o = line.GetEndPoint(0), side = new XYZ(-d.Y, d.X, 0); double t0 = 1e9, t1 = -1e9, y0 = 1e9, y1 = -1e9;
                    foreach (var (s, _) in a.Solids) foreach (Edge ed in s.Edges) foreach (var p in ed.Tessellate())
                    { double t = (p - o).DotProduct(d), y = (p - o).DotProduct(side); t0 = Math.Min(t0, t); t1 = Math.Max(t1, t); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
                    double z0 = a.K[2] / F, z1 = a.K[5] / F, h = z1 - z0; if (h * F < 200 || (t1 - t0) * F < 100) continue;
                    Walls++;
                    var mid = side * ((y0 + y1) / 2); XYZ P(double t, double z) => new XYZ(o.X + d.X * t, o.Y + d.Y * t, z) + mid;

                    foreach (var (note, t, dir) in new[] { ("başı", t0, d.Negate()), ("sonu", t1, d) })
                    {
                        var gaps = new List<double>(); int who = -1;
                        foreach (double at in new[] { 0.15, 0.5, 0.85 })
                        { var (dist, b) = Ray(P(t, z0 + h * at) - dir * (2 / F), dir, max + 2, w.Id.Value); if (dist > max) continue; gaps.Add(dist - 2); who = b; }
                        if (gaps.Count < 2 || gaps.Min() <= min) continue;
                        var k = Empty(); Grow(k, P(t, z0)); Grow(k, P(t, z1) + dir * (gaps.Min() / F));
                        AddGap("end", a, _items[who], gaps.Min(), k, note, false);
                    }

                    foreach (var (kind, z, dir) in new[] { ("top", z1, XYZ.BasisZ), ("bottom", z0, XYZ.BasisZ.Negate()) })
                    {
                        var gaps = new List<double>(); int who = -1;
                        foreach (double at in new[] { 0.1, 0.5, 0.9 })
                        { var (dist, b) = Ray(P(t0 + (t1 - t0) * at, z) - dir * (2 / F), dir, max + 2, w.Id.Value); if (dist > max) continue; gaps.Add(dist - 2); who = b; }
                        if (gaps.Count < 2 || gaps.Min() <= min) continue;
                        double g = gaps.Min(); var c = P((t0 + t1) / 2, 0) * F;
                        bool Over(double[] k, double pad) => c.X > k[0] - pad && c.X < k[3] + pad && c.Y > k[1] - pad && c.Y < k[4] + pad;
                        // boşluğu "filler" sınıfından bir parça (ör. tavan kutusu) kapatıyor
                        if (kind == "top" && _items.Any(x => x.Cls == "filler" && x.K[2] <= a.K[5] + 5 && x.K[5] >= a.K[5] + g - 5 && Over(x.K, 60))) continue;
                        // duvar asma tavanın üstünde bitiyor: boşluk görünmez
                        bool hidden = kind == "top" && _items.Any(x => x.Cls == "ceiling" && x.K[2] < a.K[5] + 1 && x.K[2] > a.K[2] + 1000 && Over(x.K, 200));
                        AddGap(kind, a, _items[who], g, new[] { a.K[0], a.K[1], kind == "top" ? a.K[5] : a.K[2] - g, a.K[3], a.K[4], kind == "top" ? a.K[5] + g : a.K[2] }, null, hidden);
                    }
                }
            }

            private void AddGap(string kind, Item a, Item b, double mm, double[] k, string note, bool hidden) => Findings.Add(new CheckFinding
            { Rule = "gap", Kind = kind, Hidden = hidden, A = a.E.Id.Value, B = b.E.Id.Value, AType = a.Type, BType = b.Type, Mm = Math.Round(mm), Box = Round(k), Note = note });
        }
    }
}
