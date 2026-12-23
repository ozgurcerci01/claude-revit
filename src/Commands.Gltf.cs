using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>
    /// 3D görünüşü glTF 2.0 ikili dosyasına (.glb) aktarır (Twinmotion vb. için).
    /// Hiyerarşi: kök → kategori → eleman. Her eleman bir mesh, malzeme başına bir primitive.
    /// Birim metre, Y yukarı. Üçgen sarımı yüz normaline göre düzeltilir.
    /// Malzemeler varsayılan olarak çift taraflı; doubleSided:false ile saydam olmayanlar tek yüzlü yazılır
    /// (Godot yansıma çekerken çift taraflı yüzeyin normalini ters çeviriyor, yüzey siyah yansıyor).
    /// </summary>
    internal static partial class Commands
    {
        private static object ExportGltf(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string viewArg = Str(args, "view");
            View3D view = null;
            var views3d = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().Where(v => !v.IsTemplate).ToList();
            if (viewArg != null)
                view = views3d.FirstOrDefault(v => Same(v.Name, viewArg) || v.Id.Value.ToString() == viewArg)
                       ?? throw new ArgumentException("3D görünüş bulunamadı: " + viewArg);
            else
                view = (app.ActiveUIDocument.ActiveView as View3D) ?? views3d.FirstOrDefault(v => v.Name == "Claude - Twinmotion")
                       ?? throw new ArgumentException("Aktif görünüş 3D değil; 'view' verin.");

            string file = Str(args, "file");
            if (file == null)
            {
                var dir = Path.Combine(Log.Folder, "export");
                Directory.CreateDirectory(dir);
                file = Path.Combine(dir, Path.GetFileNameWithoutExtension(doc.PathName is { Length: > 0 } p ? p : doc.Title) + ".glb");
            }
            else Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file)));

            var exclude = new HashSet<string>(StrList(args, "excludeCategories"), StringComparer.OrdinalIgnoreCase);
            var only = new HashSet<string>(StrList(args, "onlyCategories"), StringComparer.OrdinalIgnoreCase);

            string merge = (Str(args, "merge") ?? "type").ToLowerInvariant();
            if (merge != "none" && merge != "type" && merge != "category") throw new ArgumentException("merge: none | type | category");
            int lod = (int)Num(args, "detail", -1);
            bool doubleSided = Bool(args, "doubleSided", true);
            var ctx = new GltfContext(doc, exclude, only, merge, Math.Min(lod, 15), doubleSided);
            var exporter = new CustomExporter(doc, ctx) { IncludeGeometricObjects = false, ShouldStopOnError = false };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            exporter.Export(view);
            long bytes = ctx.WriteGlb(file, doc.Title);
            return new
            {
                file, sizeMb = Math.Round(bytes / 1048576.0, 1), view = view.Name, seconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
                meshes = ctx.ElementCount, elements = ctx.CategoryCounts.Values.Sum(), merge, detail = lod, triangles = ctx.TriangleCount, materials = ctx.MaterialNames,
                categories = ctx.CategoryCounts.OrderByDescending(kv => kv.Value).Select(kv => new { kv.Key, kv.Value }),
                skipped = ctx.Skipped, flippedTriangles = ctx.Flipped, doubleSided, doubleSidedMaterials = ctx.DoubleSidedMaterials
            };
        }

        private class GltfContext : IExportContext
        {
            private const double Ft = 0.3048;
            private readonly Document _doc;
            private readonly HashSet<string> _exclude, _only;
            private readonly Stack<Transform> _tf = new();

            // malzemeler
            private readonly List<JsonObject> _mats = new();
            private readonly Dictionary<string, int> _matIndex = new();
            public List<string> MaterialNames { get; } = new();
            private int _curMat = -1;

            // eleman geçici verisi: malzeme → (pos, nrm, uv, idx)
            private class Prim { public List<float> P = new(), N = new(), T = new(); public List<uint> I = new(); }
            private Dictionary<int, Prim> _prims;
            private string _elName, _elCat;

            // çıktı
            private class MeshOut { public string Name, Cat; public List<(int mat, Prim p)> Prims; }
            private readonly List<MeshOut> _meshes = new();
            public int ElementCount => _meshes.Count;
            public long TriangleCount { get; private set; }
            public long Flipped { get; private set; }
            public int Skipped { get; private set; }
            public Dictionary<string, int> CategoryCounts { get; } = new();

            public GltfContext(Document doc, HashSet<string> exclude, HashSet<string> only, string merge, int lod, bool doubleSided)
            { _doc = doc; _exclude = exclude; _only = only; _merge = merge; _lod = lod; _doubleSided = doubleSided; _tf.Push(Transform.Identity); }

            public bool Start() => true;
            public void Finish()
            {
                foreach (var kv in _merged)
                {
                    var list = _mergedPrims[kv.Key].Where(p => p.Value.I.Count > 0).Select(p => (p.Key, p.Value)).ToList();
                    if (list.Count == 0) continue;
                    kv.Value.Prims = list;
                    kv.Value.Name += $" ({_mergedCount.GetValueOrDefault(kv.Key)})";
                    _meshes.Add(kv.Value);
                }
            }
            public bool IsCanceled() => false;
            public RenderNodeAction OnViewBegin(ViewNode node)
            {
                if (_lod >= 0) node.LevelOfDetail = _lod; // 0 kaba … 15 ince
                return RenderNodeAction.Proceed;
            }
            public void OnViewEnd(ElementId elementId) { }

            public RenderNodeAction OnElementBegin(ElementId elementId)
            {
                var e = _doc.GetElement(elementId);
                string cat = e?.Category?.Name ?? "Diğer";
                if (_exclude.Contains(cat) || (_only.Count > 0 && !_only.Contains(cat))) { Skipped++; return RenderNodeAction.Skip; }
                string type = (e != null ? _doc.GetElement(e.GetTypeId()) as ElementType : null) is ElementType et
                    ? (et.FamilyName is { Length: > 0 } fn ? fn + " - " : "") + et.Name : e?.Name ?? "";
                _elCat = cat;
                if (_merge != "none")
                {
                    // birleştirme: aynı kategori (ve tip) tek mesh; malzeme başına primitive
                    string key = _merge == "category" ? cat : cat + "|" + type;
                    if (!_merged.TryGetValue(key, out var mo))
                    {
                        mo = new MeshOut { Name = _merge == "category" ? cat : type, Cat = cat, Prims = new List<(int, Prim)>() };
                        _merged[key] = mo; _mergedPrims[key] = new Dictionary<int, Prim>();
                    }
                    _prims = _mergedPrims[key];
                    _mergeKey = key;
                    return RenderNodeAction.Proceed;
                }
                _elName = $"{type} [{elementId.Value}]";
                _prims = new Dictionary<int, Prim>();
                return RenderNodeAction.Proceed;
            }

            private readonly string _merge;
            private readonly int _lod;
            private readonly bool _doubleSided;
            public int DoubleSidedMaterials { get; private set; }
            private readonly Dictionary<string, MeshOut> _merged = new();
            private readonly Dictionary<string, Dictionary<int, Prim>> _mergedPrims = new();
            private readonly Dictionary<string, int> _mergedCount = new();
            private string _mergeKey;
            public int ElementsExported { get; private set; }

            public void OnElementEnd(ElementId elementId)
            {
                if (_prims == null) return;
                if (_merge != "none")
                {
                    if (_prims.Values.Any(p => p.I.Count > 0))
                    {
                        _mergedCount[_mergeKey] = _mergedCount.TryGetValue(_mergeKey, out var n) ? n + 1 : 1;
                        CategoryCounts[_elCat] = CategoryCounts.TryGetValue(_elCat, out var c2) ? c2 + 1 : 1;
                    }
                    _prims = null; return;
                }
                var list = _prims.Where(kv => kv.Value.I.Count > 0).Select(kv => (kv.Key, kv.Value)).ToList();
                if (list.Count > 0)
                {
                    _meshes.Add(new MeshOut { Name = _elName, Cat = _elCat, Prims = list });
                    CategoryCounts[_elCat] = CategoryCounts.TryGetValue(_elCat, out var c) ? c + 1 : 1;
                }
                _prims = null;
            }

            public RenderNodeAction OnInstanceBegin(InstanceNode node) { _tf.Push(_tf.Peek().Multiply(node.GetTransform())); return RenderNodeAction.Proceed; }
            public void OnInstanceEnd(InstanceNode node) => _tf.Pop();
            public RenderNodeAction OnLinkBegin(LinkNode node) => RenderNodeAction.Skip; // linkler (IFC vb.) aktarılmaz
            public void OnLinkEnd(LinkNode node) { }
            public RenderNodeAction OnFaceBegin(FaceNode node) => RenderNodeAction.Proceed;
            public void OnFaceEnd(FaceNode node) { }
            public void OnRPC(RPCNode node) { }
            public void OnLight(LightNode node) { }

            public void OnMaterial(MaterialNode node)
            {
                var m = node.MaterialId != ElementId.InvalidElementId ? _doc.GetElement(node.MaterialId) as Material : null;
                var col = node.Color;
                string baseName = m?.Name ?? $"Renk {col.Red:X2}{col.Green:X2}{col.Blue:X2}";
                string key = $"{node.MaterialId.Value}|{col.Red},{col.Green},{col.Blue}|{node.Transparency:F2}";
                if (!_matIndex.TryGetValue(key, out int idx))
                {
                    string name = baseName; int n = 2;
                    while (MaterialNames.Contains(name)) name = baseName + " " + n++;
                    double a = Math.Clamp(1 - node.Transparency, 0.05, 1);
                    bool metal = m != null && (m.MaterialClass?.IndexOf("Metal", StringComparison.OrdinalIgnoreCase) >= 0);
                    double rough = Math.Clamp(1 - node.Smoothness / 100.0, 0.05, 1);
                    var pbr = new JsonObject
                    {
                        ["baseColorFactor"] = new JsonArray(Lin(col.Red), Lin(col.Green), Lin(col.Blue), a),
                        ["metallicFactor"] = metal ? 0.6 : 0.0,
                        ["roughnessFactor"] = rough
                    };
                    bool two = _doubleSided || a < 0.999;   // cam iki yüzünden de görünmeli
                    var mo = new JsonObject { ["name"] = name, ["pbrMetallicRoughness"] = pbr, ["doubleSided"] = two };
                    if (a < 0.999) mo["alphaMode"] = "BLEND";
                    if (two) DoubleSidedMaterials++;
                    idx = _mats.Count; _mats.Add(mo); _matIndex[key] = idx; MaterialNames.Add(name);
                }
                _curMat = idx;
            }

            private static double Lin(byte c) { double s = c / 255.0; return Math.Round(s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4), 4); }

            public void OnPolymesh(PolymeshTopology mesh)
            {
                if (_prims == null) return;
                if (_curMat < 0) OnMaterialDefault();
                if (!_prims.TryGetValue(_curMat, out var pr)) _prims[_curMat] = pr = new Prim();
                var tf = _tf.Peek();
                var pts = mesh.GetPoints().Select(p => tf.OfPoint(p)).ToList();
                var nrm = mesh.GetNormals().Select(v => tf.OfVector(v).Normalize()).ToList();
                var uvs = mesh.GetUVs();
                var facets = mesh.GetFacets();
                var dist = mesh.DistributionOfNormals;

                void AddVertex(XYZ p, XYZ n, UV uv)
                {
                    // Revit (ft, Z yukarı) → glTF (m, Y yukarı): (x, z, -y)
                    pr.P.Add((float)(p.X * Ft)); pr.P.Add((float)(p.Z * Ft)); pr.P.Add((float)(-p.Y * Ft));
                    pr.N.Add((float)n.X); pr.N.Add((float)n.Z); pr.N.Add((float)(-n.Y));
                    pr.T.Add(uv != null ? (float)(uv.U * Ft) : 0f); pr.T.Add(uv != null ? (float)(-uv.V * Ft) : 0f);
                }

                bool perPoint = dist == DistributionOfNormals.AtEachPoint || dist == DistributionOfNormals.OnePerFace;
                uint baseIdx = (uint)(pr.P.Count / 3);
                if (perPoint)
                    for (int i = 0; i < pts.Count; i++)
                        AddVertex(pts[i], dist == DistributionOfNormals.OnePerFace ? nrm[0] : nrm[i], i < uvs.Count ? uvs[i] : null);

                for (int f = 0; f < facets.Count; f++)
                {
                    var fc = facets[f];
                    int a = fc.V1, b = fc.V2, c = fc.V3;
                    var geo = (pts[b] - pts[a]).CrossProduct(pts[c] - pts[a]);
                    XYZ refN = dist switch
                    {
                        DistributionOfNormals.AtEachPoint => nrm[a] + nrm[b] + nrm[c],
                        DistributionOfNormals.OnEachFacet => nrm[f],
                        _ => nrm[0]
                    };
                    bool flip = geo.DotProduct(refN) < 0;
                    if (flip) { (b, c) = (c, b); Flipped++; }
                    if (perPoint)
                    {
                        pr.I.Add(baseIdx + (uint)a); pr.I.Add(baseIdx + (uint)b); pr.I.Add(baseIdx + (uint)c);
                    }
                    else
                    {
                        uint s = (uint)(pr.P.Count / 3);
                        foreach (int v in new[] { a, b, c }) AddVertex(pts[v], nrm[f], v < uvs.Count ? uvs[v] : null);
                        pr.I.Add(s); pr.I.Add(s + 1); pr.I.Add(s + 2);
                    }
                    TriangleCount++;
                }
            }

            private void OnMaterialDefault()
            {
                const string key = "default";
                if (!_matIndex.TryGetValue(key, out int idx))
                {
                    idx = _mats.Count;
                    _mats.Add(new JsonObject { ["name"] = "Varsayılan", ["doubleSided"] = _doubleSided,
                        ["pbrMetallicRoughness"] = new JsonObject { ["baseColorFactor"] = new JsonArray(0.6, 0.6, 0.6, 1.0), ["metallicFactor"] = 0.0, ["roughnessFactor"] = 0.8 } });
                    _matIndex[key] = idx; MaterialNames.Add("Varsayılan");
                    if (_doubleSided) DoubleSidedMaterials++;
                }
                _curMat = idx;
            }

            /// <summary>.glb yazar, dosya boyutunu döner.</summary>
            public long WriteGlb(string path, string title)
            {
                var bin = new MemoryStream();
                var bw = new BinaryWriter(bin);
                var bufferViews = new JsonArray(); var accessors = new JsonArray(); var meshes = new JsonArray(); var nodes = new JsonArray();

                int View(long offset, long length, int? target)
                {
                    var bv = new JsonObject { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = length };
                    if (target.HasValue) bv["target"] = target.Value;
                    bufferViews.Add(bv); return bufferViews.Count - 1;
                }
                void Align() { while (bin.Length % 4 != 0) bw.Write((byte)0); }
                int FloatAcc(List<float> data, int comps, string type, bool minmax)
                {
                    Align(); long off = bin.Length;
                    foreach (var f in data) bw.Write(f);
                    var acc = new JsonObject { ["bufferView"] = View(off, data.Count * 4L, 34962), ["componentType"] = 5126, ["count"] = data.Count / comps, ["type"] = type };
                    if (minmax)
                    {
                        var mn = new JsonArray(); var mx = new JsonArray();
                        for (int k = 0; k < comps; k++)
                        {
                            float lo = float.MaxValue, hi = float.MinValue;
                            for (int i = k; i < data.Count; i += comps) { if (data[i] < lo) lo = data[i]; if (data[i] > hi) hi = data[i]; }
                            mn.Add(lo); mx.Add(hi);
                        }
                        acc["min"] = mn; acc["max"] = mx;
                    }
                    accessors.Add(acc); return accessors.Count - 1;
                }
                int IndexAcc(List<uint> data)
                {
                    Align(); long off = bin.Length;
                    foreach (var i in data) bw.Write(i);
                    accessors.Add(new JsonObject { ["bufferView"] = View(off, data.Count * 4L, 34963), ["componentType"] = 5125, ["count"] = data.Count, ["type"] = "SCALAR" });
                    return accessors.Count - 1;
                }

                var catChildren = new Dictionary<string, JsonArray>();
                foreach (var m in _meshes)
                {
                    var prims = new JsonArray();
                    foreach (var (mat, p) in m.Prims)
                    {
                        int pos = FloatAcc(p.P, 3, "VEC3", true);
                        int nor = FloatAcc(p.N, 3, "VEC3", false);
                        int uv = FloatAcc(p.T, 2, "VEC2", false);
                        int idx = IndexAcc(p.I);
                        prims.Add(new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = pos, ["NORMAL"] = nor, ["TEXCOORD_0"] = uv }, ["indices"] = idx, ["material"] = mat });
                    }
                    meshes.Add(new JsonObject { ["name"] = m.Name, ["primitives"] = prims });
                    nodes.Add(new JsonObject { ["name"] = m.Name, ["mesh"] = meshes.Count - 1 });
                    if (!catChildren.TryGetValue(m.Cat, out var ch)) catChildren[m.Cat] = ch = new JsonArray();
                    ch.Add(nodes.Count - 1);
                }
                var rootChildren = new JsonArray();
                foreach (var kv in catChildren.OrderBy(k => k.Key))
                {
                    nodes.Add(new JsonObject { ["name"] = kv.Key, ["children"] = kv.Value });
                    rootChildren.Add(nodes.Count - 1);
                }
                nodes.Add(new JsonObject { ["name"] = title, ["children"] = rootChildren });
                int root = nodes.Count - 1;
                Align();

                var gltf = new JsonObject
                {
                    ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "ClaudeRevit export_gltf" },
                    ["scene"] = 0,
                    ["scenes"] = new JsonArray(new JsonObject { ["name"] = title, ["nodes"] = new JsonArray(root) }),
                    ["nodes"] = nodes, ["meshes"] = meshes, ["materials"] = new JsonArray(_mats.Select(x => (JsonNode)x).ToArray()),
                    ["accessors"] = accessors, ["bufferViews"] = bufferViews,
                    ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bin.Length })
                };
                var json = Encoding.UTF8.GetBytes(gltf.ToJsonString());
                int jsonPad = (4 - json.Length % 4) % 4;
                long total = 12 + 8 + json.Length + jsonPad + 8 + bin.Length;
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
                using (var w = new BinaryWriter(fs))
                {
                    w.Write(0x46546C67u); w.Write(2u); w.Write((uint)total);
                    w.Write((uint)(json.Length + jsonPad)); w.Write(0x4E4F534Au); w.Write(json); for (int i = 0; i < jsonPad; i++) w.Write((byte)0x20);
                    w.Write((uint)bin.Length); w.Write(0x004E4942u); bin.Position = 0; bin.CopyTo(fs);
                }
                return total;
            }
        }
    }
}
