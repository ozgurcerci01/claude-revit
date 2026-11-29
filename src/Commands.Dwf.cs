using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>
    /// export_dwf: 3D görünüşü 3D DWFx dosyasına aktarır (Autodesk Viewer'a yüklemek için; .rvt yüklemesi
    /// sadece Publish Settings'teki paftaları getiriyordu, 20 Kasım). list_view_sets: proje view/sheet setleri (salt okunur).
    /// </summary>
    internal static partial class Commands
    {
        private static object ExportDwf(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            // views: birden fazla görünüş (ad/id) → tek DWFx; Viewer'da "Görünümler" listesinde ayrı ayrı çıkar.
            var names = StrList(args, "views");
            if (names.Count == 0) names.Add(Str(args, "view") ?? "{3D}");
            var all = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
            var views = names.Select(n => all.FirstOrDefault(v => Same(v.Name, n) || v.Id.Value.ToString() == n)
                ?? throw new ArgumentException("Görünüş bulunamadı: " + n)).ToList();
            var view = views[0];

            string dir = Path.Combine(Log.Folder, "export");
            Directory.CreateDirectory(dir);
            string name = Str(args, "name") ?? (Path.GetFileNameWithoutExtension(doc.PathName is { Length: > 0 } p ? p : doc.Title) + " 3D");
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');

            var opt = new DWFXExportOptions
            {
                ExportObjectData = true,
                ExportTexture = true,
                MergedViews = true,
                CropBoxVisible = false,
            };
            var set = new ViewSet();
            foreach (var vv in views) set.Insert(vv);
            // Revit: "Exporting to DWF/DWFX requires that document is modifiable" → açık transaction içinde aktar, sonra geri al.
            bool ok;
            using (var t = new Transaction(doc, "Claude: DWFx dışa aktar"))
            {
                t.Start();
                ok = doc.Export(dir, name, set, opt);
                t.RollBack();
            }
            if (!ok) throw new InvalidOperationException("DWFx dışa aktarımı başarısız.");
            string file = Path.Combine(dir, name + ".dwfx");
            long size = File.Exists(file) ? new FileInfo(file).Length : -1;
            return new { file, views = views.Select(x => x.Name).ToList(), sizeMb = size < 0 ? (double?)null : Math.Round(size / 1048576.0, 1) };
        }

        private static object ListViewSets(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var sets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheetSet)).Cast<ViewSheetSet>()
                .Select(s => new { id = s.Id.Value, name = s.Name, count = s.Views.Size,
                    views = s.Views.Cast<View>().Take(30).Select(v => v.Name + (v is View3D ? " [3D]" : "")).ToList() }).ToList();
            return new { count = sets.Count, sets };
        }
    }
}
