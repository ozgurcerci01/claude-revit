using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>Taşıyıcı sistem: aile/tip listeleme, aile yükleme, tip çoğaltma, IFC eksenlerinden kolon/kiriş oluşturma.</summary>
    internal static partial class Commands
    {
        private static readonly BuiltInCategory[] FramingCats =
        {
            BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming,
            BuiltInCategory.OST_Columns, BuiltInCategory.OST_GenericModel
        };

        /// <summary>Yüklü aile tipleri (FamilySymbol). Varsayılan: taşıyıcı kolon, kiriş, kolon, genel model.</summary>
        private static object ListTypes(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string catArg = Str(args, "category");
            string nameFilter = Str(args, "filter");
            var cats = catArg != null ? new[] { ResolveCategory(doc, catArg).Id }
                                      : FramingCats.Select(c => new ElementId(c)).ToArray();
            var syms = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                .Where(s => s.Category != null && cats.Contains(s.Category.Id))
                .Where(s => nameFilter == null
                    || s.FamilyName.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0
                    || s.Name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
            var fams = syms.GroupBy(s => new { cat = s.Category.Name, fam = s.FamilyName })
                .OrderBy(g => g.Key.cat).ThenBy(g => g.Key.fam)
                .Select(g => new
                {
                    category = g.Key.cat,
                    family = g.Key.fam,
                    types = g.OrderBy(s => s.Name).Select(s => new { id = s.Id.Value, name = s.Name }).ToList()
                }).ToList();
            return new { families = fams.Count, types = syms.Count, list = fams };
        }

        /// <summary>.rfa dosyasından aile yükler (tek Transaction).</summary>
        private static object LoadFamily(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var paths = StrList(args, "paths");
            string one = Str(args, "path"); if (one != null) paths.Add(one);
            if (paths.Count == 0) throw new ArgumentException("'path' veya 'paths' gerekli (.rfa).");
            var result = new List<object>();
            using (var t = new Transaction(doc, "Claude: aile yükle"))
            {
                t.Start();
                foreach (var p in paths)
                {
                    if (!File.Exists(p)) { result.Add(new { path = p, error = "dosya yok" }); continue; }
                    Family fam;
                    bool ok = doc.LoadFamily(p, new OverwriteLoadOptions(), out fam);
                    if (fam == null)
                        fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
                            .FirstOrDefault(f => Same(f.Name, Path.GetFileNameWithoutExtension(p)));
                    result.Add(new
                    {
                        path = p,
                        loaded = ok,
                        family = fam?.Name,
                        types = fam?.GetFamilySymbolIds().Select(i => new { id = i.Value, name = doc.GetElement(i).Name }).ToList()
                    });
                }
                t.Commit();
            }
            return new { result };
        }

        private class OverwriteLoadOptions : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues) { overwriteParameterValues = false; return true; }
            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            { source = FamilySource.Family; overwriteParameterValues = false; return true; }
        }

        /// <summary>Var olan tipi çoğaltıp yeni ad ve tip parametreleri verir. Uzunluklar mm.</summary>
        private static object CreateType(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            long fromId = (long)Num(args, "fromTypeId", -1);
            var src = doc.GetElement(new ElementId(fromId)) as ElementType
                ?? throw new ArgumentException("fromTypeId bir tip değil: " + fromId);
            string name = Str(args, "name") ?? throw new ArgumentException("'name' gerekli.");
            var set = new List<object>();
            var errors = new List<string>();
            ElementType nt; bool reused;
            using (var t = new Transaction(doc, "Claude: tip " + name))
            {
                t.Start();
                var existing = new FilteredElementCollector(doc).OfClass(src.GetType()).Cast<ElementType>()
                    .FirstOrDefault(e => e.Category?.Id == src.Category?.Id && (e as FamilySymbol)?.FamilyName == (src as FamilySymbol)?.FamilyName && e.Name == name);
                reused = existing != null;
                nt = existing ?? src.Duplicate(name);
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("params", out var ps) && ps.ValueKind == JsonValueKind.Object)
                {
                    foreach (var kv in ps.EnumerateObject())
                    {
                        var p = nt.LookupParameter(kv.Name);
                        if (p == null || p.IsReadOnly) { errors.Add(kv.Name + ": " + (p == null ? "yok" : "salt okunur")); continue; }
                        var err = SetParamValue(p, kv.Value);
                        if (err == null) set.Add(kv.Name); else errors.Add(kv.Name + ": " + err);
                    }
                }
                t.Commit();
            }
            return new { id = nt.Id.Value, name = nt.Name, reused, set, errors };
        }

        /// <summary>Parametreye JSON değer yazar. Uzunluk mm, açı derece. Hata metni veya null döner.</summary>
        private static string SetParamValue(Parameter p, JsonElement val)
        {
            if (p == null) return "yok";
            if (p.IsReadOnly) return "salt okunur";
            try
            {
                switch (p.StorageType)
                {
                    case StorageType.Double:
                        double v = val.ValueKind == JsonValueKind.String ? double.Parse(val.GetString(), CultureInfo.InvariantCulture) : val.GetDouble();
                        var spec = p.Definition.GetDataType();
                        if (spec == SpecTypeId.Length || spec == SpecTypeId.SectionDimension || spec == SpecTypeId.SectionProperty || spec == SpecTypeId.BarDiameter || spec == SpecTypeId.WireDiameter)
                            p.Set(FromMm(v));
                        else if (spec == SpecTypeId.Angle) p.Set(v * Math.PI / 180);
                        else p.Set(v);
                        return null;
                    case StorageType.Integer:
                        if (val.ValueKind == JsonValueKind.True || val.ValueKind == JsonValueKind.False) p.Set(val.GetBoolean() ? 1 : 0);
                        else p.Set(val.GetInt32());
                        return null;
                    case StorageType.String: p.Set(val.ValueKind == JsonValueKind.String ? val.GetString() : val.ToString()); return null;
                    case StorageType.ElementId: p.Set(new ElementId(val.GetInt64())); return null;
                    default: return "desteklenmeyen tür";
                }
            }
            catch (Exception ex) { return ex.Message; }
        }

        /// <summary>Elemanların örnek (instance) parametrelerini ayarlar. Tek Transaction.</summary>
        private static object SetParameters(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var ids = LongList(args, "ids");
            if (ids.Count == 0) throw new ArgumentException("'ids' gerekli.");
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("params", out var ps) || ps.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("'params' gerekli: { 'Comments': 'x', 'Start Level Offset': 100 }");
            int ok = 0; var errors = new List<string>();
            using (var t = new Transaction(doc, "Claude: parametre (" + ids.Count + " eleman)"))
            {
                t.Start();
                foreach (var id in ids)
                {
                    var e = doc.GetElement(new ElementId(id));
                    if (e == null) { errors.Add(id + ": eleman yok"); continue; }
                    foreach (var kv in ps.EnumerateObject())
                    {
                        if (kv.Name == "Comments" && (e.LookupParameter("Comments")?.AsString() ?? "").StartsWith("IFC:") && !Bool(args, "force", false))
                        { if (errors.Count < 20) errors.Add(id + ": Comments IFC eşleşme kodu taşıyor, değiştirilmedi (force:true gerekir)"); continue; }
                        var err = SetParamValue(e.LookupParameter(kv.Name), kv.Value);
                        if (err == null) ok++; else if (errors.Count < 20) errors.Add(id + " " + kv.Name + ": " + err);
                    }
                }
                t.Commit();
            }
            return new { set = ok, errors, undo = "Ctrl+Z ile geri alınabilir." };
        }

        // ------------------------------------------------------------------ IFC eksenlerinden eleman

