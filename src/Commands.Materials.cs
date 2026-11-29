using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>IFC malzemelerini (S235JR, S275JR, C30/37 ...) projede oluşturup IFC:&lt;guid&gt; elemanlarına atama.</summary>
    internal static partial class Commands
    {
        private record MatDef(string Name, bool Steel, double Fy, double Fu, double Fck, double E, double Rho);

        // EN 10025 / EN 1992 değerleri (MPa, kg/m³)
        private static readonly MatDef[] KnownMats =
        {
            new("S235JR", true, 235, 360, 0, 210000, 7850),
            new("S275JR", true, 275, 430, 0, 210000, 7850),
            new("S355JR", true, 355, 490, 0, 210000, 7850),
            new("C25/30", false, 0, 0, 25, 31000, 2500),
            new("C30/37", false, 0, 0, 30, 33000, 2500),
            new("C35/45", false, 0, 0, 35, 34000, 2500),
        };

        /// <summary>
        /// file: tools/ifc-materials.js çıktısı (guid → malzeme). extra: {guid: malzeme} ek eşleşmeler.
        /// fixFamilies (varsayılan true): "Claude ..." ailelerinde geometri malzemesini Structural Material'a bağlar.
        /// dryRun varsayılan true.
        /// </summary>
        private static object AssignMaterials(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            bool dryRun = Bool(args, "dryRun", true);
            bool fixFamilies = Bool(args, "fixFamilies", true);
            string file = Str(args, "file") ?? Path.Combine(Log.Folder, "ifc_materials.json");
            if (!File.Exists(file)) throw new FileNotFoundException("Malzeme dosyası yok (tools/ifc-materials.js ile üret): " + file);
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file));
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("extra", out var ex) && ex.ValueKind == JsonValueKind.Object)
                foreach (var pr in ex.EnumerateObject()) map[pr.Name] = pr.Value.GetString();

            // eleman → hedef malzeme adı
            var plan = new List<(Element e, string mat)>();
            var noMap = new List<long>();
            foreach (var e in new FilteredElementCollector(doc).WherePasses(IfcHostFilter()).WhereElementIsNotElementType())
            {
                var c = e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
                if (c == null || !c.StartsWith("IFC:") || e is DirectShape) continue; // DirectShape: malzeme geometride
                if (map.TryGetValue(c.Substring(4), out var m) && m != null) plan.Add((e, m));
                else noMap.Add(e.Id.Value);
            }
            var unknown = plan.Select(p => p.mat).Distinct().Where(n => !KnownMats.Any(k => k.Name == n)).ToList();
            plan = plan.Where(p => !unknown.Contains(p.mat)).ToList();
            var mats = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().ToList();
            var needed = plan.Select(p => p.mat).Distinct().ToList();

            var summary = plan.GroupBy(p => (p.mat, cat: p.e.Category?.Name ?? "?"))
                .Select(g => new { material = g.Key.mat, category = g.Key.cat, count = g.Count() }).ToList();
            var claudeFams = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
                .Where(f => f.Name.StartsWith("Claude ") && f.FamilyCategory?.Id.Value == (long)BuiltInCategory.OST_StructuralFraming).ToList();

            if (dryRun)
                return new
                {
                    dryRun = true, summary,
                    createMaterials = needed.Where(n => !mats.Any(m => m.Name == n)),
                    existingMaterials = needed.Where(n => mats.Any(m => m.Name == n)),
                    unknownMaterials = unknown, noMapCount = noMap.Count, noMapFirst = noMap.Take(10),
                    familiesToFix = fixFamilies ? claudeFams.Select(f => f.Name) : null,
                    note = "Uygulamak için dryRun:false."
                };

            var notes = new List<string>();
            // 1) aile geometrisini Structural Material'a bağla (transaction dışında olmalı)
            var famRes = new List<object>();
            if (fixFamilies)
            {
                // ailenin örneklerinde en çok kullanılan hedef malzeme (yeniden yüklemeden önce hesapla)
                var jobs = claudeFams.Select(f =>
                {
                    var symIds = f.GetFamilySymbolIds();
                    string target = plan.Where(p => p.e is FamilyInstance fi && symIds.Contains(fi.Symbol.Id))
                        .GroupBy(p => p.mat).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
                    return (id: f.Id, target);
                }).ToList();
                var planIds = plan.Select(p => (id: p.e.Id, p.mat)).ToList();
                foreach (var j in jobs)
                    if (doc.GetElement(j.id) is Family f) famRes.Add(FixFamilyMaterial(doc, f, j.target));
                // yükleme sonrası eleman nesneleri geçersiz olabilir: yeniden al
                plan = planIds.Select(p => (e: doc.GetElement(p.id), p.mat)).Where(p => p.e != null).ToList();
            }

            // 2) malzemeler + atama, tek Transaction
            var catcher = new FailureCatcher();
            int setInst = 0, same = 0; var typeRes = new List<object>(); var errors = new List<string>();
            var matIds = new Dictionary<string, ElementId>();
            using (var t = new Transaction(doc, "Claude: IFC malzemeleri"))
            {
                var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                t.Start();
                foreach (var n in needed) matIds[n] = EnsureMaterial(doc, mats, KnownMats.First(k => k.Name == n), notes).Id;

                var hostTypes = new Dictionary<ElementId, HashSet<string>>();
                foreach (var (e, m) in plan)
                {
                    var id = matIds[m];
                    if (e is Floor || e is Wall)
                    {
                        if (!hostTypes.TryGetValue(e.GetTypeId(), out var set)) hostTypes[e.GetTypeId()] = set = new HashSet<string>();
                        set.Add(m); continue;
                    }
                    var p = e.get_Parameter(BuiltInParameter.STRUCTURAL_MATERIAL_PARAM);
                    if (p == null || p.IsReadOnly)
                    {
                        p = doc.GetElement(e.GetTypeId())?.get_Parameter(BuiltInParameter.STRUCTURAL_MATERIAL_PARAM);
                        if (p == null || p.IsReadOnly) { errors.Add($"{e.Id.Value}: Structural Material yazılamıyor"); continue; }
                    }
                    if (p.AsElementId() == id) { same++; continue; }
                    p.Set(id); setInst++;
                }
                foreach (var kv in hostTypes)
                {
                    var ht = doc.GetElement(kv.Key) as HostObjAttributes;
                    if (kv.Value.Count > 1) { errors.Add($"{ht?.Name}: aynı tipte farklı malzemeler ({string.Join(",", kv.Value)}), atlandı"); continue; }
                    var cs = ht?.GetCompoundStructure();
                    if (cs == null) { errors.Add($"{ht?.Name}: katman yapısı yok"); continue; }
                    int idx = cs.StructuralMaterialIndex >= 0 ? cs.StructuralMaterialIndex : 0;
                    var id = matIds[kv.Value.First()];
                    if (cs.GetMaterialId(idx) != id) { cs.SetMaterialId(idx, id); ht.SetCompoundStructure(cs); }
                    typeRes.Add(new { type = ht.Name, material = kv.Value.First() });
                }
                if (t.Commit() != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı.", errors = catcher.Errors.Distinct().Take(10), families = famRes };
            }
            return new
            {
                materials = matIds.Select(kv => new { name = kv.Key, id = kv.Value.Value }),
                summary, instancesSet = setInst, alreadySame = same, hostTypes = typeRes,
                families = famRes, noMapCount = noMap.Count, unknownMaterials = unknown,
                errors = errors.Take(20), notes, warnings = catcher.Warnings.Distinct().Take(10),
                undo = "Malzeme ataması Ctrl+Z ile geri alınır (aile yüklemeleri ayrı adımlardır)."
            };
        }

        private static Material EnsureMaterial(Document doc, List<Material> mats, MatDef d, List<string> notes)
        {
            var m = mats.FirstOrDefault(x => x.Name == d.Name);
            if (m != null) return m;
            var baseMat = mats.FirstOrDefault(x => x.Name == (d.Steel ? "Steel ASTM A992" : "Concrete, Cast-in-Place gray"))
                       ?? mats.FirstOrDefault(x => x.Name.IndexOf(d.Steel ? "Steel" : "Concrete", StringComparison.OrdinalIgnoreCase) >= 0)
                       ?? throw new InvalidOperationException("Çoğaltılacak taban malzeme yok: " + (d.Steel ? "Steel" : "Concrete"));
            var nm = baseMat.Duplicate(d.Name);
            mats.Add(nm);

            // taşıyıcı (physical) varlık: tabanınkini kopyala, değerleri değiştir
            var basePse = doc.GetElement(baseMat.StructuralAssetId) as PropertySetElement;
            var sa = basePse?.GetStructuralAsset()?.Copy()
                     ?? new StructuralAsset(d.Name, d.Steel ? StructuralAssetClass.Metal : StructuralAssetClass.Concrete);
            sa.Name = d.Name + " (Claude)";
            double Mpa(double v) => UnitUtils.ConvertToInternalUnits(v, UnitTypeId.Megapascals);
            sa.Density = UnitUtils.ConvertToInternalUnits(d.Rho, UnitTypeId.KilogramsPerCubicMeter);
            sa.SetYoungModulus(Mpa(d.E));
            if (d.Steel) { sa.MinimumYieldStress = Mpa(d.Fy); sa.MinimumTensileStrength = Mpa(d.Fu); }
            else sa.ConcreteCompression = Mpa(d.Fck);
            try
            {
                var pse = PropertySetElement.Create(doc, sa);
                nm.SetMaterialAspectByPropertySet(MaterialAspect.Structural, pse.Id);
            }
            catch (Exception ex) { notes.Add($"{d.Name}: taşıyıcı varlık oluşturulamadı ({ex.Message}), tabanınki kullanılıyor"); }
            notes.Add($"{d.Name} oluşturuldu ({baseMat.Name} kopyası)");
            return nm;
        }

        /// <summary>Aile geometrisinin (extrusion) Material parametresini Structural Material aile parametresine bağlar, aileyi yeniden yükler.</summary>
        /// Bağlama başarısız olursa geometriye doğrudan sabit malzeme (target adı) verir.
        private static object FixFamilyMaterial(Document doc, Family fam, string target)
        {
            Document fdoc = null;
            string famName = fam.Name; // LoadFamily sonrası fam geçersiz olabilir
            try
            {
                fdoc = doc.EditFamily(fam);
                var fm = fdoc.FamilyManager;
                var matFp = fm.Parameters.Cast<FamilyParameter>().FirstOrDefault(fp =>
                    fp.Definition is InternalDefinition idf && idf.BuiltInParameter == BuiltInParameter.STRUCTURAL_MATERIAL_PARAM);
                var forms = new FilteredElementCollector(fdoc).OfClass(typeof(GenericForm)).Cast<GenericForm>().ToList();
                var mps = forms.Select(g => g.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)).Where(p => p != null).ToList();
                if (mps.Count == 0) return new { family = famName, error = "geometride Material parametresi yok" };

                ElementId FamMat()
                {
                    if (target == null) return ElementId.InvalidElementId;
                    var m = new FilteredElementCollector(fdoc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(x => x.Name == target);
                    return m?.Id ?? Material.Create(fdoc, target);
                }

                string assocError = null; var assocDetail = new List<string>();
                if (matFp != null)
                {
                    if (mps.All(p => fm.GetAssociatedFamilyParameter(p)?.Id == matFp.Id))
                        return new { family = famName, note = "zaten bağlı" };
                    var catcher = new FailureCatcher();
                    using (var t = new Transaction(fdoc, "Claude: malzeme bağla"))
                    {
                        var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(catcher); t.SetFailureHandlingOptions(fho);
                        t.Start();
                        try
                        {
                            var id = FamMat();
                            if (id != ElementId.InvalidElementId && fm.CurrentType != null) fm.Set(matFp, id);
                            foreach (var p in mps) fm.AssociateElementParameterToFamilyParameter(p, matFp);
                            if (t.Commit() != TransactionStatus.Committed) assocError = "geri alındı";
                        }
                        catch (Exception ex) { assocError = ex.Message; if (t.HasStarted() && !t.HasEnded()) t.RollBack(); }
                    }
                    assocDetail.AddRange(catcher.Errors.Distinct().Take(5));
                    if (assocError == null)
                    {
                        fdoc.LoadFamily(doc, new OverwriteLoadOptions());
                        return new { family = famName, mode = "Structural Material'a bağlandı", reloaded = true };
                    }
                }

                // yedek yol: sabit malzeme
                if (target == null) return new { family = famName, error = assocError ?? "Structural Material aile parametresi yok", detail = assocDetail };
                using (var t = new Transaction(fdoc, "Claude: sabit malzeme"))
                {
                    t.Start();
                    var id = FamMat();
                    foreach (var p in mps) if (!p.IsReadOnly) p.Set(id);
                    t.Commit();
                }
                fdoc.LoadFamily(doc, new OverwriteLoadOptions());
                return new { family = famName, mode = "sabit malzeme " + target, bindError = assocError, detail = assocDetail, reloaded = true };
            }
            catch (Exception ex) { return new { family = famName, error = ex.Message }; }
            finally { fdoc?.Close(false); }
        }
    }
}
