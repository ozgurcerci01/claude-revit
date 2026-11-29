using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Visual;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    internal static partial class Commands
    {
        private static bool PaintableAsset(Asset a)
        {
            try { return a != null && a.IsValidObject && (a.FindByName("opaque_albedo") != null || a.FindByName("generic_diffuse") != null); }
            catch { return false; }
        }

        /// set_material_appearance: material (ad), colorRgb ([r,g,b]; yoksa malzemenin Shading rengi), roughness (0–1, 0,45),
        /// dryRun (varsayılan true: sadece bugünkü görüntüyü ve kullanılacak taban görüntüyü verir).
        /// Malzemeye özel düz renkli render görüntüsü (AppearanceAsset "Claude Görünüm <ad>") oluşturur veya günceller.
        private static object SetMaterialAppearance(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string mname = Str(args, "material") ?? throw new ArgumentException("'material' gerekli.");
            var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => Same(m.Name, mname))
                      ?? throw new ArgumentException($"Malzeme yok: {mname}");
            bool dry = !args.TryGetProperty("dryRun", out var de) || de.ValueKind != JsonValueKind.False;
            double rough = Num(args, "roughness", 0.45);
            var col = mat.Color;
            if (args.TryGetProperty("colorRgb", out var ce) && ce.ValueKind == JsonValueKind.Array)
            {
                var v = ce.EnumerateArray().Select(x => x.GetInt32()).ToArray();
                col = new Color((byte)v[0], (byte)v[1], (byte)v[2]);
            }
            string aname = "Claude Görünüm " + mat.Name;
            var all = new FilteredElementCollector(doc).OfClass(typeof(AppearanceAssetElement)).Cast<AppearanceAssetElement>().ToList();
            var before = all.FirstOrDefault(x => x.Id == mat.AppearanceAssetId);
            var mine = all.FirstOrDefault(x => x.Name == aname);

            // taban: projedeki bir görüntü (çoğaltılır), yoksa Revit kitaplığı
            AppearanceAssetElement srcEl = null; Asset srcLib = null;
            if (mine == null)
            {
                var ok = all.Where(x => PaintableAsset(x.GetRenderingAsset())).ToList();
                srcEl = ok.FirstOrDefault(x => x.GetRenderingAsset().FindByName("opaque_albedo") != null) ?? ok.FirstOrDefault();
                if (srcEl == null)
                {
                    var lib = app.Application.GetAssets(AssetType.Appearance).Where(PaintableAsset).ToList();
                    srcLib = lib.FirstOrDefault(a => a.FindByName("opaque_albedo") != null) ?? lib.FirstOrDefault()
                             ?? throw new InvalidOperationException("Boyanabilir render görüntüsü bulunamadı.");
                }
            }
            string baseName = mine != null ? mine.Name : srcEl != null ? srcEl.Name : "kitaplık: " + srcLib.Name;
            if (dry)
                return new { dryRun = true, material = mat.Name, appearanceNow = before?.Name, shadingRgb = new[] { (int)mat.Color.Red, mat.Color.Green, mat.Color.Blue }, newRgb = new[] { (int)col.Red, col.Green, col.Blue }, baseAsset = baseName, candidates = all.Count };

            var done = new List<string>(); string schema = null;
            using (var t = new Transaction(doc, "Claude: malzeme görüntüsü " + mat.Name))
            {
                t.Start();
                if (mine == null)
                    mine = srcEl != null ? srcEl.Duplicate(aname) : AppearanceAssetElement.Create(doc, aname, srcLib);
                using (var scope = new AppearanceAssetEditScope(doc))
                {
                    var a = scope.Start(mine.Id);
                    schema = a.FindByName("opaque_albedo") != null ? "PrismOpaque" : "Generic";
                    // doku/kabartma bağlantılarını kaldır (düz boya)
                    for (int i = 0; i < a.Size; i++)
                    {
                        var p = a[i];
                        if (p.NumberOfConnectedProperties > 0)
                            try { p.RemoveConnectedAsset(); done.Add("bağlantı kaldırıldı: " + p.Name); } catch (Exception ex) { done.Add(p.Name + ": " + ex.Message); }
                    }
                    void SetColor(string n)
                    {
                        if (a.FindByName(n) is AssetPropertyDoubleArray4d c && !c.IsReadOnly) { c.SetValueAsColor(col); done.Add(n); }
                    }
                    void SetNum(string n, double v)
                    {
                        if (a.FindByName(n) is AssetPropertyDouble d && !d.IsReadOnly && d.IsValidValue(v)) { d.Value = v; done.Add(n); }
                    }
                    void SetOff(string n)
                    {
                        if (a.FindByName(n) is AssetPropertyBoolean b && !b.IsReadOnly) { b.Value = false; done.Add(n + " kapalı"); }
                    }
                    SetColor("opaque_albedo"); SetColor("generic_diffuse");
                    SetNum("surface_roughness", rough); SetNum("generic_glossiness", 1 - rough);
                    SetNum("generic_transparency", 0); SetNum("generic_diffuse_image_fade", 1);
                    if (a.FindByName("generic_is_metal") is AssetPropertyBoolean gm && !gm.IsReadOnly) gm.Value = false;
                    SetOff("common_Tint_toggle");
                    scope.Commit(true);
                }
                mat.AppearanceAssetId = mine.Id;
                t.Commit();
            }
            return new { dryRun = false, material = mat.Name, appearanceBefore = before?.Name, appearanceNow = mine.Name, schema, baseAsset = baseName, rgb = new[] { (int)col.Red, col.Green, col.Blue }, done, undo = "Ctrl+Z ile geri alınabilir." };
        }
    }
}