#pragma warning disable CS0649 // JSON ile doldurulur
        private class Member
        {
            public long ifc; public string guid, cls, name, prof, mat;
            public double[] p1, p2, Y, Z;
        }
#pragma warning restore CS0649

        /// <summary>
        /// tools/ifc-axes.js çıktısındaki çubukları ana modelde oluşturur.
        /// map: { "HEB260": tipId, "KUSAK|CC250-3-27-80": tipId, ... } ("AD|PROFİL" önce, sonra "PROFİL").
        /// Tip kategorisi Structural Columns ise düşey kolon, Structural Framing ise kiriş/çapraz olarak konur.
        /// dryRun varsayılan true. Her elemana Comments = "IFC:<guid>" yazılır.
        /// </summary>
        private static object CreateMembersFromIfc(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string file = Str(args, "file") ?? Path.Combine(Log.Folder, "ifc_members.json");
            if (!File.Exists(file)) throw new ArgumentException("Eksen dosyası yok: " + file + ". Önce: node tools/ifc-axes.js <ifc>");
            var all = JsonSerializer.Deserialize<List<Member>>(File.ReadAllText(file), new JsonSerializerOptions { IncludeFields = true });

            bool dryRun = Bool(args, "dryRun", true);
            int limit = (int)Num(args, "limit", 100000);
            double colRot = Num(args, "columnRotationDeg", 0) * Math.PI / 180;
            double beamRot = Num(args, "beamRotationDeg", 0) * Math.PI / 180;
            double rotSign = Num(args, "beamRotationSign", 1);
            double vertRot = Num(args, "verticalRotationDeg", 0) * Math.PI / 180;
            bool disallowJoins = Bool(args, "disallowJoins", true);
            string zJust = Str(args, "zJustification") ?? "Center";
            var names = StrList(args, "names"); var profs = StrList(args, "profiles");
            var only = LongList(args, "ifcIds");
            bool skipExisting = Bool(args, "skipExisting", true);

            // eşleme
            var map = new Dictionary<string, FamilySymbol>(StringComparer.OrdinalIgnoreCase);
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("map", out var mp) && mp.ValueKind == JsonValueKind.Object)
                foreach (var kv in mp.EnumerateObject())
                {
                    long id = kv.Value.ValueKind == JsonValueKind.Number ? kv.Value.GetInt64() : long.Parse(kv.Value.GetString(), CultureInfo.InvariantCulture);
                    map[kv.Name] = doc.GetElement(new ElementId(id)) as FamilySymbol ?? throw new ArgumentException("Tip bulunamadı: " + kv.Name + " -> " + id);
                }

            var sel = all.Where(m => (names.Count == 0 || names.Any(n => Same(n, m.name)))
                                  && (profs.Count == 0 || profs.Any(p => Same(p, m.prof)))
                                  && (only.Count == 0 || only.Contains(m.ifc))).ToList();

            // zaten oluşturulmuş olanlar (Comments = IFC:guid)
            var existing = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance))
                .Select(e => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString())
                .Where(s => s != null && s.StartsWith("IFC:")).Select(s => s.Substring(4)));

            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            Level LevelBelow(double zft) => levels.LastOrDefault(l => l.Elevation <= zft + FromMm(5)) ?? levels.First();

            var plan = new List<(Member m, FamilySymbol s, string kind)>();
            var unmapped = new Dictionary<string, int>(); var skipped = new List<object>(); int already = 0;
            foreach (var m in sel)
            {
                if (skipExisting && existing.Contains(m.guid)) { already++; continue; }
                FamilySymbol s;
                if (!map.TryGetValue(m.name + "|" + m.prof, out s) && !map.TryGetValue(m.prof, out s))
                { string k = m.name + "|" + m.prof; unmapped[k] = unmapped.TryGetValue(k, out var c) ? c + 1 : 1; continue; }
                var d = V(m.p2) - V(m.p1);
                bool vertical = Math.Abs(d.Normalize().Z) > 0.999;
                string kind;
                if (s.Category.Id.Value == (long)BuiltInCategory.OST_StructuralColumns || s.Category.Id.Value == (long)BuiltInCategory.OST_Columns)
                {
                    if (!vertical) { skipped.Add(new { m.ifc, m.name, m.prof, reason = "kolon tipi ama eleman eğik" }); continue; }
                    kind = "column";
                }
                else if (s.Category.Id.Value == (long)BuiltInCategory.OST_StructuralFraming)
                {
                    double slope = Math.Asin(Math.Min(1, Math.Abs(d.Normalize().Z))) * 180 / Math.PI;
                    kind = slope > 15 ? "brace" : "beam";
                }
                else { skipped.Add(new { m.ifc, m.name, reason = "tip kategorisi desteklenmiyor: " + s.Category.Name }); continue; }
                plan.Add((m, s, kind));
            }
            if (plan.Count > limit) plan = plan.Take(limit).ToList();

            var summary = plan.GroupBy(p => p.m.name + "|" + p.m.prof + " -> " + p.s.FamilyName + ": " + p.s.Name + " (" + p.kind + ")")
                .Select(g => new { key = g.Key, count = g.Count() }).ToList();
            if (dryRun)
                return new { dryRun = true, file, selected = sel.Count, alreadyCreated = already, toCreate = plan.Count, summary, unmapped, skipped = skipped.Take(20), note = "Oluşturmak için dryRun:false." };

            var created = new List<long>(); var fails = new List<object>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: IFC'den " + plan.Count + " eleman"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                foreach (var sym in plan.Select(p => p.s).Distinct()) if (!sym.IsActive) sym.Activate();
                doc.Regenerate();
                foreach (var (m, s, kind) in plan)
                {
                    try
                    {
                        FamilyInstance fi;
                        XYZ a = V(m.p1), b = V(m.p2);
                        if (kind == "column")
                        {
                            if (a.Z > b.Z) { var tmp = a; a = b; b = tmp; }
                            var bl = LevelBelow(a.Z); var tl = LevelBelow(b.Z);
                            if (tl.Id == bl.Id) tl = levels.FirstOrDefault(l => l.Elevation > bl.Elevation) ?? bl;
                            fi = doc.Create.NewFamilyInstance(new XYZ(a.X, a.Y, bl.Elevation), s, bl, StructuralType.Column);
                            fi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM).Set(bl.Id);
                            fi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM).Set(tl.Id);
                            fi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM).Set(a.Z - bl.Elevation);
                            fi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM).Set(b.Z - tl.Elevation);
                            // kesit yönü: IFC Y (profil yüksekliği) planda
                            double ang = Math.Atan2(m.Y[1], m.Y[0]) + colRot;
                            if (Math.Abs(ang) > 1e-6)
                                ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateUnbound(new XYZ(a.X, a.Y, 0), XYZ.BasisZ), ang);
                        }
                        else
                        {
                            var lv = LevelBelow(Math.Min(a.Z, b.Z));
                            fi = doc.Create.NewFamilyInstance(Line.CreateBound(a, b), s, lv, kind == "brace" ? StructuralType.Brace : StructuralType.Beam);
                            if (disallowJoins) { StructuralFramingUtils.DisallowJoinAtEnd(fi, 0); StructuralFramingUtils.DisallowJoinAtEnd(fi, 1); }
                            SetInt(fi, BuiltInParameter.YZ_JUSTIFICATION, 0); // uniform
                            SetInt(fi, BuiltInParameter.Y_JUSTIFICATION, (int)YJustification.Center);
                            SetInt(fi, BuiltInParameter.Z_JUSTIFICATION, (int)(ZJustification)Enum.Parse(typeof(ZJustification), zJust, true));
                            var d = (b - a).Normalize();
                            {
                                // eğik/yatay: referans "yukarı" = düşey düzlemde kirişe dik; düşey çubukta Revit referansı global X kabul edilir (doğrulandı: compare_with_ifc)
                                bool vert = Math.Abs(d.Z) >= 0.999;
                                var up0 = vert ? XYZ.BasisX : (XYZ.BasisZ - d * d.Z).Normalize();
                                var y = V(m.Y, true);
                                double th = Math.Atan2(up0.CrossProduct(y).DotProduct(d), up0.DotProduct(y)) * rotSign + (vert ? vertRot : beamRot);
                                th = Math.IEEERemainder(th, 2 * Math.PI);
                                if (Math.Abs(th) > 1e-4) fi.get_Parameter(BuiltInParameter.STRUCTURAL_BEND_DIR_ANGLE)?.Set(th);
                            }
                        }
                        fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("IFC:" + m.guid);
                        created.Add(fi.Id.Value);
                    }
                    catch (Exception ex) { fails.Add(new { m.ifc, m.name, m.prof, error = ex.Message }); }
                }
                var st = t.Commit();
                if (st != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10), fails = fails.Take(10) };
            }
            return new
            {
                created = created.Count,
                firstIds = created.Take(20),
                summary,
                fails = fails.Take(20),
                failCount = fails.Count,
                unmapped,
                warnings = catcher.Warnings.GroupBy(w => w).Select(g => g.Key + " (x" + g.Count() + ")").Take(10),
                undo = "Revit'te Ctrl+Z ile geri alınabilir."
            };
        }

        /// <summary>
        /// Comments="IFC:&lt;guid&gt;" olan ana model elemanlarını, linkteki aynı IfcGUID'li elemanla sınır kutusu üzerinden karşılaştırır.
        /// Salt okunur. Ayrıntı: %LOCALAPPDATA%\ClaudeRevit\compare_last.json
        /// </summary>
        private static object CompareWithIfc(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            double tol = Num(args, "tolMm", 10);
            var only = LongList(args, "ids");

            // link elemanları: guid -> dünya sınır kutusu
            var linkBox = new Dictionary<string, double[]>();
            foreach (var li in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            {
                var ld = li.GetLinkDocument(); if (ld == null) continue;
                var tf = li.GetTotalTransform();
                foreach (var e in new FilteredElementCollector(ld).WhereElementIsNotElementType())
                {
                    var g = e.get_Parameter(BuiltInParameter.IFC_GUID)?.AsString() ?? e.LookupParameter("IfcGUID")?.AsString();
                    if (string.IsNullOrEmpty(g)) continue;
                    var sb = SolidBox(e, tf); if (sb == null) continue;
                    linkBox[g] = sb;
                }
            }

            var rows = new List<(long id, string guid, string type, double[] d, double max)>();
            int noLink = 0;
            foreach (var e in new FilteredElementCollector(doc).WherePasses(IfcHostFilter()))
            {
                var c = e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
                if (c == null || !c.StartsWith("IFC:")) continue;
                if (only.Count > 0 && !only.Contains(e.Id.Value)) continue;
                string g = c.Substring(4);
                if (!linkBox.TryGetValue(g, out var lb)) { noLink++; continue; }
                var hb = SolidBox(e, Transform.Identity); if (hb == null) continue;
                var d = hb.Select((v, i) => Math.Round(v - lb[i], 1)).ToArray(); // minX,minY,minZ,maxX,maxY,maxZ farkı (mm)
                rows.Add((e.Id.Value, g, (e as FamilyInstance)?.Symbol?.Name ?? doc.GetElement(e.GetTypeId())?.Name, d, d.Max(Math.Abs)));
            }
            var bad = rows.Where(r => r.max > tol).OrderByDescending(r => r.max).ToList();
            var byType = rows.GroupBy(r => r.type).Select(gr => new
            {
                type = gr.Key, count = gr.Count(), ok = gr.Count(r => r.max <= tol),
                worstMm = gr.Max(r => r.max)
            }).ToList();
            try
            {
                File.WriteAllText(Path.Combine(Log.Folder, "compare_last.json"), JsonSerializer.Serialize(
                    rows.Select(r => new { r.id, r.guid, r.type, dMinMax = r.d, r.max })));
            }
            catch { }
            return new
            {
                compared = rows.Count, ok = rows.Count - bad.Count, tolMm = tol, noLinkMatch = noLink,
                byType,
                worst = bad.Take(15).Select(r => new { r.id, r.type, dMinXYZ_MaxXYZ = r.d }),
                note = "d = Revit kutusu − IFC kutusu (mm): [minX,minY,minZ,maxX,maxY,maxZ]"
            };
        }

        /// <summary>IFC'den oluşturulan elemanları siler (Comments="IFC:..."). ids veya typeNames ile sınırlandırılabilir. Tek Transaction.</summary>
        private static object DeleteIfcMembers(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var only = LongList(args, "ids");
            var types = StrList(args, "typeNames");
            bool all = Bool(args, "all", false);
            if (only.Count == 0 && types.Count == 0 && !all) throw new ArgumentException("'ids', 'typeNames' veya all:true gerekli.");
            var els = new FilteredElementCollector(doc).WherePasses(IfcHostFilter())
                .Where(e => (e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "").StartsWith("IFC:"))
                .Where(e => all || only.Contains(e.Id.Value) || types.Any(t => Same(t, doc.GetElement(e.GetTypeId())?.Name))).ToList();
            var ids = els.Select(e => e.Id).ToList();
            var byCategory = els.GroupBy(e => e.Category?.Name ?? "?").OrderByDescending(g => g.Count()).Select(g => g.Key + ": " + g.Count()).ToList();
            // all / typeNames çok şey silebilir (döşeme, duvar, levha dahil): açıkça dryRun:false denmedikçe yalnız say.
            bool dry = Bool(args, "dryRun", all || types.Count > 0);
            if (dry) return new { dryRun = true, wouldDelete = ids.Count, byCategory, note = "Hiçbir şey silinmedi. Kullanıcı onayladıysa dryRun:false ile tekrar çağır." };
            using (var t = new Transaction(doc, "Claude: " + ids.Count + " IFC elemanı sil"))
            {
                t.Start();
                if (ids.Count > 0) doc.Delete(ids);
                t.Commit();
            }
            return new { deleted = ids.Count, byCategory, undo = "Revit'te Ctrl+Z ile geri alınabilir." };
        }

        /// <summary>IFC'den kurulabilen ana model eleman sınıfları: aile örneği (kolon/kiriş), döşeme, duvar.</summary>
        private static ElementFilter IfcHostFilter() =>
            new ElementMulticlassFilter(new List<Type> { typeof(FamilyInstance), typeof(Floor), typeof(Wall), typeof(DirectShape) });

        /// <summary>Sadece katı geometri (Solid/Mesh) köşelerinden dünya sınır kutusu, mm. Eksen çizgileri vb. eğriler dahil edilmez.</summary>
        private static double[] SolidBox(Element e, Transform tf)
        {
            var ge = e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false });
            if (ge == null) return null;
            double[] mn = { double.MaxValue, double.MaxValue, double.MaxValue }, mx = { double.MinValue, double.MinValue, double.MinValue };
            bool any = false;
            void Add(XYZ p)
            {
                var q = tf.OfPoint(p); var v = new[] { q.X, q.Y, q.Z }; any = true;
                for (int i = 0; i < 3; i++) { mn[i] = Math.Min(mn[i], v[i]); mx[i] = Math.Max(mx[i], v[i]); }
            }
            void Walk(GeometryElement g)
            {
                foreach (var o in g)
                {
                    if (o is Solid s && s.Volume > 1e-9)
                        foreach (Edge ed in s.Edges) foreach (var p in ed.Tessellate()) Add(p);
                    else if (o is Mesh m) foreach (var p in m.Vertices) Add(p);
                    else if (o is GeometryInstance gi) Walk(gi.GetInstanceGeometry());
                }
            }
            Walk(ge);
            if (!any) return null;
            return mn.Concat(mx).Select(v => UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.Millimeters)).ToArray();
        }

        private static double[] Box(BoundingBoxXYZ bb, Transform tf)
        {
            var t = tf.Multiply(bb.Transform);
            double[] mn = { double.MaxValue, double.MaxValue, double.MaxValue }, mx = { double.MinValue, double.MinValue, double.MinValue };
            foreach (var x in new[] { bb.Min.X, bb.Max.X })
                foreach (var y in new[] { bb.Min.Y, bb.Max.Y })
                    foreach (var z in new[] { bb.Min.Z, bb.Max.Z })
                    {
                        var p = t.OfPoint(new XYZ(x, y, z));
                        var v = new[] { p.X, p.Y, p.Z };
                        for (int i = 0; i < 3; i++) { mn[i] = Math.Min(mn[i], v[i]); mx[i] = Math.Max(mx[i], v[i]); }
                    }
            return mn.Concat(mx).Select(v => UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.Millimeters)).ToArray();
        }

        private static XYZ V(double[] p) => new XYZ(FromMm(p[0]), FromMm(p[1]), FromMm(p[2]));
        private static XYZ V(double[] p, bool unit) => new XYZ(p[0], p[1], p[2]);
        private static void SetInt(Element e, BuiltInParameter bip, int v)
        {
            var p = e.get_Parameter(bip);
            if (p != null && !p.IsReadOnly) p.Set(v);
        }
    }
}
