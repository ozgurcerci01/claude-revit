using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>Kodla aile üretme: şablondan boru (CHS) / dolu çubuk kesitli taşıyıcı kiriş ailesi.</summary>
    internal static partial class Commands
    {
        private const string FramingTemplate =
            @"C:\ProgramData\Autodesk\RVT 2027\Family Templates\English\Metric Structural Framing - Beams and Braces.rft";

        /// <summary>
        /// pipes: [{ name:"CHS139.7X5.0", d:139.7, t:5 }, ...]  (t yoksa veya t >= d/2 ise dolu çubuk).
        /// Her biri için ayrı aile (familyPrefix + name), tek tip (name). Uzunluk Member Left/Right referans düzlemlerine kilitli.
        /// .rfa dosyaları Log.Folder\families altına kaydedilir ve projeye yüklenir.
        /// </summary>
        private static object CreatePipeFamily(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            if (doc.IsFamilyDocument) throw new InvalidOperationException("Aktif belge bir proje olmalı.");
            string template = Str(args, "template") ?? FramingTemplate;
            if (!File.Exists(template)) throw new ArgumentException("Şablon yok: " + template);
            string prefix = Str(args, "familyPrefix") ?? "Claude Boru ";
            string outDir = Str(args, "outDir") ?? Path.Combine(Log.Folder, "families");
            Directory.CreateDirectory(outDir);

            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("pipes", out var pa) || pa.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("'pipes' gerekli: [{ \"name\":\"CHS139.7X5.0\", \"d\":139.7, \"t\":5 }]");

            var results = new List<object>();
            foreach (var p in pa.EnumerateArray())
            {
                string name = Str(p, "name") ?? throw new ArgumentException("pipes[].name gerekli");
                string shape = (Str(p, "shape") ?? "pipe").ToUpperInvariant();
                double dMm = Num(p, "d", 0), tMm = Num(p, "t", 0), hMm = Num(p, "h", 0), bMm = Num(p, "b", 0);
                bool concrete = Same(Str(p, "material") ?? "steel", "concrete");
                if (shape == "L") { if (hMm <= 0 || tMm <= 0) throw new ArgumentException(name + ": L için 'h', 't' (ve isteğe bağlı 'b') gerekli"); if (bMm <= 0) bMm = hMm; }
                else if (shape == "RECT") { if (hMm <= 0 || bMm <= 0) throw new ArgumentException(name + ": RECT için 'h' (yükseklik) ve 'b' (genişlik) gerekli"); }
                else if (dMm <= 0) throw new ArgumentException(name + ": 'd' (dış çap, mm) gerekli");
                try { AileEzmeKontrol(doc, prefix + name, args); results.Add(BuildPipeFamily(app, doc, template, prefix + name, name, dMm, tMm, outDir, shape, hMm, bMm, concrete)); }
                catch (Exception ex) { Log.Write("create_pipe_family " + name + ": " + ex); results.Add(new { name, error = ex.Message }); }
            }
            return new { results, note = "create_members_from_ifc map'ine tip id'lerini verin." };
        }

        private static object BuildPipeFamily(UIApplication app, Document doc, string template, string famName, string typeName,
                                              double dMm, double tMm, string outDir, string shape = "PIPE", double hMm = 0, double bMm = 0, bool concrete = false)
        {
            var fdoc = app.Application.NewFamilyDocument(template);
            var notes = new List<string>();
            try
            {
                // Uzunluk düzlemleri: normali X olan referans düzlemleri
                var rps = new FilteredElementCollector(fdoc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().ToList();
                var xPlanes = rps.Where(r => Math.Abs(r.Normal.X) > 0.999).ToList();
                double X(ReferencePlane r) => r.GetPlane().Origin.X;
                var left = xPlanes.FirstOrDefault(r => r.Name.IndexOf("Left", StringComparison.OrdinalIgnoreCase) >= 0 && r.Name.IndexOf("Center", StringComparison.OrdinalIgnoreCase) < 0)
                           ?? xPlanes.OrderBy(X).FirstOrDefault();
                var right = xPlanes.FirstOrDefault(r => r.Name.IndexOf("Right", StringComparison.OrdinalIgnoreCase) >= 0 && r.Name.IndexOf("Center", StringComparison.OrdinalIgnoreCase) < 0)
                            ?? xPlanes.OrderBy(X).LastOrDefault();
                if (left == null || right == null || left.Id == right.Id)
                    throw new InvalidOperationException("Şablonda uzunluk referans düzlemleri bulunamadı: " + string.Join(", ", rps.Select(r => r.Name)));
                if (X(left) > X(right)) { var tmp = left; left = right; right = tmp; }
                double x0 = X(left), x1 = X(right);
                notes.Add("düzlemler: " + left.Name + " / " + right.Name + ", uzunluk " + ToMm(x1 - x0) + " mm");

                var plan = new FilteredElementCollector(fdoc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .Where(v => !v.IsTemplate).OrderBy(v => v.Name.IndexOf("Ref", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 1).FirstOrDefault();
                if (plan == null) throw new InvalidOperationException("Şablonda plan görünüşü yok.");

                double r = FromMm(dMm / 2), ri = (tMm > 0 && tMm < dMm / 2) ? FromMm(dMm / 2 - tMm) : 0;
                double zc = -r; // standart çelik aileleri gibi: üst yüz referans seviyesinde

                using (var t = new Transaction(fdoc, "Claude: boru ailesi"))
                {
                    t.Start();
                    // şablondaki örnek geometriyi sil
                    var forms = new FilteredElementCollector(fdoc).OfClass(typeof(GenericForm)).ToElementIds();
                    if (forms.Count > 0) { fdoc.Delete(forms); notes.Add("şablon geometrisi silindi: " + forms.Count); }

                    var sp = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisX, new XYZ(x0, 0, 0)));
                    var prof = new CurveArrArray();
                    if (shape == "RECT")
                    {
                        // dikdörtgen: genişlik b (y = -b/2..b/2), yükseklik h (z = -h..0)
                        double h = FromMm(hMm), b = FromMm(bMm);
                        var yz = new[] { (-b / 2, -h), (b / 2, -h), (b / 2, 0.0), (-b / 2, 0.0) };
                        var ca = new CurveArray();
                        for (int i = 0; i < 4; i++)
                            ca.Append(Line.CreateBound(new XYZ(x0, yz[i].Item1, yz[i].Item2), new XYZ(x0, yz[(i + 1) % 4].Item1, yz[(i + 1) % 4].Item2)));
                        prof.Append(ca);
                    }
                    else if (shape == "L")
                    {
                        // L: düşey kol -y tarafında (yükseklik h, z = -h..0), yatay kol altta (genişlik b, y = -b/2..b/2)
                        double h = FromMm(hMm), b = FromMm(bMm), th = FromMm(tMm);
                        var yz = new[] { (-b / 2, -h), (b / 2, -h), (b / 2, -h + th), (-b / 2 + th, -h + th), (-b / 2 + th, 0.0), (-b / 2, 0.0) };
                        var ca = new CurveArray();
                        for (int i = 0; i < yz.Length; i++)
                        {
                            var q0 = yz[i]; var q1 = yz[(i + 1) % yz.Length];
                            ca.Append(Line.CreateBound(new XYZ(x0, q0.Item1, q0.Item2), new XYZ(x0, q1.Item1, q1.Item2)));
                        }
                        prof.Append(ca);
                    }
                    else
                    {
                        prof.Append(Circle(x0, zc, r));
                        if (ri > 0) prof.Append(Circle(x0, zc, ri));
                    }
                    var ext = fdoc.FamilyCreate.NewExtrusion(true, prof, sp, x1 - x0);
                    fdoc.Regenerate();

                    // uç yüzleri Member Left/Right düzlemlerine kilitle (boy düzlemleri izler)
                    var opt = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
                    var faces = ext.get_Geometry(opt).OfType<Solid>().Where(s => s.Volume > 0).SelectMany(s => s.Faces.OfType<PlanarFace>()).ToList();
                    foreach (var (rp, xv) in new[] { (left, x0), (right, x1) })
                    {
                        var f = faces.FirstOrDefault(pf => Math.Abs(Math.Abs(pf.FaceNormal.X) - 1) < 1e-6 && Math.Abs(pf.Origin.X - xv) < 1e-6);
                        if (f == null) { notes.Add("uç yüzü bulunamadı: " + rp.Name); continue; }
                        var al = fdoc.FamilyCreate.NewAlignment(plan, rp.GetReference(), f.Reference);
                        al.IsLocked = true;
                    }

                    // tip adı (malzeme değeri verilebilmesi için önce tip olmalı)
                    var fm = fdoc.FamilyManager;
                    if (fm.CurrentType == null) fm.NewType(typeName);
                    else fm.RenameCurrentType(typeName);

                    // malzeme: aile parametresine bağla (varsa). Değer boşken bağlamak "regeneration failed" veriyor.
                    var matFp = fm.Parameters.Cast<FamilyParameter>().FirstOrDefault(fp =>
                        fp.Definition is InternalDefinition idf && idf.BuiltInParameter == BuiltInParameter.STRUCTURAL_MATERIAL_PARAM)
                        ?? fm.Parameters.Cast<FamilyParameter>().FirstOrDefault(fp => fp.Definition.GetDataType() == SpecTypeId.Reference.Material);
                    var extMat = ext.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                    if (matFp != null && extMat != null)
                    {
                        try
                        {
                            string mName = concrete ? "C30/37" : "S235JR";
                            var mId = new FilteredElementCollector(fdoc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => m.Name == mName)?.Id
                                      ?? Material.Create(fdoc, mName);
                            fm.Set(matFp, mId);
                            fm.AssociateElementParameterToFamilyParameter(extMat, matFp);
                            notes.Add("malzeme -> " + matFp.Definition.Name + " (" + mName + ")");
                        }
                        catch (Exception ex) { notes.Add("malzeme bağlanamadı: " + ex.Message); }
                    }
                    try { fdoc.OwnerFamily.get_Parameter(BuiltInParameter.FAMILY_STRUCT_MATERIAL_TYPE)?.Set((int)(concrete ? StructuralMaterialType.Concrete : StructuralMaterialType.Steel)); }
                    catch (Exception ex) { notes.Add("malzeme tipi: " + ex.Message); }

                    t.Commit();
                }

                string path = Path.Combine(outDir, famName + ".rfa");
                fdoc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
                var fam = fdoc.LoadFamily(doc, new OverwriteLoadOptions());
                if (fam == null)
                    fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => Same(f.Name, famName));
                return new
                {
                    family = fam?.Name ?? famName,
                    familyId = fam?.Id.Value,
                    types = fam?.GetFamilySymbolIds().Select(i => new { id = i.Value, name = doc.GetElement(i).Name }).ToList(),
                    d = dMm, t = tMm > 0 && tMm < dMm / 2 ? tMm : 0,
                    file = path,
                    notes
                };
            }
            finally { fdoc.Close(false); }
        }

        /// <summary>X = x0 düzleminde (YZ), merkez (0, zc) olan tam daire (iki yarım yay).</summary>
        private static CurveArray Circle(double x0, double zc, double r)
        {
            var ca = new CurveArray();
            ca.Append(Arc.Create(new XYZ(x0, r, zc), new XYZ(x0, -r, zc), new XYZ(x0, 0, zc + r)));
            ca.Append(Arc.Create(new XYZ(x0, -r, zc), new XYZ(x0, r, zc), new XYZ(x0, 0, zc - r)));
            return ca;
        }
    }
}
