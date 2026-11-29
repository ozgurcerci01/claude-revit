using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>
    /// create_walls_from_cad: DWG/DXF çizgilerinden Revit içinde duvar üretir. Koordinatlar sohbete gitmez.
    /// Adımlar: çizgileri topla → aynı doğrultudaki parçaları birleştir → çift çizgileri eşleştir (eksen + kalınlık)
    /// → eksen uçlarını köşe/T birleşimlerine uzat → eş doğrultulu eksenleri birleştir → duvar tipi seç → (dryRun değilse) oluştur.
    /// İçeride her şey mm cinsinden 2B hesaplanır.
    /// </summary>
    internal static partial class Commands
    {
        private const double FtToMm = 304.8;

        /// <summary>2B doğru parçası. U: birim yön (açı [0,π)), N=(-Uy,Ux), O: N yönünde ofset, [T0,T1]: U boyunca aralık.</summary>
        private sealed class L2
        {
            public double Ux, Uy, O, T0, T1, Thick;
            public string Layer;
            public double Nx => -Uy;
            public double Ny => Ux;
            public double Len => T1 - T0;
            public double Px(double t) => t * Ux + O * Nx;
            public double Py(double t) => t * Uy + O * Ny;
            public double Angle => Math.Atan2(Uy, Ux);

            public static L2 From(double x1, double y1, double x2, double y2, string layer)
            {
                double dx = x2 - x1, dy = y2 - y1, len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1.0) return null;
                double ux = dx / len, uy = dy / len;
                if (uy < -1e-12 || (Math.Abs(uy) <= 1e-12 && ux < 0)) { ux = -ux; uy = -uy; }
                var l = new L2 { Ux = ux, Uy = uy, Layer = layer };
                l.O = x1 * l.Nx + y1 * l.Ny;
                double a = x1 * ux + y1 * uy, b = x2 * ux + y2 * uy;
                l.T0 = Math.Min(a, b); l.T1 = Math.Max(a, b);
                return l;
            }

            public L2 With(double t0, double t1, double o, double thick) =>
                new L2 { Ux = Ux, Uy = Uy, O = o, T0 = t0, T1 = t1, Thick = thick, Layer = Layer };
        }

        private struct Iv { public double A, B; public Iv(double a, double b) { A = a; B = b; } }

        private static object CreateWallsFromCad(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);

            // ---------------- argümanlar
            long importId = (long)Num(args, "importId", -1);
            var imp = doc.GetElement(new ElementId(importId)) as ImportInstance
                      ?? throw new ArgumentException("DWG bulunamadı (importId): " + importId + ". Önce list_cad_imports çalıştırın.");
            var layers = StrList(args, "layers");
            if (layers.Count == 0) throw new ArgumentException("'layers' gerekli (duvar katmanları). list_cad_imports ile katmanlara bakın.");
            var layerSet = new HashSet<string>(layers, StringComparer.CurrentCultureIgnoreCase);

            bool dryRun = Bool(args, "dryRun", true);
            string mode = (Str(args, "mode") ?? "pairs").ToLowerInvariant();
            if (mode != "pairs" && mode != "lines") throw new ArgumentException("'mode' 'pairs' (çift çizgi) veya 'lines' (tek çizgi = eksen) olmalı.");
            double minThick = Num(args, "minThicknessMm", 60);
            double maxThick = Num(args, "maxThicknessMm", 650);
            double minLen = Num(args, "minLengthMm", 100);
            double mergeGap = Num(args, "mergeGapMm", 5);
            double bridgeGap = Num(args, "bridgeGapMm", 0);
            double joinDist = Num(args, "joinDistMm", 500);
            bool bridgeAtColumns = Bool(args, "bridgeAtColumns", true);
            double columnGapMax = Num(args, "columnGapMaxMm", 1500);
            Dictionary<string, int> colSources = null;
            double angTolDeg = Num(args, "angleTolDeg", 1.0);
            double thickTol = Num(args, "thicknessTolMm", 15);
            double heightMm = Num(args, "heightMm", 3000);
            double baseOffsetMm = Num(args, "baseOffsetMm", 0);
            bool structural = Bool(args, "structural", false);

            Level level = null, topLevel = null;
            if (!dryRun || Str(args, "level") != null) level = ResolveLevel(doc, Str(args, "level"));
            if (Str(args, "topLevel") != null) topLevel = ResolveLevel(doc, Str(args, "topLevel"));

            // duvar tipleri
            var basicTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                .Where(t => t.Kind == WallKind.Basic && t.Width > 0)
                .Select(t => new { t.Id, t.Name, W = t.Width * FtToMm })
                .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            ElementId forcedType = null;
            string typeArg = Str(args, "wallTypeId");
            if (typeArg != null)
            {
                if (!long.TryParse(typeArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tv) || !(doc.GetElement(new ElementId(tv)) is WallType))
                    throw new ArgumentException("Duvar tipi bulunamadı: " + typeArg + ". list_wall_types ile kontrol edin.");
                forcedType = new ElementId(tv);
            }
            var typeMap = new List<KeyValuePair<double, ElementId>>();
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("typeMap", out var tm) && tm.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in tm.EnumerateObject())
                {
                    if (!double.TryParse(p.Name, NumberStyles.Float, CultureInfo.InvariantCulture, out var th))
                        throw new ArgumentException("typeMap anahtarı kalınlık (mm) olmalı: " + p.Name);
                    string sv = p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetRawText() : p.Value.GetString();
                    if (!long.TryParse(sv, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || !(doc.GetElement(new ElementId(v)) is WallType))
                        throw new ArgumentException("typeMap: duvar tipi bulunamadı: " + sv);
                    typeMap.Add(new KeyValuePair<double, ElementId>(th, new ElementId(v)));
                }
            }

            // ---------------- 1) çizgileri topla
            var opt = new Options { ComputeReferences = false, IncludeNonVisibleObjects = false };
            if (imp.ViewSpecific && doc.GetElement(imp.OwnerViewId) is View ownerView) opt.View = ownerView;
            var styleNames = new Dictionary<ElementId, string>();
            string LayerOf(GeometryObject g)
            {
                if (!styleNames.TryGetValue(g.GraphicsStyleId, out var n))
                {
                    n = (doc.GetElement(g.GraphicsStyleId) as GraphicsStyle)?.GraphicsStyleCategory?.Name ?? "(katmansız)";
                    styleNames[g.GraphicsStyleId] = n;
                }
                return n;
            }

            var raw = new List<L2>();
            var byLayer = new Dictionary<string, int>();
            int arcs = 0, tiny = 0;
            void Add(string layer, XYZ p, XYZ q)
            {
                var l = L2.From(p.X * FtToMm, p.Y * FtToMm, q.X * FtToMm, q.Y * FtToMm, layer);
                if (l == null) { tiny++; return; }
                raw.Add(l);
                byLayer[layer] = byLayer.TryGetValue(layer, out var c) ? c + 1 : 1;
            }
            void Walk(IEnumerable<GeometryObject> objs)
            {
                if (objs == null) return;
                foreach (var g in objs)
                {
                    if (g is GeometryInstance gi) { Walk(gi.GetInstanceGeometry()); continue; }
                    string layer = LayerOf(g);
                    if (!layerSet.Contains(layer)) continue;
                    if (g is Line ln && ln.IsBound) Add(layer, ln.GetEndPoint(0), ln.GetEndPoint(1));
                    else if (g is PolyLine pl)
                    {
                        var pts = pl.GetCoordinates();
                        for (int k = 0; k + 1 < pts.Count; k++) Add(layer, pts[k], pts[k + 1]);
                    }
                    else if (g is Arc) arcs++;
                }
            }
            Walk(imp.get_Geometry(opt));
            if (raw.Count == 0)
                throw new ArgumentException("Seçilen katmanlarda çizgi yok: " + string.Join(", ", layers) + ". Katman adlarını list_cad_imports çıktısından aynen yazın.");

            double sinAng = Math.Sin(angTolDeg * Math.PI / 180);

            // ---------------- 2) aynı doğrultudaki parçaları birleştir (çift/üst üste çizgiler de burada teke iner)
            var merged = MergeCollinear(raw, sinAng * 0.5, 2.0, mergeGap, false, null, null, 0, out _);
            int shortLines = merged.Count(l => l.Len < minLen);

            // ---------------- 3) eksenler
            List<L2> axes;
            var unpaired = new List<L2>();
            int pairedAxes = 0;
            if (mode == "pairs")
            {
                axes = PairLines(merged, sinAng, minThick, maxThick, minLen, out var covered);
                pairedAxes = axes.Count;
                for (int i = 0; i < merged.Count; i++)
                {
                    var free = Subtract(new Iv(merged[i].T0, merged[i].T1), covered[i]);
                    foreach (var f in free)
                        if (f.B - f.A >= Math.Max(minLen, 300)) unpaired.Add(merged[i].With(f.A, f.B, merged[i].O, 0));
                }
                ExtendToJunctions(axes, joinDist);
            }
            else
            {
                double w = forcedType != null ? ((WallType)doc.GetElement(forcedType)).Width * FtToMm : 0;
                axes = merged.Where(l => l.Len >= minLen).Select(l => l.With(l.T0, l.T1, l.O, w)).ToList();
            }

            // ---------------- 4) eş doğrultulu eksenleri birleştir (+ kolon yerlerini ve istenirse kapı/pencere boşluklarını kapat)
            var cols = bridgeAtColumns ? CollectColumns(doc, level, out colSources) : new List<double[]>();
            Func<double, double, bool> atColumn = null;
            if (cols.Count > 0)
                atColumn = (x, y) => cols.Any(c => x >= c[0] - 50 && x <= c[2] + 50 && y >= c[1] - 50 && y <= c[3] + 50);
            var openings = new List<double>();
            axes = MergeCollinear(axes, sinAng, 3.0, Math.Max(2.0, bridgeGap), true, openings, atColumn, columnGapMax, out int bridgedAtColumns);
            int possibleOpenings = openings.Count(g => g > Math.Max(2.0, bridgeGap) && g >= 500 && g <= 3000);
            int droppedShort = axes.RemoveAll(a => a.Len < minLen);

            // ---------------- 5) duvar tipi seç
            ElementId PickType(double th)
            {
                if (forcedType != null) return forcedType;
                if (typeMap.Count > 0)
                {
                    var best = typeMap.OrderBy(kv => Math.Abs(kv.Key - th)).First();
                    if (Math.Abs(best.Key - th) <= thickTol) return best.Value;
                }
                if (mode == "lines" || basicTypes.Count == 0) return doc.GetDefaultElementTypeId(ElementTypeGroup.WallType);
                return basicTypes.OrderBy(t => Math.Abs(t.W - th)).First().Id;
            }
            var typeOf = axes.Select(a => PickType(a.Thick)).ToList();

            var groups = axes.Select((a, i) => new { a, t = typeOf[i] })
                .GroupBy(x => new { th = Math.Round(x.a.Thick / 5) * 5, x.t })
                .OrderByDescending(g => g.Count())
                .Select(g =>
                {
                    var wt = doc.GetElement(g.Key.t) as WallType;
                    double? tw = wt != null && wt.Kind == WallKind.Basic ? Math.Round(wt.Width * FtToMm, 1) : (double?)null;
                    return new
                    {
                        thicknessMm = mode == "lines" ? (double?)null : g.Key.th,
                        count = g.Count(),
                        lengthM = Math.Round(g.Sum(x => x.a.Len) / 1000, 1),
                        typeId = g.Key.t.Value,
                        type = wt?.Name,
                        typeWidthMm = tw,
                        diffMm = mode == "lines" || tw == null ? (double?)null : Math.Round(tw.Value - g.Key.th, 1)
                    };
                }).ToList();

            // ---------------- ayrıntı dosyası (sohbete gitmez)
            string file = null;
            try
            {
                Directory.CreateDirectory(Log.Folder);
                file = Path.Combine(Log.Folder, "cad_walls_last.json");
                var detail = new
                {
                    import = imp.Category?.Name, layers, mode,
                    axes = axes.Select((a, i) => new[] { R(a.Px(a.T0)), R(a.Py(a.T0)), R(a.Px(a.T1)), R(a.Py(a.T1)), R(a.Thick), typeOf[i].Value }),
                    unpaired = unpaired.Select(a => new[] { R(a.Px(a.T0)), R(a.Py(a.T0)), R(a.Px(a.T1)), R(a.Py(a.T1)) }),
                    lines = merged.Select(a => new[] { R(a.Px(a.T0)), R(a.Py(a.T0)), R(a.Px(a.T1)), R(a.Py(a.T1)) })
                };
                File.WriteAllText(file, JsonSerializer.Serialize(detail));
            }
            catch (Exception ex) { Log.Write("cad_walls dosyası yazılamadı: " + ex.Message); file = null; }

            var summary = new
            {
                input = new { segments = raw.Count, byLayer, arcsSkipped = arcs, tinySkipped = tiny },
                mergedLines = merged.Count,
                shortLines,
                pairedAxes = mode == "pairs" ? pairedAxes : (int?)null,
                walls = axes.Count,
                totalLengthM = Math.Round(axes.Sum(a => a.Len) / 1000, 1),
                droppedShort,
                unpairedLines = mode == "pairs" ? new { count = unpaired.Count, lengthM = Math.Round(unpaired.Sum(u => u.Len) / 1000, 1) } : null,
                possibleOpenings,
                columns = new { found = cols.Count, bySource = colSources, bridgedGaps = bridgedAtColumns },
                groups,
                detailFile = file
            };

            if (dryRun)
            {
                return new
                {
                    dryRun = true,
                    summary,
                    hint = "Model değişmedi. Oluşturmak için aynı argümanlarla dryRun=false ve level verin. " +
                           (possibleOpenings > 0 ? "Kapı/pencere boşluğu olabilecek " + possibleOpenings + " aralık var; duvarı kesintisiz istemek için bridgeGapMm (ör. 2500) verin. " : "") +
                           "Tip değiştirmek için typeMap {\"kalınlık\": tipId} veya wallTypeId."
                };
            }

            // ---------------- 6) oluştur
            if (axes.Count == 0) return new { created = 0, summary, message = "Oluşturulacak duvar yok." };
            double z = level.Elevation;
            var created = new List<long>();
            var skipped = new List<object>();
            var catcher = new FailureCatcher();
            using (var t = new Transaction(doc, "Claude: CAD'den " + axes.Count + " duvar"))
            {
                var fho = t.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(catcher);
                t.SetFailureHandlingOptions(fho);
                t.Start();
                for (int i = 0; i < axes.Count; i++)
                {
                    var a = axes[i];
                    var p = new XYZ(a.Px(a.T0) / FtToMm, a.Py(a.T0) / FtToMm, z);
                    var q = new XYZ(a.Px(a.T1) / FtToMm, a.Py(a.T1) / FtToMm, z);
                    try
                    {
                        var w = Wall.Create(doc, Line.CreateBound(p, q), typeOf[i], level.Id, FromMm(heightMm), FromMm(baseOffsetMm), false, structural);
                        if (topLevel != null)
                        {
                            w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)?.Set(topLevel.Id);
                            w.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)?.Set(0.0);
                        }
                        created.Add(w.Id.Value);
                    }
                    catch (Exception ex)
                    {
                        if (skipped.Count < 20) skipped.Add(new { index = i, reason = ex.Message });
                    }
                }
                var status = t.Commit();
                if (status != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı; hiçbir duvar oluşturulmadı.", errors = catcher.Errors.Distinct().Take(10), summary };
            }
            Log.Write("create_walls_from_cad: " + created.Count + " duvar oluşturuldu");

            return new
            {
                created = created.Count,
                ids = created.Take(300),
                idsTruncated = created.Count > 300,
                skipped,
                warnings = catcher.Warnings.GroupBy(w => w).Select(g => g.Count() > 1 ? g.Key + " (x" + g.Count() + ")" : g.Key).Take(15),
                level = level.Name,
                topLevel = topLevel?.Name,
                summary,
                undo = "Revit'te Ctrl+Z ile tek adımda geri alınır."
            };
        }

        private static double R(double v) => Math.Round(v, 1);

        /// <summary>
        /// Modeldeki ve bağlı RVT'lerdeki (ör. IFC'den gelen) kolonların plan kutuları [minX,minY,maxX,maxY] mm, proje koordinatında.
        /// level verilirse sadece o katın 1 m üstünü kesen kolonlar.
        /// </summary>
        private static List<double[]> CollectColumns(Document doc, Level level, out Dictionary<string, int> sources)
        {
            var res = new List<double[]>();
            var src = new Dictionary<string, int>();
            double? zCut = level != null ? level.Elevation * FtToMm + 1000 : (double?)null;
            var cats = new List<ElementId> { new ElementId(BuiltInCategory.OST_StructuralColumns), new ElementId(BuiltInCategory.OST_Columns) };
            var filter = new ElementMulticategoryFilter(cats);

            void Collect(Document d, Transform tf, string name)
            {
                foreach (var e in new FilteredElementCollector(d).WherePasses(filter).WhereElementIsNotElementType())
                {
                    var bb = e.get_BoundingBox(null);
                    if (bb == null) continue;
                    double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
                    for (int i = 0; i < 8; i++)
                    {
                        var p = new XYZ((i & 1) == 0 ? bb.Min.X : bb.Max.X, (i & 2) == 0 ? bb.Min.Y : bb.Max.Y, (i & 4) == 0 ? bb.Min.Z : bb.Max.Z);
                        p = tf.OfPoint(p);
                        x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z);
                        x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z);
                    }
                    if (zCut.HasValue && (z0 * FtToMm > zCut.Value || z1 * FtToMm < zCut.Value)) continue;
                    if ((x1 - x0) * FtToMm > 2000 || (y1 - y0) * FtToMm > 2000) continue;   // eğik/uzun eleman, kolon kutusu değil
                    res.Add(new[] { x0 * FtToMm, y0 * FtToMm, x1 * FtToMm, y1 * FtToMm });
                    src[name] = src.TryGetValue(name, out var c) ? c + 1 : 1;
                }
            }

            Collect(doc, Transform.Identity, "model");
            foreach (var li in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            {
                var ld = li.GetLinkDocument();
                if (ld != null) Collect(ld, li.GetTotalTransform(), ld.Title);
            }
            sources = src;
            return res;
        }

        /// <summary>Aynı doğru üzerindeki parçaları birleştirir. sameThick: sadece aynı kalınlıktakiler. gaps: birleşmeyen aralıkları (mm) toplar.</summary>
        private static List<L2> MergeCollinear(List<L2> src, double sinTol, double offTol, double gapTol, bool sameThick, List<double> gaps,
                                               Func<double, double, bool> bridgeAt, double bridgeMax, out int bridged)
        {
            bridged = 0;
            var order = src.OrderBy(l => l.Angle).ThenBy(l => l.O).ToList();
            var used = new bool[order.Count];
            var result = new List<L2>();
            for (int i = 0; i < order.Count; i++)
            {
                if (used[i]) continue;
                used[i] = true;
                var r = order[i];
                var ivs = new List<Iv> { new Iv(r.T0, r.T1) };
                for (int j = i + 1; j < order.Count; j++)
                {
                    if (used[j]) continue;
                    var s = order[j];
                    if (Math.Abs(r.Ux * s.Uy - r.Uy * s.Ux) > sinTol) continue;
                    if (sameThick && Math.Abs(r.Thick - s.Thick) > 2) continue;
                    double ax = s.Px(s.T0), ay = s.Py(s.T0), bx = s.Px(s.T1), by = s.Py(s.T1);
                    if (Math.Abs(ax * r.Nx + ay * r.Ny - r.O) > offTol || Math.Abs(bx * r.Nx + by * r.Ny - r.O) > offTol) continue;
                    double ta = ax * r.Ux + ay * r.Uy, tb = bx * r.Ux + by * r.Uy;
                    ivs.Add(new Iv(Math.Min(ta, tb), Math.Max(ta, tb)));
                    used[j] = true;
                }
                ivs.Sort((x, y) => x.A.CompareTo(y.A));
                var cur = ivs[0];
                for (int k = 1; k < ivs.Count; k++)
                {
                    double gap = ivs[k].A - cur.B, mid = (ivs[k].A + cur.B) / 2;
                    bool join = gap <= gapTol;
                    if (!join && bridgeAt != null && gap <= bridgeMax && bridgeAt(r.Px(mid), r.Py(mid))) { join = true; bridged++; }
                    if (join) { if (ivs[k].B > cur.B) cur.B = ivs[k].B; }
                    else
                    {
                        gaps?.Add(ivs[k].A - cur.B);
                        result.Add(r.With(cur.A, cur.B, r.O, r.Thick));
                        cur = ivs[k];
                    }
                }
                result.Add(r.With(cur.A, cur.B, r.O, r.Thick));
            }
            return result;
        }

        /// <summary>
        /// Paralel çizgi çiftlerini eşleştirir; her çiftin örtüşen kısmı için ortada bir eksen üretir (kalınlık = aradaki mesafe).
        /// En yakın çiftler önce; bir çizginin kullanılmış kısmı tekrar eşleşmez.
        /// </summary>
        private static List<L2> PairLines(List<L2> m, double sinTol, double minThick, double maxThick, double minLen, out List<Iv>[] covered)
        {
            int n = m.Count;
            var cands = new List<(int i, int j, double d, double oj, double a, double b)>();
            for (int i = 0; i < n; i++)
            {
                var A = m[i];
                for (int j = i + 1; j < n; j++)
                {
                    var B = m[j];
                    if (Math.Abs(A.Ux * B.Uy - A.Uy * B.Ux) > sinTol) continue;
                    double ax = B.Px(B.T0), ay = B.Py(B.T0), bx = B.Px(B.T1), by = B.Py(B.T1);
                    double oj = ((ax + bx) * A.Nx + (ay + by) * A.Ny) / 2;
                    double d = Math.Abs(oj - A.O);
                    if (d < minThick || d > maxThick) continue;
                    double s0 = ax * A.Ux + ay * A.Uy, s1 = bx * A.Ux + by * A.Uy;
                    double lo = Math.Max(A.T0, Math.Min(s0, s1)), hi = Math.Min(A.T1, Math.Max(s0, s1));
                    if (hi - lo < Math.Max(minLen, 0.5 * d)) continue;   // kısa uç kapama çizgileri eşleşmesin
                    cands.Add((i, j, d, oj, lo, hi));
                }
            }
            cands.Sort((x, y) => x.d.CompareTo(y.d));

            covered = new List<Iv>[n];
            for (int i = 0; i < n; i++) covered[i] = new List<Iv>();
            var axes = new List<L2>();
            foreach (var c in cands)
            {
                var A = m[c.i]; var B = m[c.j];
                foreach (var pi in Subtract(new Iv(c.a, c.b), covered[c.i]))
                {
                    // A parametresinden B parametresine
                    double ToB(double t) => (t * A.Ux + c.oj * A.Nx) * B.Ux + (t * A.Uy + c.oj * A.Ny) * B.Uy;
                    double ToA(double t) => (B.Px(t)) * A.Ux + (B.Py(t)) * A.Uy;
                    double b0 = ToB(pi.A), b1 = ToB(pi.B);
                    foreach (var qj in Subtract(new Iv(Math.Min(b0, b1), Math.Max(b0, b1)), covered[c.j]))
                    {
                        double a0 = ToA(qj.A), a1 = ToA(qj.B);
                        double lo = Math.Min(a0, a1), hi = Math.Max(a0, a1);
                        if (hi - lo < minLen) continue;
                        covered[c.i].Add(new Iv(lo, hi));
                        covered[c.j].Add(qj);
                        axes.Add(A.With(lo, hi, (A.O + c.oj) / 2, c.d));
                    }
                }
            }
            return axes;
        }

        private static List<Iv> Subtract(Iv iv, List<Iv> cov)
        {
            var res = new List<Iv> { iv };
            foreach (var c in cov)
            {
                var next = new List<Iv>();
                foreach (var r in res)
                {
                    if (c.B <= r.A || c.A >= r.B) { next.Add(r); continue; }
                    if (c.A > r.A) next.Add(new Iv(r.A, c.A));
                    if (c.B < r.B) next.Add(new Iv(c.B, r.B));
                }
                res = next;
                if (res.Count == 0) break;
            }
            return res;
        }

        /// <summary>
        /// Çift çizgiden çıkan eksenler köşelerde ve T birleşimlerinde karşı duvarın yüzünde biter (yarım kalınlık kısa kalır).
        /// Her ucu, yakındaki dik eksenle kesişim noktasına uzatır.
        /// </summary>
        private static void ExtendToJunctions(List<L2> axes, double joinDist)
        {
            double sinMin = Math.Sin(30 * Math.PI / 180);
            var newT0 = axes.Select(a => a.T0).ToArray();
            var newT1 = axes.Select(a => a.T1).ToArray();
            for (int k = 0; k < axes.Count; k++)
            {
                var a = axes[k];
                for (int end = 0; end < 2; end++)
                {
                    double t = end == 0 ? a.T0 : a.T1, sign = end == 0 ? -1 : 1;
                    double best = double.MaxValue, bestTau = t;
                    foreach (var s in axes)
                    {
                        if (ReferenceEquals(s, a)) continue;
                        double una = a.Ux * s.Nx + a.Uy * s.Ny;     // sin(açı)
                        if (Math.Abs(una) < sinMin) continue;
                        double tau = (s.O - a.O * (a.Nx * s.Nx + a.Ny * s.Ny)) / una;
                        double ext = (tau - t) * sign;               // dışarı doğru uzama (mm)
                        if (ext < -1 || ext > Math.Max(s.Thick * 0.65 + 5, joinDist)) continue;
                        double ts = a.Px(tau) * s.Ux + a.Py(tau) * s.Uy;
                        double margin = Math.Max(a.Thick * 0.65 + 5, joinDist);
                        if (ts < s.T0 - margin || ts > s.T1 + margin) continue;
                        if (ext < best) { best = ext; bestTau = tau; }
                    }
                    if (best != double.MaxValue)
                    {
                        if (end == 0) newT0[k] = bestTau; else newT1[k] = bestTau;
                    }
                }
            }
            for (int k = 0; k < axes.Count; k++)
            {
                if (newT1[k] - newT0[k] > 1) { axes[k].T0 = newT0[k]; axes[k].T1 = newT1[k]; }
            }
        }
    }
}
