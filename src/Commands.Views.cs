using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>Bağlı modelleri okuma ve görünüş resmi alma (ikisi de modeli değiştirmez).</summary>
    internal static partial class Commands
    {
        /// <summary>Bağlı RVT'lerdeki (ör. IFC'den gelen) elemanlar; konumlar ana projenin koordinatında, mm.</summary>
        private static object ListLinkElements(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var cat = ResolveCategory(doc, Str(args, "category") ?? throw new ArgumentException("'category' gerekli, ör. 'StructuralColumns'."));
            string linkArg = Str(args, "link");
            int limit = (int)Num(args, "limit", 200);
            string levelArg = Str(args, "level");
            double? zCut = levelArg != null ? ResolveLevel(doc, levelArg).Elevation * FtToMm + 1000 : (double?)null;

            var links = new List<object>();
            var items = new List<object>();
            int total = 0;
            foreach (var li in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            {
                var ld = li.GetLinkDocument();
                if (ld == null) { links.Add(new { name = li.Name, loaded = false }); continue; }
                if (linkArg != null && ld.Title.IndexOf(linkArg, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                    li.Name.IndexOf(linkArg, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                var tf = li.GetTotalTransform();
                int n = 0;
                foreach (var e in new FilteredElementCollector(ld).OfCategoryId(cat.Id).WhereElementIsNotElementType())
                {
                    var bb = e.get_BoundingBox(null);
                    if (bb == null) continue;
                    double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
                    for (int i = 0; i < 8; i++)
                    {
                        var p = tf.OfPoint(new XYZ((i & 1) == 0 ? bb.Min.X : bb.Max.X, (i & 2) == 0 ? bb.Min.Y : bb.Max.Y, (i & 4) == 0 ? bb.Min.Z : bb.Max.Z));
                        x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z);
                        x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z);
                    }
                    if (zCut.HasValue && (z0 * FtToMm > zCut.Value || z1 * FtToMm < zCut.Value)) continue;
                    n++; total++;
                    if (items.Count >= limit) continue;
                    string typeName = null;
                    var tid = e.GetTypeId();
                    if (tid != null && tid != ElementId.InvalidElementId) typeName = ld.GetElement(tid)?.Name;
                    items.Add(new
                    {
                        id = e.Id.Value,
                        link = ld.Title,
                        type = typeName,
                        center = new[] { R((x0 + x1) / 2 * FtToMm), R((y0 + y1) / 2 * FtToMm) },
                        sizeMm = new[] { R((x1 - x0) * FtToMm), R((y1 - y0) * FtToMm) },
                        zMm = new[] { R(z0 * FtToMm), R(z1 * FtToMm) }
                    });
                }
                links.Add(new { name = ld.Title, loaded = true, count = n });
            }
            return new { category = cat.Name, units = "mm, ana proje koordinatı", links, total, returned = items.Count, truncated = total > items.Count, items };
        }

        /// <summary>
        /// Görünüşü PNG olarak kaydeder. Varsayılan: aktif görünüşün ekranda görünen kısmı.
        /// Küçük genişlik (varsayılan 1000 px) = daha az token.
        /// </summary>
        private static object ExportViewImage(UIApplication app, JsonElement args)
        {
            var uidoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");
            var doc = uidoc.Document;
            int width = (int)Math.Max(300, Math.Min(4000, Num(args, "widthPx", 1000)));
            string viewArg = Str(args, "view");
            bool fit = Bool(args, "fitView", false);

            View view = doc.ActiveView;
            if (viewArg != null)
            {
                view = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                           .FirstOrDefault(v => !v.IsTemplate && (Same(v.Name, viewArg) || v.Id.Value.ToString() == viewArg))
                       ?? throw new ArgumentException("Görünüş bulunamadı: " + viewArg);
            }

            // İstenen bölgeye yakınlaş (sadece aktif görünüşte); resimden sonra eski görünüme dön.
            UIView uiView = null;
            IList<XYZ> oldCorners = null;
            double[] zoomBox = null; // görünüş düzleminde [u0, v0, u1, v1] mm (sağ / yukarı yönleri)
            var ids = LongList(args, "elementIds");
            // Model noktaları görünüş düzlemine izdüşürülür: plan, kesit, görünüş ve (perspektif olmayan) 3D'de çalışır.
            XYZ right = view.RightDirection, up = view.UpDirection, org = view.Origin;
            double U(XYZ p) => (p - org).DotProduct(right) * FtToMm;
            double Vv(XYZ p) => (p - org).DotProduct(up) * FtToMm;
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("centerMm", out var cEl) && cEl.ValueKind == JsonValueKind.Array)
            {
                var c = cEl.EnumerateArray().Select(x => x.GetDouble()).ToArray();
                if (c.Length < 2) throw new ArgumentException("centerMm: [x, y] veya [x, y, z] (mm)");
                bool planLike = Math.Abs(view.ViewDirection.Z) > 0.99;
                if (c.Length < 3 && !planLike) throw new ArgumentException("Kesit/görünüş/3D için centerMm: [x, y, z] (mm) gerekli.");
                double z = c.Length >= 3 ? c[2] : org.Z * FtToMm;
                var p = new XYZ(c[0] / FtToMm, c[1] / FtToMm, z / FtToMm);
                double h = Num(args, "sizeMm", 6000) / 2;
                zoomBox = new[] { U(p) - h, Vv(p) - h, U(p) + h, Vv(p) + h };
            }
            else if (ids.Count > 0)
            {
                double u0 = double.MaxValue, v0 = double.MaxValue, u1 = double.MinValue, v1 = double.MinValue;
                foreach (var id in ids)
                {
                    var bb = doc.GetElement(new ElementId(id))?.get_BoundingBox(null);
                    if (bb == null) continue;
                    foreach (var x in new[] { bb.Min.X, bb.Max.X })
                        foreach (var y in new[] { bb.Min.Y, bb.Max.Y })
                            foreach (var zz in new[] { bb.Min.Z, bb.Max.Z })
                            {
                                var q = bb.Transform.OfPoint(new XYZ(x, y, zz));
                                u0 = Math.Min(u0, U(q)); u1 = Math.Max(u1, U(q));
                                v0 = Math.Min(v0, Vv(q)); v1 = Math.Max(v1, Vv(q));
                            }
                }
                if (u0 == double.MaxValue) throw new ArgumentException("elementIds: eleman bulunamadı.");
                double m = Num(args, "marginMm", 1500);
                zoomBox = new[] { u0 - m, v0 - m, u1 + m, v1 + m };
            }
            if (zoomBox != null)
            {
                if (view.Id != doc.ActiveView.Id) throw new ArgumentException("Yakınlaştırma sadece aktif görünüşte çalışır.");
                uiView = uidoc.GetOpenUIViews().FirstOrDefault(v => v.ViewId == view.Id);
                if (uiView != null)
                {
                    oldCorners = uiView.GetZoomCorners();
                    XYZ P(double u, double v) => org + right * (u / FtToMm) + up * (v / FtToMm);
                    uiView.ZoomAndCenterRectangle(P(zoomBox[0], zoomBox[1]), P(zoomBox[2], zoomBox[3]));
                    uidoc.RefreshActiveView();
                }
            }

            Directory.CreateDirectory(Log.Folder);
            string baseName = Path.Combine(Log.Folder, "view");
            foreach (var old in Directory.GetFiles(Log.Folder, "view*.png")) { try { File.Delete(old); } catch { } }

            var opt = new ImageExportOptions
            {
                FilePath = baseName,
                FitDirection = FitDirectionType.Horizontal,
                PixelSize = width,
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ImageResolution = ImageResolution.DPI_150,
                ZoomType = ZoomFitType.FitToPage
            };
            bool onScreen = view.Id == doc.ActiveView.Id && (!fit || zoomBox != null);
            if (onScreen) opt.ExportRange = ExportRange.VisibleRegionOfCurrentView;
            else
            {
                opt.ExportRange = ExportRange.SetOfViews;
                opt.SetViewsAndSheets(new List<ElementId> { view.Id });
            }
            try { doc.ExportImage(opt); }
            finally
            {
                if (uiView != null && oldCorners != null && !Bool(args, "keepZoom", false))
                {
                    try { uiView.ZoomAndCenterRectangle(oldCorners[0], oldCorners[1]); } catch { }
                }
            }

            var file = Directory.GetFiles(Log.Folder, "view*.png").OrderByDescending(File.GetLastWriteTime).FirstOrDefault()
                       ?? throw new InvalidOperationException("Resim oluşmadı.");
            return new
            {
                file, view = view.Name, widthPx = width,
                region = zoomBox != null ? "istenen bölge" : onScreen ? "ekranda görünen kısım" : "tüm görünüş",
                boxMm = zoomBox?.Select(R)
            };
        }
    }
}
