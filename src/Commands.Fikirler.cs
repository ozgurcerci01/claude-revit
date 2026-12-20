using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ClaudeRevit
{
    /// <summary>
    /// revit-mcp'den uyarlanan araçlar (2 Aralık 2026, notlar/revit-mcp_fikirler.md):
    /// run_code, create_dimensions, material_quantities, color_by_parameter, tag_rooms, tag_walls, filter_elements.
    /// </summary>
    internal static partial class Commands
    {
        // ------------------------------------------------------------------ run_code
        /// <summary>
        /// C# gövdesini derleyip çalıştırır. Değişkenler: doc, uidoc, app, cikti (StringBuilder).
        /// Varsayılan SALT OKUNUR: transaction her zaman geri alınır. write:true ise Commit (Ctrl+Z ile geri alınır).
        /// </summary>
        private static object RunCode(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string code = Str(args, "code") ?? throw new ArgumentException("'code' gerekli (C# metot gövdesi).");
            bool write = Bool(args, "write", false);
            // ownTransaction: betik kendi Transaction/StairsEditScope'unu açar (sarmalayıcı işlem yok; write zorunlu).
            bool own = Bool(args, "ownTransaction", false);
            if (own && !write) throw new ArgumentException("ownTransaction yalnız write:true ile kullanılır.");
            string usings = Str(args, "usings") ?? "";
            if (!code.Contains("return")) code += "\nreturn null;";

            string src = @"using System; using System.Linq; using System.Collections.Generic; using System.Text;
using Autodesk.Revit.DB; using Autodesk.Revit.DB.Architecture; using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.DB.Mechanical; using Autodesk.Revit.DB.Plumbing; using Autodesk.Revit.UI;
" + usings + @"
public static class ClaudeBetik {
  public static object Calistir(Document doc, UIDocument uidoc, UIApplication app, StringBuilder cikti) {
#line 1
" + code + @"
  }
}
// Uyarıları siler, hataları bırakır (scope.Commit(new UyariYut()) / FailureHandlingOptions için).
public class UyariYut : IFailuresPreprocessor {
  public List<string> Uyarilar = new List<string>();
  public FailureProcessingResult PreprocessFailures(FailuresAccessor fa) {
    foreach (var f in fa.GetFailureMessages())
      if (f.GetSeverity() == FailureSeverity.Warning) { Uyarilar.Add(f.GetDescriptionText()); fa.DeleteWarning(f); }
    return FailureProcessingResult.Continue;
  }
}";
            var refs = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .GroupBy(a => a.GetName().Name).Select(g => g.First())
                .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location)).ToList();
            var comp = CSharpCompilation.Create("ClaudeBetik_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(src) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
            using var ms = new MemoryStream();
            var emit = comp.Emit(ms);
            if (!emit.Success)
            {
                var errs = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(10)
                    .Select(d => "satır " + (d.Location.GetMappedLineSpan().StartLinePosition.Line + 1) + ": " + d.GetMessage()).ToList();
                return new { ok = false, derlemeHatalari = errs };
            }
            var asm = Assembly.Load(ms.ToArray());
            var mi = asm.GetType("ClaudeBetik").GetMethod("Calistir");
            var sb = new StringBuilder();
            object result;
            if (own)
            {
                try { result = mi.Invoke(null, new object[] { doc, app.ActiveUIDocument, app, sb }); }
                catch (TargetInvocationException ex)
                {
                    var ie = ex.InnerException ?? ex;
                    return new { ok = false, hata = ie.GetType().Name + ": " + ie.Message, cikti = Cut(sb.ToString()), not = "ownTransaction: betiğin tamamladığı işlemler geri alınmadı." };
                }
                return new { ok = true, yazildi = true, sonuc = SafeJson(result), cikti = Cut(sb.ToString()) };
            }
            using (var t = new Transaction(doc, "Claude: run_code"))
            {
                t.Start();
                try
                {
                    result = mi.Invoke(null, new object[] { doc, app.ActiveUIDocument, app, sb });
                }
                catch (TargetInvocationException ex)
                {
                    t.RollBack();
                    var ie = ex.InnerException ?? ex;
                    return new { ok = false, hata = ie.GetType().Name + ": " + ie.Message, cikti = Cut(sb.ToString()) };
                }
                if (write) t.Commit(); else t.RollBack();
            }
            return new { ok = true, yazildi = write, sonuc = SafeJson(result), cikti = Cut(sb.ToString()) };
        }

        private static string Cut(string s) => s == null ? null : (s.Length > 20000 ? s.Substring(0, 20000) + "\n…(kesildi)" : s);

        private static object SafeJson(object o)
        {
            if (o == null) return null;
            if (o is string || o.GetType().IsPrimitive || o is decimal) return o;
            if (o is ElementId eid) return eid.Value;
            if (o is Element el) return Brief(el.Document, el);
            if (o is System.Collections.IEnumerable en && !(o is System.Collections.IDictionary))
            {
                var list = new List<object>();
                foreach (var x in en) { if (list.Count >= 2000) { list.Add("…(kesildi)"); break; } list.Add(SafeJson(x)); }
                return list;
            }
            try
            {
                var opt = new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.IgnoreCycles, MaxDepth = 8 };
                return JsonDocument.Parse(JsonSerializer.Serialize(o, opt)).RootElement.Clone();
            }
            catch { return o.ToString(); }
        }

        // ------------------------------------------------------------------ create_dimensions
        /// <summary>
        /// ids sırasıyla zincir ölçü. Grid/Level/ReferencePlane doğrudan; duvar yan yüzü (wallFace exterior|interior);
        /// aile örneği (kolon vb.) merkez düzlemi. Çizgi: line [x1,y1,x2,y2] mm verilmezse eleman konumlarından + offsetMm.
        /// Sadece "Claude - " görünüşleri (force:true hariç).
        /// </summary>
        private static object CreateDimensions(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var v = Str(args, "view") != null ? FindView(doc, Str(args, "view")) : doc.ActiveView;
            GuardView(v, args);
            if (v is View3D) throw new ArgumentException("Ölçü 3B görünüşte konmaz; plan/kesit görünüşü ver.");
            var ids = LongList(args, "ids");
            if (ids.Count < 2) throw new ArgumentException("'ids' en az 2 eleman olmalı.");
            var els = ids.Select(i => doc.GetElement(new ElementId(i)) ?? throw new ArgumentException("Eleman yok: " + i)).ToList();
            bool exterior = !Same(Str(args, "wallFace") ?? "exterior", "interior");
            double z = v.GenLevel?.Elevation ?? v.Origin.Z;

            // ölçü yönü: verilen çizgi ya da ilk–son konum
            XYZ p0, p1;
            var line = DoubleList(args, "line");
            if (line.Count == 4) { p0 = new XYZ(FromMm(line[0]), FromMm(line[1]), z); p1 = new XYZ(FromMm(line[2]), FromMm(line[3]), z); }
            else
            {
                var pts = els.Select(e => Loc(e)).ToList();
                if (pts.Any(p => p == null)) throw new ArgumentException("Bir elemanın konumu yok; 'line' ver.");
                p0 = new XYZ(pts[0].X, pts[0].Y, z); p1 = new XYZ(pts[pts.Count - 1].X, pts[pts.Count - 1].Y, z);
                var d0 = (p1 - p0); if (d0.GetLength() < 1e-6) throw new ArgumentException("Elemanlar üst üste; 'line' ver.");
                var perp = new XYZ(-d0.Y, d0.X, 0).Normalize() * FromMm(Num(args, "offsetMm", 1000));
                p0 += perp; p1 += perp;
            }
            var dir = (p1 - p0).Normalize();

            var ra = new ReferenceArray();
            var notes = new List<string>();
            foreach (var e in els)
            {
                Reference r = null;
                if (e is Grid || e is Level || e is ReferencePlane) r = new Reference(e);
                else if (e is Wall w)
                {
                    var faces = HostObjectUtils.GetSideFaces(w, exterior ? ShellLayerType.Exterior : ShellLayerType.Interior);
                    r = faces.FirstOrDefault();
                }
                else if (e is FamilyInstance fi)
                {
                    var bx = fi.GetTransform().BasisX;
                    var kind = Math.Abs(bx.DotProduct(dir)) > 0.7 ? FamilyInstanceReferenceType.CenterLeftRight : FamilyInstanceReferenceType.CenterFrontBack;
                    r = fi.GetReferences(kind).FirstOrDefault();
                }
                if (r == null) { notes.Add(e.Id.Value + ": referans bulunamadı, atlandı"); continue; }
                ra.Append(r);
            }
            if (ra.Size < 2) throw new ArgumentException("Ölçü için en az 2 referans gerekli. " + string.Join("; ", notes));

            Dimension dim;
            using (var t = new Transaction(doc, "Claude: ölçü"))
            {
                t.Start();
                dim = doc.Create.NewDimension(v, Line.CreateBound(p0, p1), ra);
                t.Commit();
            }
            var values = new List<double?>();
            if (dim.NumberOfSegments == 0) values.Add(dim.Value.HasValue ? ToMm(dim.Value.Value) : (double?)null);
            else foreach (DimensionSegment s in dim.Segments) values.Add(s.Value.HasValue ? ToMm(s.Value.Value) : (double?)null);
            return new { id = dim.Id.Value, view = v.Name, valuesMm = values, notes };
        }

        private static XYZ Loc(Element e)
        {
            if (e.Location is LocationPoint lp) return lp.Point;
            if (e.Location is LocationCurve lc) return lc.Curve.Evaluate(0.5, true);
            if (e is Grid g) return g.Curve.Evaluate(0.5, true);
            var bb = e.get_BoundingBox(null);
            return bb == null ? null : (bb.Min + bb.Max) / 2;
        }

        private static void GuardView(View v, JsonElement args)
        {
            if (!v.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && !Bool(args, "force", false))
                throw new ArgumentException("'" + v.Name + "' kullanıcının görünüşü; force:true gerekir.");
        }

        private static List<double> DoubleList(JsonElement a, string key)
        {
            var r = new List<double>();
            if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array)
                foreach (var x in v.EnumerateArray()) if (x.ValueKind == JsonValueKind.Number) r.Add(x.GetDouble());
            return r;
        }

        // ------------------------------------------------------------------ material_quantities
        /// <summary>Malzemeye göre alan (m²) ve hacim (m³). category ve/veya ids, level ile süz.</summary>
        private static object MaterialQuantities(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var ids = LongList(args, "ids");
            string lev = Str(args, "level");
            IEnumerable<Element> els;
            if (ids.Count > 0) els = ids.Select(i => doc.GetElement(new ElementId(i))).Where(e => e != null);
            else
            {
                var cats = StrList(args, "categories");
                if (Str(args, "category") != null) cats.Add(Str(args, "category"));
                if (cats.Count == 0) throw new ArgumentException("'category'/'categories' ya da 'ids' gerekli.");
                var catIds = cats.Select(c => CategoryIdByName(doc, c)).ToList();
                els = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                    .WherePasses(new ElementMulticategoryFilter(catIds));
            }
            if (lev != null) els = els.Where(e => Same(LevelName(doc, e), lev));

            var acc = new Dictionary<string, (double a, double v, int n)>();
            int count = 0;
            foreach (var e in els)
            {
                count++;
                foreach (var mid in e.GetMaterialIds(false))
                {
                    var name = (doc.GetElement(mid) as Material)?.Name ?? "?";
                    string key = (e.Category?.Name ?? "?") + " | " + name;
                    double area = 0, vol = 0;
                    try { area = e.GetMaterialArea(mid, false); vol = e.GetMaterialVolume(mid); } catch { }
                    acc.TryGetValue(key, out var cur);
                    acc[key] = (cur.a + area, cur.v + vol, cur.n + 1);
                }
            }
            var rows = acc.Select(kv => new
            {
                category = kv.Key.Split(" | ")[0],
                material = kv.Key.Split(" | ")[1],
                elements = kv.Value.n,
                areaM2 = ToM2(kv.Value.a),
                volumeM3 = Math.Round(UnitUtils.ConvertFromInternalUnits(kv.Value.v, UnitTypeId.CubicMeters), 3)
            }).OrderBy(r => r.category).ThenByDescending(r => r.volumeM3).ToList();
            return new { elementCount = count, totalVolumeM3 = Math.Round(rows.Sum(r => r.volumeM3), 3), rows };
        }

        // ------------------------------------------------------------------ color_by_parameter
        private static readonly int[][] Palette =
        {
            new[]{31,119,180}, new[]{255,127,14}, new[]{44,160,44}, new[]{214,39,40}, new[]{148,103,189},
            new[]{140,86,75}, new[]{227,119,194}, new[]{127,127,127}, new[]{188,189,34}, new[]{23,190,207},
            new[]{0,0,128}, new[]{128,128,0}, new[]{0,128,128}, new[]{128,0,0}, new[]{255,215,0}
        };

        /// <summary>
        /// Görünüşte category elemanlarını 'parameter' değerine göre renklendirir (tip adı için parameter:"Type").
        /// clear:true geçersiz kılmaları kaldırır. Sadece "Claude - " görünüşleri (force:true hariç).
        /// </summary>
        private static object ColorByParameter(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var v = Str(args, "view") != null ? FindView(doc, Str(args, "view")) : doc.ActiveView;
            GuardView(v, args);
            string cat = Str(args, "category") ?? throw new ArgumentException("'category' gerekli.");
            string pname = Str(args, "parameter") ?? "Type";
            bool clear = Bool(args, "clear", false);
            var els = new FilteredElementCollector(doc, v.Id).OfCategoryId(CategoryIdByName(doc, cat)).WhereElementIsNotElementType().ToList();

            string ValueOf(Element e)
            {
                if (Same(pname, "Type")) { var t = doc.GetElement(e.GetTypeId()) as ElementType; return t == null ? e.Name : t.FamilyName + ": " + t.Name; }
                var p = e.LookupParameter(pname) ?? doc.GetElement(e.GetTypeId())?.LookupParameter(pname);
                return p == null ? "(parametre yok)" : (p.AsValueString() ?? ParamValue(p) ?? "(boş)");
            }

            var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
            var groups = els.GroupBy(ValueOf).OrderByDescending(g => g.Count()).ToList();
            var legend = new List<object>();
            using (var t = new Transaction(doc, clear ? "Claude: renk temizle" : "Claude: parametreye göre renk"))
            {
                t.Start();
                int i = 0;
                foreach (var g in groups)
                {
                    var c = Palette[i++ % Palette.Length];
                    var col = new Color((byte)c[0], (byte)c[1], (byte)c[2]);
                    var ogs = new OverrideGraphicSettings();
                    if (!clear)
                    {
                        ogs.SetProjectionLineColor(col).SetCutLineColor(col);
                        if (solid != null)
                        {
                            ogs.SetSurfaceForegroundPatternId(solid.Id).SetSurfaceForegroundPatternColor(col)
                               .SetCutForegroundPatternId(solid.Id).SetCutForegroundPatternColor(col);
                        }
                    }
                    foreach (var e in g) v.SetElementOverrides(e.Id, ogs);
                    legend.Add(new { value = g.Key, count = g.Count(), rgb = clear ? null : c });
                }
                t.Commit();
            }
            return new { view = v.Name, elements = els.Count, legend };
        }

        // ------------------------------------------------------------------ tag_rooms / tag_walls
        /// <summary>Görünüşteki etiketsiz odalara oda etiketi koyar. Sadece "Claude - " görünüşleri (force:true hariç).</summary>
        private static object TagRooms(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var v = Str(args, "view") != null ? FindView(doc, Str(args, "view")) : doc.ActiveView;
            GuardView(v, args);
            if (!(v is ViewPlan)) throw new ArgumentException("Oda etiketi plan görünüşünde konur.");
            var tagged = new FilteredElementCollector(doc, v.Id).OfCategory(BuiltInCategory.OST_RoomTags).Cast<RoomTag>()
                .Select(rt => rt.TaggedLocalRoomId.Value).ToHashSet();
            var rooms = new FilteredElementCollector(doc, v.Id).OfCategory(BuiltInCategory.OST_Rooms).Cast<Room>()
                .Where(r => r.Area > 0 && r.Location is LocationPoint && !tagged.Contains(r.Id.Value)).ToList();
            var made = new List<long>();
            using (var t = new Transaction(doc, "Claude: oda etiketleri"))
            {
                t.Start();
                foreach (var r in rooms)
                {
                    var p = ((LocationPoint)r.Location).Point;
                    var tag = doc.Create.NewRoomTag(new LinkElementId(r.Id), new UV(p.X, p.Y), v.Id);
                    if (tag != null) made.Add(tag.Id.Value);
                }
                t.Commit();
            }
            return new { view = v.Name, alreadyTagged = tagged.Count, created = made.Count, tagIds = made };
        }

        /// <summary>Görünüşteki etiketsiz duvarlara (kategoriye göre) etiket koyar; projede duvar etiketi ailesi yüklü olmalı.</summary>
        private static object TagWalls(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var v = Str(args, "view") != null ? FindView(doc, Str(args, "view")) : doc.ActiveView;
            GuardView(v, args);
            bool hasTagType = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_WallTags).WhereElementIsElementType().Any();
            if (!hasTagType) throw new InvalidOperationException("Projede duvar etiketi (Wall Tag) ailesi yüklü değil.");
            var tagged = new FilteredElementCollector(doc, v.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>()
                .SelectMany(tg => tg.GetTaggedLocalElementIds()).Select(i => i.Value).ToHashSet();
            var walls = new FilteredElementCollector(doc, v.Id).OfClass(typeof(Wall)).Cast<Wall>()
                .Where(w => !tagged.Contains(w.Id.Value) && w.Location is LocationCurve).ToList();
            var lev = StrList(args, "typeAny");
            if (lev.Count > 0) walls = walls.Where(w => lev.Any(s => w.Name.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            var made = new List<long>(); var fail = 0;
            using (var t = new Transaction(doc, "Claude: duvar etiketleri"))
            {
                t.Start();
                foreach (var w in walls)
                {
                    try
                    {
                        var mid = ((LocationCurve)w.Location).Curve.Evaluate(0.5, true);
                        var tg = IndependentTag.Create(doc, v.Id, new Reference(w), Bool(args, "leader", false),
                            TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, mid);
                        made.Add(tg.Id.Value);
                    }
                    catch { fail++; }
                }
                t.Commit();
            }
            return new { view = v.Name, alreadyTagged = tagged.Count, created = made.Count, failed = fail };
        }

        // ------------------------------------------------------------------ filter_elements
        /// <summary>
        /// category (+level) + where:[{param, op(=,!=,>,<,>=,<=,contains,empty,notempty), value}] + box {min:[x,y,z], max:[x,y,z]} mm.
        /// Sayısal karşılaştırma mm/m² cinsinden (AsValueString değil, iç birimden çevrilir). show: döndürülecek parametre adları.
        /// </summary>
        private static object FilterElements(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string cat = Str(args, "category") ?? throw new ArgumentException("'category' gerekli.");
            string lev = Str(args, "level");
            int limit = (int)Num(args, "limit", 200);
            IEnumerable<Element> els = new FilteredElementCollector(doc).OfCategoryId(CategoryIdByName(doc, cat)).WhereElementIsNotElementType();

            if (args.TryGetProperty("box", out var box) && box.ValueKind == JsonValueKind.Object)
            {
                var mn = DoubleList(box, "min"); var mx = DoubleList(box, "max");
                if (mn.Count == 3 && mx.Count == 3)
                {
                    var ol = new Outline(new XYZ(FromMm(mn[0]), FromMm(mn[1]), FromMm(mn[2])), new XYZ(FromMm(mx[0]), FromMm(mx[1]), FromMm(mx[2])));
                    els = ((FilteredElementCollector)els).WherePasses(new BoundingBoxIntersectsFilter(ol));
                }
            }
            if (lev != null) els = els.Where(e => Same(LevelName(doc, e), lev));

            var conds = new List<(string p, string op, string val)>();
            if (args.TryGetProperty("where", out var w) && w.ValueKind == JsonValueKind.Array)
                foreach (var c in w.EnumerateArray())
                    conds.Add((Str(c, "param"), (Str(c, "op") ?? "=").ToLowerInvariant(), Str(c, "value")));

            Parameter P(Element e, string n) => e.LookupParameter(n) ?? doc.GetElement(e.GetTypeId())?.LookupParameter(n);
            double? NumVal(Parameter p)
            {
                if (p == null || !p.HasValue) return null;
                if (p.StorageType == StorageType.Integer) return p.AsInteger();
                if (p.StorageType != StorageType.Double) return null;
                var spec = p.Definition.GetDataType();
                if (spec == SpecTypeId.Length) return ToMm(p.AsDouble());
                if (spec == SpecTypeId.Area) return ToM2(p.AsDouble());
                if (spec == SpecTypeId.Volume) return Math.Round(UnitUtils.ConvertFromInternalUnits(p.AsDouble(), UnitTypeId.CubicMeters), 3);
                return p.AsDouble();
            }
            string TxtVal(Parameter p) => p == null ? null : (p.StorageType == StorageType.String ? p.AsString() : (p.AsValueString() ?? ParamValue(p)));
            bool Ok(Element e)
            {
                foreach (var (pn, op, val) in conds)
                {
                    var p = Same(pn, "Type") ? null : P(e, pn);
                    string s = Same(pn, "Type") ? (doc.GetElement(e.GetTypeId())?.Name ?? e.Name) : TxtVal(p);
                    if (op == "empty") { if (!string.IsNullOrEmpty(s)) return false; continue; }
                    if (op == "notempty") { if (string.IsNullOrEmpty(s)) return false; continue; }
                    if (op == "contains") { if (s == null || val == null || s.IndexOf(val, StringComparison.OrdinalIgnoreCase) < 0) return false; continue; }
                    var nv = Same(pn, "Type") ? null : NumVal(p);
                    if (nv.HasValue && double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
                    {
                        bool r = op switch { "=" => Math.Abs(nv.Value - d) < 0.5, "!=" => Math.Abs(nv.Value - d) >= 0.5, ">" => nv > d, "<" => nv < d, ">=" => nv >= d, "<=" => nv <= d, _ => false };
                        if (!r) return false;
                    }
                    else
                    {
                        bool eq = Same(s, val);
                        if ((op == "=" && !eq) || (op == "!=" && eq) || (op != "=" && op != "!=")) return false;
                    }
                }
                return true;
            }

            var show = StrList(args, "show");
            var hits = els.Where(Ok).ToList();
            var list = hits.Take(limit).Select(e => new
            {
                brief = Brief(doc, e),
                values = show.Count == 0 ? null : show.ToDictionary(n => n, n => Same(n, "Type") ? doc.GetElement(e.GetTypeId())?.Name : TxtVal(P(e, n)))
            }).ToList();
            return new { category = cat, total = hits.Count, shown = list.Count, elements = list };
        }
    }
}
