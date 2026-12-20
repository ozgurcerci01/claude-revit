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
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("boxMm", out var bEl) && bEl.ValueKind == JsonValueKind.Array)
            {
                // Plan: [x1, y1, x2, y2] mm (proje koordinatı). Kesit/3D: [x1,y1,z1,x2,y2,z2].
                var b = bEl.EnumerateArray().Select(x => x.GetDouble()).ToArray();
                XYZ a1, a2;
                if (b.Length == 4) { double z = org.Z; a1 = new XYZ(b[0] / FtToMm, b[1] / FtToMm, z); a2 = new XYZ(b[2] / FtToMm, b[3] / FtToMm, z); }
                else if (b.Length == 6) { a1 = new XYZ(b[0] / FtToMm, b[1] / FtToMm, b[2] / FtToMm); a2 = new XYZ(b[3] / FtToMm, b[4] / FtToMm, b[5] / FtToMm); }
                else throw new ArgumentException("boxMm: plan için [x1,y1,x2,y2], diğerleri için [x1,y1,z1,x2,y2,z2] (mm)");
                zoomBox = new[] { Math.Min(U(a1), U(a2)), Math.Min(Vv(a1), Vv(a2)), Math.Max(U(a1), U(a2)), Math.Max(Vv(a1), Vv(a2)) };
            }
            else if (zoomBox != null && args.TryGetProperty("heightMm", out var hEl) && hEl.ValueKind == JsonValueKind.Number)
            {
                double cv = (zoomBox[1] + zoomBox[3]) / 2, hh = hEl.GetDouble() / 2;
                zoomBox[1] = cv - hh; zoomBox[3] = cv + hh;
            }

            // Yeni yol (varsayılan): görünüşün kırpma kutusunu geçici olarak bölgeye ayarla, tek resim al, geri al.
            // Aktif görünüş şartı yok, ekran oranına bağlı değil. screen:true eski (ekran yakınlaştırma) yolunu seçer.
            if (zoomBox != null && !Bool(args, "screen", false))
                return ExportCropped(doc, view, zoomBox, org, right, up, args);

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

        // Kırpma kutusuyla resim: TransactionGroup içinde kırp → resim → RollBack (model değişmez, geri al listesine girmez).
        private static object ExportCropped(Document doc, View view, double[] box, XYZ org, XYZ right, XYZ up, JsonElement args)
        {
            double wMm = box[2] - box[0], hMm = box[3] - box[1];
            if (wMm <= 0 || hMm <= 0) throw new ArgumentException("Bölge boş.");
            int width;
            double mmPerPx = Num(args, "mmPerPx", 0);
            if (mmPerPx > 0) width = (int)Math.Round(wMm / mmPerPx);
            else width = (int)Num(args, "widthPx", 2000);
            width = Math.Max(300, Math.Min(8000, width));
            bool hideAnn = Bool(args, "hideGrids", true);
            string outFile = Str(args, "outFile");

            Directory.CreateDirectory(Log.Folder);
            string baseName = Path.Combine(Log.Folder, "view");
            foreach (var old in Directory.GetFiles(Log.Folder, "view*.png")) { try { File.Delete(old); } catch { } }

            XYZ P(double u, double v) => org + right * (u / FtToMm) + up * (v / FtToMm);
            using (var tg = new TransactionGroup(doc, "Claude resim (geçici)"))
            {
                tg.Start();
                try
                {
                    using (var t = new Transaction(doc, "Claude resim kırpma"))
                    {
                        t.Start();
                        if (view.ViewTemplateId != ElementId.InvalidElementId) view.ViewTemplateId = ElementId.InvalidElementId;
                        var cb = view.CropBox;
                        var tr = cb.Transform; var inv = tr.Inverse;
                        var q1 = inv.OfPoint(P(box[0], box[1])); var q2 = inv.OfPoint(P(box[2], box[3]));
                        var nb = new BoundingBoxXYZ
                        {
                            Transform = tr,
                            Min = new XYZ(Math.Min(q1.X, q2.X), Math.Min(q1.Y, q2.Y), cb.Min.Z),
                            Max = new XYZ(Math.Max(q1.X, q2.X), Math.Max(q1.Y, q2.Y), cb.Max.Z)
                        };
                        view.CropBoxActive = true;
                        view.CropBox = nb;
                        // Çerçeve görünür: resimde bulunup tam kırpma alanına kesilir (dışarı taşan etiketler tuvali büyütüyordu).
                        view.CropBoxVisible = true;
                        try { view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE)?.Set(1); } catch { }
                        if (hideAnn)
                            foreach (var bic in new[] { BuiltInCategory.OST_Grids, BuiltInCategory.OST_Levels, BuiltInCategory.OST_Elev,
                                                        BuiltInCategory.OST_Sections, BuiltInCategory.OST_Callouts, BuiltInCategory.OST_ReferenceViewer })
                            {
                                var cid = new ElementId(bic);
                                try { if (view.CanCategoryBeHidden(cid)) view.SetCategoryHidden(cid, true); } catch { }
                            }
                        foreach (var cat in LongList(args, "hideCategories"))
                        {
                            try { view.SetCategoryHidden(new ElementId(cat), true); } catch { }
                        }
                        t.Commit();
                    }
                    // Kırpma alanından taşan açıklama elemanlarını (oda etiketi vb.) geçici gizle: tuvali büyütmesinler.
                    using (var t = new Transaction(doc, "Claude resim gizle"))
                    {
                        t.Start();
                        doc.Regenerate();
                        var cbx = view.CropBox; var inv2 = cbx.Transform.Inverse;
                        var gizle = new List<ElementId>();
                        foreach (var e in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType())
                        {
                            var c = e.Category; if (c == null || c.CategoryType != CategoryType.Annotation) continue;
                            var b = e.get_BoundingBox(view); if (b == null) continue;
                            var m1 = inv2.OfPoint(b.Min); var m2 = inv2.OfPoint(b.Max);
                            double ex0 = Math.Min(m1.X, m2.X), ex1 = Math.Max(m1.X, m2.X), ey0 = Math.Min(m1.Y, m2.Y), ey1 = Math.Max(m1.Y, m2.Y);
                            if (ex0 < cbx.Min.X || ex1 > cbx.Max.X || ey0 < cbx.Min.Y || ey1 > cbx.Max.Y)
                                if (e.CanBeHidden(view)) gizle.Add(e.Id);
                        }
                        if (gizle.Count > 0) try { view.HideElements(gizle); } catch { }
                        t.Commit();
                    }
                    string Export(int px)
                    {
                        foreach (var old in Directory.GetFiles(Log.Folder, "view*.png")) { try { File.Delete(old); } catch { } }
                        var opt = new ImageExportOptions
                        {
                            FilePath = baseName,
                            FitDirection = FitDirectionType.Horizontal,
                            PixelSize = px,
                            HLRandWFViewsFileType = ImageFileType.PNG,
                            ShadowViewsFileType = ImageFileType.PNG,
                            ImageResolution = ImageResolution.DPI_150,
                            ZoomType = ZoomFitType.FitToPage,
                            ExportRange = ExportRange.SetOfViews
                        };
                        opt.SetViewsAndSheets(new List<ElementId> { view.Id });
                        doc.ExportImage(opt);
                        return Directory.GetFiles(Log.Folder, "view*.png").OrderByDescending(File.GetLastWriteTime).FirstOrDefault()
                               ?? throw new InvalidOperationException("Resim oluşmadı.");
                    }
                    var f1 = Export(width);
                    var fr = FrameRect(f1);
                    if (fr != null && fr[2] - fr[0] < width * 0.97)
                    {
                        int px2 = (int)Math.Min(16000, Math.Ceiling(width * (double)width / (fr[2] - fr[0])) + 4);
                        f1 = Export(px2); fr = FrameRect(f1);
                    }
                    if (fr != null) CropPng(f1, fr, width, (int)Math.Round(width * hMm / wMm));
                }
                finally { tg.RollBack(); }
            }

            var file = Directory.GetFiles(Log.Folder, "view*.png").OrderByDescending(File.GetLastWriteTime).FirstOrDefault()
                       ?? throw new InvalidOperationException("Resim oluşmadı.");
            if (!string.IsNullOrEmpty(outFile))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile)));
                File.Copy(file, outFile, true); file = outFile;
            }
            // Pikselden modele çevirme: x = x0 + px*mmPerPx, y = y1 - py*mmPerPx (plan). Kırpma kenarındaki birkaç piksel çerçeve olabilir.
            return new
            {
                file, view = view.Name, widthPx = width, region = "kırpılmış bölge",
                boxMm = box.Select(R), mmPerPx = Math.Round(wMm / width, 3),
                note = "planda: model x = sol + px·mmPerPx, model y = üst − py·mmPerPx (boxMm görünüş eksenlerinde, plan için x/y)"
            };
        }

        // Beyaz olmayan piksellerin kutusu = görünür kırpma çerçevesi (dışarısı gizlendi). [x0, y0, x1, y1] (x1/y1 hariç).
        private static int[] FrameRect(string png)
        {
            System.Windows.Media.Imaging.BitmapSource src;
            using (var fs = File.OpenRead(png))
                src = new System.Windows.Media.Imaging.FormatConvertedBitmap(
                    System.Windows.Media.Imaging.BitmapFrame.Create(fs, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad),
                    System.Windows.Media.PixelFormats.Bgra32, null, 0);
            int w = src.PixelWidth, h = src.PixelHeight, stride = w * 4;
            var px = new byte[stride * h]; src.CopyPixels(px, stride, 0);
            int x0 = w, y0 = h, x1 = -1, y1 = -1;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * stride + x * 4;
                    if (px[i] < 200 || px[i + 1] < 200 || px[i + 2] < 200)
                    { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
                }
            if (x1 < 0) return null;
            return new[] { x0, y0, x1 + 1, y1 + 1 };
        }

        // Çerçevenin içini (çizgi kalınlığı kadar içeriden) kes, istenen boyuta ölçekle, aynı dosyaya yaz.
        private static void CropPng(string png, int[] r, int outW, int outH)
        {
            System.Windows.Media.Imaging.BitmapSource src;
            using (var fs = File.OpenRead(png))
                src = System.Windows.Media.Imaging.BitmapFrame.Create(fs, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            int inset = 1;
            var rect = new System.Windows.Int32Rect(r[0] + inset, r[1] + inset, Math.Max(1, r[2] - r[0] - 2 * inset), Math.Max(1, r[3] - r[1] - 2 * inset));
            System.Windows.Media.Imaging.BitmapSource cut = new System.Windows.Media.Imaging.CroppedBitmap(src, rect);
            if (outW > 0 && outH > 0 && (rect.Width != outW || rect.Height != outH))
                cut = new System.Windows.Media.Imaging.TransformedBitmap(cut, new System.Windows.Media.ScaleTransform((double)outW / rect.Width, (double)outH / rect.Height));
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(cut));
            using (var fs = File.Create(png)) enc.Save(fs);
        }
    }
}
