using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    internal static partial class Commands
    {
        /// <summary>
        /// Duvar tiplerinin katmanları: işlev, malzeme, kalınlık (mm). ids verilmezse tüm Basic duvar tipleri.
        /// </summary>
        private static object WallTypeLayers(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var ids = LongList(args, "ids");
            var types = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                .Where(t => t.Kind == WallKind.Basic && (ids.Count == 0 || ids.Contains(t.Id.Value)))
                .OrderBy(t => t.Name).ToList();
            return new
            {
                count = types.Count,
                types = types.Select(t =>
                {
                    var cs = t.GetCompoundStructure();
                    return new
                    {
                        id = t.Id.Value,
                        name = t.Name,
                        widthMm = ToMm(t.Width),
                        layers = cs == null ? null : cs.GetLayers().Select(l => new
                        {
                            function = l.Function.ToString(),
                            material = l.MaterialId == ElementId.InvalidElementId ? "<yok>" : doc.GetElement(l.MaterialId)?.Name,
                            mm = ToMm(l.Width),
                        }).ToList(),
                    };
                }).ToList(),
            };
        }

        /// <summary>
        /// Var olan Basic duvar tipini çoğaltır, çekirdek (Structure) katmanını coreMm yapar; sıva vb. diğer katmanlar aynı kalır.
        /// Aynı adlı tip varsa onun çekirdeğini günceller. coreMaterial (ad) verilirse çekirdek malzemesi de değişir.
        /// </summary>
        private static object CreateWallType(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            long fromId = (long)Num(args, "fromTypeId", -1);
            string name = Str(args, "name") ?? throw new ArgumentException("'name' gerekli.");
            double coreMm = Num(args, "coreMm", -1);
            if (coreMm <= 0) throw new ArgumentException("'coreMm' gerekli (çekirdek katman kalınlığı, mm).");
            string coreMat = Str(args, "coreMaterial");

            var all = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().Where(t => t.Kind == WallKind.Basic).ToList();
            var src = all.FirstOrDefault(t => t.Id.Value == fromId) ?? throw new ArgumentException("fromTypeId bulunamadı veya Basic duvar tipi değil.");
            ElementId matId = ElementId.InvalidElementId;
            if (coreMat != null)
            {
                var m = new FilteredElementCollector(doc).OfClass(typeof(Material)).FirstOrDefault(x => Same(x.Name, coreMat))
                    ?? throw new ArgumentException("Malzeme yok: " + coreMat);
                matId = m.Id;
            }

            WallType wt; bool created;
            using (var t = new Transaction(doc, "Claude: duvar tipi " + name))
            {
                t.Start();
                wt = all.FirstOrDefault(x => Same(x.Name, name));
                created = wt == null;
                if (created) wt = (WallType)src.Duplicate(name);
                var cs = (created ? src : wt).GetCompoundStructure() ?? throw new InvalidOperationException("Tipin katman yapısı yok.");
                var layers = cs.GetLayers();
                int core = -1;
                for (int i = 0; i < layers.Count; i++) if (layers[i].Function == MaterialFunctionAssignment.Structure) { core = i; break; }
                if (core < 0) throw new InvalidOperationException("Tipte Structure (çekirdek) katmanı yok.");
                layers[core].Width = FromMm(coreMm);
                if (matId != ElementId.InvalidElementId) layers[core].MaterialId = matId;
                cs.SetLayers(layers);
                wt.SetCompoundStructure(cs);
                t.Commit();
            }
            return new
            {
                id = wt.Id.Value, name = wt.Name, created, widthMm = ToMm(wt.Width),
                layers = wt.GetCompoundStructure().GetLayers().Select(l => new { function = l.Function.ToString(), mm = ToMm(l.Width), material = doc.GetElement(l.MaterialId)?.Name }).ToList(),
            };
        }

        /// <summary>
        /// Elemanların tipini değiştirir (ChangeTypeId). Duvarlarda nonStructural:true ise "Structural" işaretini kaldırır.
        /// </summary>
        private static object ChangeType(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var ids = LongList(args, "ids");
            long typeId = (long)Num(args, "typeId", -1);
            if (ids.Count == 0 || typeId < 0) throw new ArgumentException("'ids' ve 'typeId' gerekli.");
            bool nonStructural = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("nonStructural", out var ns) && ns.ValueKind == JsonValueKind.True;
            var tid = new ElementId(typeId);
            if (!(doc.GetElement(tid) is ElementType et)) throw new ArgumentException("typeId bir tip değil.");
            int ok = 0; var errors = new List<string>();
            using (var t = new Transaction(doc, "Claude: tip değiştir (" + ids.Count + ")"))
            {
                t.Start();
                foreach (var id in ids)
                {
                    var e = doc.GetElement(new ElementId(id));
                    if (e == null) { errors.Add(id + ": eleman yok"); continue; }
                    try
                    {
                        if (e.GetTypeId() != tid) e.ChangeTypeId(tid);
                        if (nonStructural && e is Wall w)
                        {
                            var p = w.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT);
                            if (p != null && !p.IsReadOnly) p.Set(0);
                        }
                        ok++;
                    }
                    catch (Exception ex) { if (errors.Count < 20) errors.Add(id + ": " + ex.Message); }
                }
                t.Commit();
            }
            return new { changed = ok, type = et.Name, errors, undo = "Ctrl+Z ile geri alınabilir." };
        }
    }
}
