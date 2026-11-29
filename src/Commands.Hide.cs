using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>
    /// hide_in_view: elemanları bir görünüşte KALICI gizler/gösterir (Revit'te "Hide in View → Elements"; DWFx'e de yansır).
    /// Seçim (hepsi VE): categories, commentsAny (Comments içinde biri geçsin), typeAny (tip/aile adında biri geçsin);
    /// sonra commentsNone/typeNone ile hariç tut; ids eklenir. Sadece "Claude - " görünüşleri (force:true hariç).
    /// </summary>
    internal static partial class Commands
    {
        private static object HideInView(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var v = Str(args, "view") != null ? FindView(doc, Str(args, "view")) : doc.ActiveView;
            if (!v.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && !Bool(args, "force", false))
                throw new ArgumentException("'" + v.Name + "' kullanıcının görünüşü; force:true gerekir.");
            if (v.ViewTemplateId != ElementId.InvalidElementId)
                throw new ArgumentException("'" + v.Name + "' görünüş şablonu kontrolünde.");
            bool unhide = Bool(args, "unhide", false);
            var cats = StrList(args, "categories"); var cAny = StrList(args, "commentsAny"); var cNone = StrList(args, "commentsNone");
            var tAny = StrList(args, "typeAny"); var tNone = StrList(args, "typeNone");
            var ids = LongList(args, "ids");
            bool anyRule = cats.Count + cAny.Count + tAny.Count > 0;

            var catIds = new HashSet<long>();
            foreach (var cn in cats)
            {
                catIds.Add(CategoryIdByName(doc, cn).Value);
            }
            bool Has(string s, List<string> list) => s != null && list.Any(x => s.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0);
            string TypeText(Element e)
            {
                var t = doc.GetElement(e.GetTypeId()) as ElementType;
                return t == null ? e.Name : (t.FamilyName + " " + t.Name);
            }

            var pick = new List<ElementId>();
            if (anyRule)
            {
                IEnumerable<Element> src = unhide
                    ? new FilteredElementCollector(doc).WhereElementIsNotElementType().Where(e => e.IsHidden(v))
                    : new FilteredElementCollector(doc, v.Id).WhereElementIsNotElementType();
                foreach (var e in src)
                {
                    if (e.Category == null) continue;
                    if (catIds.Count > 0 && !catIds.Contains(e.Category.Id.Value)) continue;
                    string com = e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
                    if (cAny.Count > 0 && !Has(com, cAny)) continue;
                    if (cNone.Count > 0 && Has(com, cNone)) continue;
                    if (tAny.Count > 0 || tNone.Count > 0)
                    {
                        string tt = TypeText(e);
                        if (tAny.Count > 0 && !Has(tt, tAny)) continue;
                        if (tNone.Count > 0 && Has(tt, tNone)) continue;
                    }
                    pick.Add(e.Id);
                }
            }
            foreach (var i in ids) pick.Add(new ElementId(i));
            pick = pick.Distinct().Where(id => { var e = doc.GetElement(id); return e != null && (unhide ? e.IsHidden(v) : e.CanBeHidden(v) && !e.IsHidden(v)); }).ToList();

            var byCat = pick.GroupBy(id => doc.GetElement(id).Category?.Name ?? "?").ToDictionary(g => g.Key, g => g.Count());
            if (pick.Count > 0 && !Bool(args, "dryRun", false))
                using (var t = new Transaction(doc, "Claude: görünüşte " + (unhide ? "göster " : "gizle ") + v.Name))
                {
                    t.Start();
                    if (unhide) v.UnhideElements(pick); else v.HideElements(pick);
                    t.Commit();
                }
            return new { view = v.Name, id = v.Id.Value, action = unhide ? "unhide" : "hide", count = pick.Count, byCategory = byCat, dryRun = Bool(args, "dryRun", false) };
        }
    }
}
