using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    internal static partial class Commands
    {
        private const string GenericModelTemplate = @"C:\ProgramData\Autodesk\RVT 2027\Family Templates\English\Metric Generic Model.rft";

        /// <summary>
        /// Zemine yatay yazı aileleri (Generic Model + Model Text). Her yazı ayrı aile "Claude Yazı &lt;yazı&gt;".
        /// Yazı orijinde ortalı, z=0 üstünde depthMm kalınlıkta. Planlarda görünmez (sadece 3D/kesit).
        /// Yerleştirme place_family ile yapılır.
        /// </summary>
        private static object CreateTextFamilies(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            if (!args.TryGetProperty("texts", out var arr) || arr.ValueKind != JsonValueKind.Array) throw new ArgumentException("'texts' gerekli.");
            double h = FromMm(Num(args, "heightMm", 300)), depth = FromMm(Num(args, "depthMm", 2));
            string prefix = Str(args, "prefix") ?? "Claude Yazı ";
            string matName = Str(args, "material") ?? "Claude Yazı";
            var rgb = new byte[] { 60, 60, 60 };
            if (args.TryGetProperty("rgb", out var c)) rgb = new[] { (byte)c[0].GetInt32(), (byte)c[1].GetInt32(), (byte)c[2].GetInt32() };
            string outDir = Path.Combine(Log.Folder, "families"); Directory.CreateDirectory(outDir);
            var res = new List<object>(); var errs = new List<string>();
            foreach (var te in arr.EnumerateArray())
            {
                string text = te.GetString();
                if (string.IsNullOrWhiteSpace(text)) continue;
                string fname = prefix + text;
                foreach (var ch in Path.GetInvalidFileNameChars()) fname = fname.Replace(ch, '_');
                try { AileEzmeKontrol(doc, fname, args); } catch (ArgumentException ex) { errs.Add(ex.Message); continue; }
                var fdoc = app.Application.NewFamilyDocument(GenericModelTemplate);
                try
                {
                    using (var t = new Transaction(fdoc, "Claude: yazı ailesi"))
                    {
                        t.Start();
                        var baseType = new FilteredElementCollector(fdoc).OfClass(typeof(ModelTextType)).Cast<ModelTextType>().FirstOrDefault();
                        if (baseType == null) throw new InvalidOperationException("ModelTextType yok");
                        var mtt = baseType.Duplicate("Claude " + Math.Round(h * 304.8)) as ModelTextType;
                        mtt.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(h);
                        mtt.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set("Arial");
                        var sp = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                        var mt = fdoc.FamilyCreate.NewModelText(text, mtt, sp, new XYZ(0, -h / 2, 0), HorizontalAlign.Center, depth);
                        var m = new FilteredElementCollector(fdoc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(x => x.Name == matName);
                        if (m == null) { m = fdoc.GetElement(Material.Create(fdoc, matName)) as Material; if (m != null) m.Color = new Color(rgb[0], rgb[1], rgb[2]); }
                        if (m != null) mt.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.Set(m.Id);
                        if (!Bool(args, "showInPlan", false))
                            mt.SetVisibility(new FamilyElementVisibility(FamilyElementVisibilityType.Model) { IsShownInTopBottom = false });
                        var fm = fdoc.FamilyManager;
                        if (fm.CurrentType == null) fm.NewType(fname); else fm.RenameCurrentType(fname);
                        t.Commit();
                    }
                    string path = Path.Combine(outDir, fname + ".rfa");
                    fdoc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
                    fdoc.LoadFamily(doc, new OverwriteLoadOptions());
                    var fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => Same(f.Name, fname));
                    var sid = fam?.GetFamilySymbolIds().FirstOrDefault();
                    res.Add(new { text, family = fname, typeId = sid?.Value });
                }
                catch (Exception ex) { errs.Add(text + ": " + ex.Message); }
                finally { fdoc.Close(false); }
            }
            return new { created = res.Count, items = res, errors = errs };
        }
    }
}
