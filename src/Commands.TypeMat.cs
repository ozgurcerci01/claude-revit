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
        /// list_materials: filter (ad/sınıf içinde, büyük/küçük harf duyarsız) → id, ad, sınıf. Salt okunur.
        private static object ListMaterials(UIApplication app, JsonElement args)
        {
            var doc = Doc(app); string f = Str(args, "filter");
            var mats = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                .Where(m => string.IsNullOrEmpty(f) || m.Name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0
                         || (m.MaterialClass ?? "").IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(m => m.Name).ToList();
            return new { count = mats.Count, materials = mats.Take(200).Select(m => new { id = m.Id.Value, name = m.Name, cls = m.MaterialClass }) };
        }

        /// set_type_material: typeId (FloorType/WallType/RoofType), newName (verilirse önce çoğaltır), material (ad).
        /// Taşıyıcı (Structure) katmanların malzemesini değiştirir (tek katmanlıysa o katman). Kalınlık değişmez.
        private static object SetTypeMaterial(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            long tid = (long)Num(args, "typeId", -1);
            var src = doc.GetElement(new ElementId(tid)) as HostObjAttributes ?? throw new ArgumentException($"{tid} bir döşeme/duvar/çatı tipi değil.");
            string mname = Str(args, "material") ?? throw new ArgumentException("'material' gerekli.");
            var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => Same(m.Name, mname))
                      ?? throw new ArgumentException($"Malzeme yok: {mname} (list_materials ile bak).");
            string newName = Str(args, "newName");
            HostObjAttributes ht; bool created = false; int changed = 0;
            using (var t = new Transaction(doc, "Claude: tip malzemesi"))
            {
                t.Start();
                ht = src;
                if (!string.IsNullOrEmpty(newName))
                {
                    var ex = new FilteredElementCollector(doc).OfClass(src.GetType()).Cast<HostObjAttributes>().FirstOrDefault(x => x.Name == newName);
                    if (ex != null) ht = ex; else { ht = (HostObjAttributes)src.Duplicate(newName); created = true; }
                }
                var cs = ht.GetCompoundStructure() ?? throw new InvalidOperationException("Tipin katman yapısı yok.");
                var layers = cs.GetLayers();
                for (int i = 0; i < layers.Count; i++)
                    if (layers.Count == 1 || layers[i].Function == MaterialFunctionAssignment.Structure) { cs.SetMaterialId(i, mat.Id); changed++; }
                ht.SetCompoundStructure(cs);
                t.Commit();
            }
            return new { typeId = ht.Id.Value, typeName = ht.Name, created, material = mat.Name, layersChanged = changed, undo = "Ctrl+Z ile geri alınabilir." };
        }

        /// Kategori adı, alt kategori adı (ör. "Plates") veya BuiltInCategory adı (ör. "OST_StructConnectionPlates") → id.
        private static ElementId CategoryIdByName(Document doc, string cn)
        {
            var tops = doc.Settings.Categories.Cast<Category>().ToList();
            var c = tops.FirstOrDefault(x => Same(x.Name, cn) || Same(((BuiltInCategory)x.Id.Value).ToString(), cn))
                ?? tops.SelectMany(x => x.SubCategories.Cast<Category>()).FirstOrDefault(x => Same(((BuiltInCategory)x.Id.Value).ToString(), cn));
            if (c == null && Enum.TryParse<BuiltInCategory>(cn, true, out var bic)) c = Category.GetCategory(doc, bic);
            if (c == null && Same(cn, "Plates")) c = Category.GetCategory(doc, BuiltInCategory.OST_StructConnectionPlates);
            c = c ?? tops.SelectMany(x => x.SubCategories.Cast<Category>()).FirstOrDefault(x => Same(x.Name, cn));
            return c?.Id ?? throw new ArgumentException("Kategori yok: " + cn);
        }

        private static List<ElementId> FilterCategoryIds(Document doc, List<string> names)
        {
            var ok = new HashSet<long>(ParameterFilterUtilities.GetAllFilterableCategories().Select(x => x.Value));
            var ids = new List<ElementId>();
            foreach (var n in names)
            {
                var id = CategoryIdByName(doc, n);
                if (!ok.Contains(id.Value)) throw new ArgumentException("Bu kategori görünüş filtresinde kullanılamıyor: " + n);
                if (!ids.Contains(id)) ids.Add(id);
            }
            return ids;
        }

        /// view_filter: name, categories ["Floors","Walls"...], contains (Comments içinde aranan metin),
        /// views: id listesi | "all" (filtre alabilen tüm görünüşler) | yoksa aktif görünüş; visible (varsayılan true).
        /// Filtre yoksa oluşturur, görünüşe ekler, görünürlüğü ayarlar. Aç/kapa için visible:false/true ile tekrar çağır.
        private static object ViewFilter(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string name = Str(args, "name") ?? throw new ArgumentException("'name' gerekli.");
            bool visible = Bool(args, "visible", true);
            var catNames = StrList(args, "categories");
            string contains = Str(args, "contains");
            var views = new List<View>(); var skipped = new List<string>();
            bool all = args.TryGetProperty("views", out var ve) && ve.ValueKind == JsonValueKind.String && Same(ve.GetString(), "all");
            if (all)
                views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                    .Where(v => !v.IsTemplate && v.AreGraphicsOverridesAllowed() &&
                        (v.ViewType == ViewType.ThreeD || v.ViewType == ViewType.FloorPlan || v.ViewType == ViewType.CeilingPlan || v.ViewType == ViewType.Section
                         || v.ViewType == ViewType.Elevation || v.ViewType == ViewType.EngineeringPlan)).ToList();
            else
            {
                var ids = LongList(args, "views");
                if (ids.Count == 0) views.Add(app.ActiveUIDocument.ActiveView);
                else views = ids.Select(i => doc.GetElement(new ElementId(i)) as View).Where(v => v != null).ToList();
            }
            var baska = views.Where(v => !v.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            if (baska.Count > 0 && !Bool(args, "force", false))
                throw new ArgumentException(baska.Count + " görünüş kullanıcının (" + string.Join(", ", baska.Take(5).Select(v => v.Name)) + "); onay alıp force:true ver.");
            ParameterFilterElement pf; bool created = false; int added = 0, set = 0, catsAdded = 0;
            using (var t = new Transaction(doc, "Claude: görünüş filtresi " + name))
            {
                t.Start();
                pf = new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)).Cast<ParameterFilterElement>().FirstOrDefault(x => x.Name == name);
                if (pf == null)
                {
                    if (catNames.Count == 0 || string.IsNullOrEmpty(contains)) throw new ArgumentException("Yeni filtre için 'categories' ve 'contains' gerekli.");
                    var cats = FilterCategoryIds(doc, catNames);
                    var rule = ParameterFilterRuleFactory.CreateContainsRule(new ElementId(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS), contains);
                    pf = ParameterFilterElement.Create(doc, name, cats, new ElementParameterFilter(rule));
                    created = true;
                }
                else if (catNames.Count > 0)
                {
                    // var olan filtreye kategori ekle (mevcutlar korunur)
                    var have = pf.GetCategories().ToList();
                    var more = FilterCategoryIds(doc, catNames).Where(c => !have.Contains(c)).ToList();
                    if (more.Count > 0) { pf.SetCategories(have.Concat(more).ToList()); catsAdded = more.Count; }
                }
                foreach (var v in views)
                {
                    try
                    {
                        if (v.ViewTemplateId != ElementId.InvalidElementId) { skipped.Add(v.Name + " (şablon kontrolünde)"); continue; }
                        if (!v.GetFilters().Contains(pf.Id)) { v.AddFilter(pf.Id); added++; }
                        v.SetFilterVisibility(pf.Id, visible); set++;
                    }
                    catch (Exception ex) { skipped.Add(v.Name + ": " + ex.Message); }
                }
                t.Commit();
            }
            return new { filterId = pf.Id.Value, name, created, categoriesAdded = catsAdded, views = views.Count, addedTo = added, visibilitySet = set, visible, skipped = skipped.Take(10), skippedCount = skipped.Count };
        }
    }
}
