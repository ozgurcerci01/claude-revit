using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    internal static partial class Commands
    {
        /// <summary>
        /// Düz kollu merdiven (Revit Stair by Component). Kollar sırayla çıkılır; ardışık kollar arasına otomatik sahanlık.
        /// args: baseLevel, topLevel (ad veya id), runs: [{p1:[x,y], p2:[x,y], width}] (kol ekseni, p1 = alt uç, mm),
        /// risers (toplam), treadDepth (mm), typeName (isteğe bağlı), comment, railings (bool, varsayılan false).
        /// </summary>
        /// <summary>Verilen id'leri siler (tek Transaction, Ctrl+Z). Kullanıcı onayı olmadan çağırma.</summary>
        private static object DeleteElements(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var ids = LongList(args, "ids");
            if (ids.Count == 0) throw new ArgumentException("'ids' gerekli.");
            var els = ids.Select(i => doc.GetElement(new ElementId(i))).Where(e => e != null).ToList();
            var found = els.Select(e => new { id = e.Id.Value, category = e.Category?.Name, name = e.Name }).ToList();
            var missing = ids.Where(i => doc.GetElement(new ElementId(i)) == null).ToList();
            bool dry = Bool(args, "dryRun", false);
            var korumali = els.Where(e => e.Pinned || (e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "").StartsWith("IFC:"))
                .Select(e => new { id = e.Id.Value, category = e.Category?.Name, name = e.Name, neden = e.Pinned ? "pinli" : "IFC" }).ToList();
            if (korumali.Count > 0 && !dry && !Bool(args, "force", false))
                throw new ArgumentException(korumali.Count + " eleman korumalı (pinli ya da IFC'den), silinmedi: " + string.Join(", ", korumali.Take(8).Select(k => k.id + " " + k.name + " (" + k.neden + ")")) + ". Kullanıcı onayladıysa force:true.");
            int deleted; List<string> alsoDeleted;
            using (var t = new Transaction(doc, $"Claude: {found.Count} eleman sil"))
            {
                var once = new Dictionary<long, string>();
                foreach (var e in els) foreach (var b in e.GetDependentElements(null))
                { var x = doc.GetElement(b); if (x?.Category != null && x.Category.CategoryType == CategoryType.Model && !ids.Contains(b.Value) && (x is FamilyInstance || x is Opening || x is Wall || x is Floor)) once[b.Value] = x.Category.Name + " " + x.Name; }
                t.Start();
                var gone = doc.Delete(els.Select(e => e.Id).ToList());
                deleted = gone.Count;
                alsoDeleted = gone.Where(g => once.ContainsKey(g.Value)).Select(g => g.Value + " " + once[g.Value]).Take(30).ToList();
                if (dry) t.RollBack(); else t.Commit();
            }
            return new { dryRun = dry, requested = ids.Count, found, missing, alsoDeleted, protectedCount = korumali.Count, deletedWithDependents = deleted, undo = dry ? "Yalnız deneme: hiçbir şey silinmedi." : "Revit'te Ctrl+Z ile geri alınabilir." };
        }

        private static object CreateStairs(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            Level FindLevel(string key)
            {
                var s = Str(args, key) ?? throw new ArgumentException($"'{key}' gerekli (kat adı veya id).");
                return levels.FirstOrDefault(l => l.Name == s || l.Id.Value.ToString() == s)
                       ?? throw new ArgumentException($"Kat bulunamadı: {s}");
            }
            var baseLv = FindLevel("baseLevel");
            var topLv = FindLevel("topLevel");
            if (!args.TryGetProperty("runs", out var re) || re.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("'runs' gerekli: [{p1:[x,y], p2:[x,y], width}]");
            var runs = new List<(XYZ a, XYZ b, double w)>();
            foreach (var r in re.EnumerateArray())
            {
                var p1 = r.GetProperty("p1").EnumerateArray().Select(x => x.GetDouble()).ToArray();
                var p2 = r.GetProperty("p2").EnumerateArray().Select(x => x.GetDouble()).ToArray();
                double w = r.TryGetProperty("width", out var we) ? we.GetDouble() : 1200;
                runs.Add((new XYZ(FromMm(p1[0]), FromMm(p1[1]), 0), new XYZ(FromMm(p2[0]), FromMm(p2[1]), 0), w));
            }
            if (runs.Count == 0) throw new ArgumentException("En az bir kol gerekli.");
            int risers = args.TryGetProperty("risers", out var rr) ? rr.GetInt32() : 0;
            double tread = args.TryGetProperty("treadDepth", out var td) ? td.GetDouble() : 0;
            string typeName = Str(args, "typeName");
            string comment = Str(args, "comment");
            bool railings = Bool(args, "railings", false);
            double bOff = FromMm(Num(args, "baseOffsetMm", 0)), tOff = FromMm(Num(args, "topOffsetMm", 0));

            var catcher = new FailureCatcher();
            ElementId stairsId;
            var runIds = new List<long>(); var landingIds = new List<long>(); var railIds = new List<long>();
            using (var scope = new StairsEditScope(doc, "Claude: merdiven"))
            {
                stairsId = scope.Start(baseLv.Id, topLv.Id);
                using (var t = new Transaction(doc, "Claude: merdiven kolları"))
                {
                    var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                    t.Start();
                    var st = (Stairs)doc.GetElement(stairsId);
                    var allTypes = new FilteredElementCollector(doc).OfClass(typeof(StairsType)).ToList();
                    if (!string.IsNullOrEmpty(typeName))
                    {
                        var ty = allTypes.FirstOrDefault(x => x.Name == typeName)
                                 ?? allTypes.FirstOrDefault(x => x.Name.IndexOf(typeName, StringComparison.OrdinalIgnoreCase) >= 0)
                                 ?? throw new ArgumentException($"Merdiven tipi yok: {typeName}. Var olanlar: " + string.Join(", ", allTypes.Select(x => x.Name)));
                        st.ChangeTypeId(ty.Id);
                    }
                    if (bOff != 0) st.get_Parameter(BuiltInParameter.STAIRS_BASE_OFFSET).Set(bOff);
                    if (tOff != 0) st.get_Parameter(BuiltInParameter.STAIRS_TOP_OFFSET).Set(tOff);
                    if (bOff != 0 || tOff != 0) doc.Regenerate();
                    if (risers > 0) st.DesiredRisersNumber = risers;
                    if (tread > 0) st.ActualTreadDepth = FromMm(tread);
                    StairsRun prev = null;
                    foreach (var (a, b, w) in runs)
                    {
                        // Yol z'si mutlak kot; BaseElevation ise merdiven tabanına göre (17 Kasım: z=0 verince kol 4225'e çıktı).
                        double rel = prev == null ? 0 : prev.TopElevation;
                        double z = baseLv.Elevation + bOff + rel;
                        var run = StairsRun.CreateStraightRun(doc, stairsId,
                            Line.CreateBound(new XYZ(a.X, a.Y, z), new XYZ(b.X, b.Y, z)), StairsRunJustification.Center);
                        if (Math.Abs(run.BaseElevation - rel) > FromMm(1)) run.BaseElevation = rel;
                        run.ActualRunWidth = FromMm(w);
                        if (prev != null && StairsLanding.CanCreateAutomaticLanding(doc, prev.Id, run.Id))
                            foreach (var lid in StairsLanding.CreateAutomaticLanding(doc, prev.Id, run.Id)) landingIds.Add(lid.Value);
                        runIds.Add(run.Id.Value);
                        prev = run;
                    }
                    if (!string.IsNullOrEmpty(comment)) st.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
                    if (t.Commit() != TransactionStatus.Committed)
                        return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10) };
                }
                scope.Commit(catcher);
            }

            if (railings)
            {
                var rt = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).FirstElementId();
                if (rt != ElementId.InvalidElementId)
                    using (var t = new Transaction(doc, "Claude: merdiven korkuluğu"))
                    {
                        t.Start();
                        foreach (var id in Railing.Create(doc, stairsId, rt, RailingPlacementPosition.Treads)) railIds.Add(id.Value);
                        t.Commit();
                    }
            }
            else
            {
                // Revit, merdiven oluşturulunca varsayılan korkuluğu kendisi ekliyor; istenmiyorsa sil.
                var auto = new FilteredElementCollector(doc).OfClass(typeof(Railing)).Cast<Railing>()
                    .Where(r => r.HostId == stairsId).Select(r => r.Id).ToList();
                if (auto.Count > 0)
                    using (var t = new Transaction(doc, "Claude: otomatik korkuluğu sil"))
                    {
                        t.Start();
                        doc.Delete(auto);
                        t.Commit();
                    }
            }

            var s2= doc.GetElement(stairsId) as Stairs;
            var runInfo = runIds.Select(i => doc.GetElement(new ElementId(i)) as StairsRun).Where(r => r != null)
                .Select(r => new { id = r.Id.Value, risers = r.ActualRisersNumber, treads = r.ActualTreadsNumber,
                                   baseMm = ToMm(r.BaseElevation), topMm = ToMm(r.TopElevation), widthMm = ToMm(r.ActualRunWidth) }).ToList();
            return new
            {
                id = stairsId.Value,
                type = s2?.Name,
                availableTypes = new FilteredElementCollector(doc).OfClass(typeof(StairsType)).Select(x => x.Name).ToList(),
                risers = s2?.ActualRisersNumber,
                riserMm = s2 == null ? 0 : ToMm(s2.ActualRiserHeight),
                treadMm = s2 == null ? 0 : ToMm(s2.ActualTreadDepth),
                runs = runInfo, landings = landingIds, railings = railIds,
                warnings = catcher.Warnings.Distinct().Take(10),
                undo = "Revit'te Ctrl+Z ile geri alınabilir."
            };
        }
    }
}
