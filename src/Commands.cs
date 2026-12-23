using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>
    /// Claude'un çağırabildiği tüm komutlar burada.
    /// Birimler: uzunluk mm, alan m². Revit içeride feet kullanır; dönüşüm burada yapılır.
    /// Modeli değiştiren her komut tek bir Transaction'dır (Revit'te Ctrl+Z ile geri alınır).
    /// </summary>
    internal static partial class Commands
    {
        public static object Run(UIApplication app, string command, JsonElement args)
        {
            switch (command)
            {
                case "model_info": return ModelInfo(app);
                case "list_rooms": return ListRooms(app, args);
                case "count_by_category": return CountByCategory(app, args);
                case "list_elements": return ListElements(app, args);
                case "get_selection": return GetSelection(app);
                case "get_parameters": return GetParameters(app, args);
                case "list_wall_types": return ListWallTypes(app);
                case "list_cad_imports": return ListCadImports(app);
                case "get_cad_lines": return GetCadLines(app, args);
                case "create_walls": return CreateWalls(app, args);
                case "create_walls_from_cad": return CreateWallsFromCad(app, args);
                case "select_elements": return SelectElements(app, args);
                case "list_link_elements": return ListLinkElements(app, args);
                case "export_view_image": return ExportViewImage(app, args);
                case "list_types": return ListTypes(app, args);
                case "load_family": return LoadFamily(app, args);
                case "create_type": return CreateType(app, args);
                case "create_members_from_ifc": return CreateMembersFromIfc(app, args);
                case "compare_with_ifc": return CompareWithIfc(app, args);
                case "delete_ifc_members": return DeleteIfcMembers(app, args);
                case "open_view": return OpenView(app, args);
                case "create_section": return CreateSection(app, args);
                case "create_plan": return CreatePlan(app, args);
                case "create_3d_view": return args.ValueKind == JsonValueKind.Object && args.TryGetProperty("views", out _) ? Create3DViews(app, args) : Create3DView(app, args);
                case "set_view_props": return SetViewProps(app, args);
                case "temp_view": return TempView(app, args);
                case "delete_claude_views": return DeleteClaudeViews(app, args);
                case "list_views": return ListViews(app, args);
                case "set_parameters": return SetParameters(app, args);
                case "create_pipe_family": return CreatePipeFamily(app, args);
                case "create_concrete_from_ifc": return CreateConcreteFromIfc(app, args);
                case "excavate_toposolid": return ExcavateToposolid(app, args);
                case "place_image": return PlaceImage(app, args);
                case "create_toposolid": return CreateToposolid(app, args);
                case "create_topo_subdivision": return CreateTopoSubdivision(app, args);
                case "split_toposolid": return SplitToposolid(app, args);
                case "set_material_image": return SetMaterialImage(app, args);
                case "assign_materials": return AssignMaterials(app, args);
                case "export_gltf": return ExportGltf(app, args);
                case "export_dwf": return ExportDwf(app, args);
                case "hide_in_view": return HideInView(app, args);
                case "list_view_sets": return ListViewSets(app, args);
                case "create_plates_from_ifc": return CreatePlatesFromIfc(app, args);
                case "wall_type_layers": return WallTypeLayers(app, args);
                case "create_wall_type": return CreateWallType(app, args);
                case "change_type": return ChangeType(app, args);
                case "create_floor_opening": return CreateFloorOpening(app, args);
                case "set_slab_shape": return SetSlabShape(app, args);
                case "create_stairs": return CreateStairs(app, args);
                case "create_railings": return CreateRailings(app, args);
                case "create_ceilings": return CreateCeilings(app, args);
                case "delete_elements": return DeleteElements(app, args);
                case "get_locations": return GetLocations(app, args);
                case "move_elements": return MoveElements(app, args);
                case "set_wall_ends": return SetWallEnds(app, args);
                case "join_elements": return JoinElements(app, args);
                case "wall_joins": return WallJoins(app, args);
                case "create_facade_panels": return CreateFacadePanels(app, args);
                case "list_materials": return ListMaterials(app, args);
                case "set_type_material": return SetTypeMaterial(app, args);
                case "set_material_appearance": return SetMaterialAppearance(app, args);
                case "create_roof_ribs": return CreateRoofRibs(app, args);
                case "create_roof_panels": return CreateRoofPanels(app, args);
                case "view_filter": return ViewFilter(app, args);
                case "get_floor_boundary": return GetFloorBoundary(app, args);
                case "set_floor_boundary": return SetFloorBoundary(app, args);
                case "create_wall_opening": return CreateWallOpening(app, args);
                case "create_doors": return CreateDoors(app, args);
                case "place_family": return PlaceFamily(app, args);
                case "rotate_elements": return RotateElements(app, args);
                case "create_furniture_family": return CreateFurnitureFamily(app, args);
                case "create_text_families": return CreateTextFamilies(app, args);
                case "create_trenches": return CreateTrenches(app, args);
                case "create_altyapi": return CreateAltyapi(app, args);
                case "copy_3d_views": return Copy3DViews(app, args);
                case "apply_view_graphics": return ApplyViewGraphics(app, args);
                case "set_section_box": return SetSectionBox(app, args);
                case "create_extrusion_roof": return CreateExtrusionRoof(app, args);
                case "run_code": return RunCode(app, args);
                case "create_dimensions": return CreateDimensions(app, args);
                case "material_quantities": return MaterialQuantities(app, args);
                case "color_by_parameter": return ColorByParameter(app, args);
                case "tag_rooms": return TagRooms(app, args);
                case "tag_walls": return TagWalls(app, args);
                case "filter_elements": return FilterElements(app, args);
                case "check_model": return CheckModel(app, args);
                default: throw new InvalidOperationException("Bilinmeyen komut: " + command);
            }
        }

        // ------------------------------------------------------------------ okuma

        private static object ModelInfo(UIApplication app)
        {
            var a = app.Application;
            var uidoc = app.ActiveUIDocument;
            var revit = new { version = a.VersionName, subVersion = a.SubVersionNumber, build = a.VersionBuild };
            if (uidoc == null)
                return new { revit, document = (object)null, note = "Revit açık ama aktif bir proje yok." };

            var doc = uidoc.Document;
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation)
                .Select(l => new { id = l.Id.Value, name = l.Name, elevationMm = ToMm(l.Elevation) })
                .ToList();

            return new
            {
                revit,
                document = new
                {
                    title = doc.Title,
                    path = doc.PathName,
                    isFamily = doc.IsFamilyDocument,
                    isWorkshared = doc.IsWorkshared,
                    activeView = uidoc.ActiveView?.Name,
                    levels
                }
            };
        }

        private static object ListRooms(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string levelFilter = Str(args, "level");

            var rooms = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Rooms)
                .WhereElementIsNotElementType()
                .OfType<Room>()
                .Where(r => levelFilter == null || Same(r.Level?.Name, levelFilter))
                .Select(r => new
                {
                    id = r.Id.Value,
                    number = r.Number,
                    name = r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(),
                    level = r.Level?.Name,
                    areaM2 = ToM2(r.Area),
                    perimeterMm = ToMm(r.Perimeter),
                    status = r.Location == null ? "yerleştirilmemiş" : (r.Area > 0 ? "tamam" : "kapalı değil / yedekli")
                })
                .OrderBy(r => r.level).ThenBy(r => r.number, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var byLevel = rooms.GroupBy(r => r.level ?? "-")
                .Select(g => new { level = g.Key, count = g.Count(), totalAreaM2 = Math.Round(g.Sum(r => r.areaM2), 2) })
                .ToList();

            return new { count = rooms.Count, totalAreaM2 = Math.Round(rooms.Sum(r => r.areaM2), 2), byLevel, rooms };
        }

        private static object CountByCategory(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            bool includeAnnotation = Bool(args, "includeAnnotation", false);
            // Varsayılan: sadece fiziksel model elemanları (3B kutusu olan, görünüşe özel olmayan).
            bool physicalOnly = Bool(args, "physicalOnly", !includeAnnotation);

            var counts = new FilteredElementCollector(doc)
                .WhereElementIsNotElementType()
                .Where(e => e.Category != null &&
                            (includeAnnotation || e.Category.CategoryType == CategoryType.Model) &&
                            (!physicalOnly || IsPhysical(e)))
                .GroupBy(e => e.Category.Name)
                .Select(g => new { category = g.Key, count = g.Count() })
                .OrderByDescending(x => x.count)
                .ToList();

            return new { categories = counts.Count, physicalOnly, counts };
        }

        private static readonly HashSet<long> NonPhysicalCats = new HashSet<long>(
            new[] { "OST_Materials", "OST_MaterialAssets", "OST_SunPath", "OST_LegendComponents", "OST_SketchLines",
                    "OST_Cameras", "OST_ProjectInformation", "OST_Viewers", "OST_PipeSegments",
                    "OST_ProjectBasePoint", "OST_SharedBasePoint", "OST_SitePoint", "OST_RoomSeparationLines",
                    "OST_AreaSchemeLines", "OST_Lines", "OST_HVAC_Load_Space_Types", "OST_HVAC_Load_Building_Types" }
                .Select(n => Enum.TryParse(n, out BuiltInCategory b) ? (long)b : 0L)
                .Where(v => v != 0));

        private static bool IsPhysical(Element e)
        {
            var c = e.Category;
            if (c.CategoryType != CategoryType.Model) return false;
            if (NonPhysicalCats.Contains(c.Id.Value)) return false;
            if (c.Name.StartsWith("<", StringComparison.Ordinal)) return false;  // <Sketch>, <Room Separation> ...
            if (e.ViewSpecific || e is View || e is InternalOrigin || e is BasePoint) return false;
            return e.get_BoundingBox(null) != null;
        }

        private static object ListElements(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            string catName = Str(args, "category") ?? throw new ArgumentException("'category' gerekli (ör. 'Walls', 'OST_Doors' veya 'Kapılar').");
            string levelFilter = Str(args, "level");
            int limit = (int)Num(args, "limit", 200);

            // Bazı iç kategoriler (ör. OST_SWallRectOpening) Category.GetCategory ile bulunmuyor: doğrudan BuiltInCategory ile filtrele.
            Category cat = null; ElementId catId;
            if ((Enum.TryParse(catName, true, out BuiltInCategory bic0) || Enum.TryParse("OST_" + catName, true, out bic0))
                && Category.GetCategory(doc, bic0) == null)
                catId = new ElementId(bic0);
            else { cat = ResolveCategory(doc, catName); catId = cat.Id; }
            var all = new FilteredElementCollector(doc)
                .OfCategoryId(catId)
                .WhereElementIsNotElementType()
                .ToElements()
                .Where(e => levelFilter == null || Same(LevelName(doc, e), levelFilter))
                .ToList();

            return new
            {
                category = cat?.Name ?? catName,
                total = all.Count,
                shown = Math.Min(limit, all.Count),
                elements = all.Take(limit).Select(e => Brief(doc, e)).ToList()
            };
        }

        private static object GetSelection(UIApplication app)
        {
            var doc = Doc(app);
            var ids = app.ActiveUIDocument.Selection.GetElementIds();
            return new
            {
                count = ids.Count,
                elements = ids.Select(id => doc.GetElement(id)).Where(e => e != null).Select(e => Brief(doc, e)).ToList()
            };
        }

        private static object GetParameters(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            long id = (long)Num(args, "elementId", -1);
            var e = doc.GetElement(new ElementId(id)) ?? throw new ArgumentException("Eleman bulunamadı: " + id);
            bool includeType = Bool(args, "includeType", false);

            object typeParams = null;
            if (includeType)
            {
                var t = doc.GetElement(e.GetTypeId());
                if (t != null) typeParams = Params(t);
            }
            return new { element = Brief(doc, e), parameters = Params(e), typeParameters = typeParams };
        }

        private static object ListWallTypes(UIApplication app)
        {
            var doc = Doc(app);
            var defaultId = doc.GetDefaultElementTypeId(ElementTypeGroup.WallType);
            var types = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                .Select(t => new
                {
                    id = t.Id.Value,
                    name = t.Name,
                    kind = t.Kind.ToString(),
                    widthMm = t.Kind == WallKind.Basic ? SafeMm(() => t.Width) : null,
                    isDefault = t.Id == defaultId
                })
                .OrderBy(t => t.kind).ThenBy(t => t.name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            return new { count = types.Count, types };
        }

        private static object ListCadImports(UIApplication app)
        {
            var doc = Doc(app);
            var imports = new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>()
                .Select(i => new
                {
                    id = i.Id.Value,
                    file = i.Category?.Name,
                    linked = i.IsLinked,
                    currentViewOnly = i.ViewSpecific,
                    ownerView = i.ViewSpecific ? doc.GetElement(i.OwnerViewId)?.Name : null,
                    layers = i.Category == null
                        ? new List<string>()
                        : i.Category.SubCategories.Cast<Category>().Select(c => c.Name)
                            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList()
                })
                .ToList();
            return new { count = imports.Count, imports };
        }

        private static object GetCadLines(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            long id = (long)Num(args, "importId", -1);
            var imp = doc.GetElement(new ElementId(id)) as ImportInstance
                      ?? throw new ArgumentException("DWG bulunamadı (importId): " + id + ". Önce list_cad_imports çalıştırın.");
            var wanted = StrList(args, "layers");
            var wantedSet = wanted.Count > 0 ? new HashSet<string>(wanted, StringComparer.CurrentCultureIgnoreCase) : null;
            int limit = (int)Num(args, "limit", 3000);

            var opt = new Options { ComputeReferences = false, IncludeNonVisibleObjects = false };
            if (imp.ViewSpecific && doc.GetElement(imp.OwnerViewId) is View ownerView) opt.View = ownerView;

            var styleNames = new Dictionary<ElementId, string>();
            string LayerOf(GeometryObject g)
            {
                if (!styleNames.TryGetValue(g.GraphicsStyleId, out var n))
                {
                    n = (doc.GetElement(g.GraphicsStyleId) as GraphicsStyle)?.GraphicsStyleCategory?.Name ?? "(katmansız)";
                    styleNames[g.GraphicsStyleId] = n;
                }
                return n;
            }

            var lines = new Dictionary<string, List<double[]>>();
            var arcs = new Dictionary<string, List<object>>();
            var totals = new Dictionary<string, int>();
            int emitted = 0;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;

            void Grow(double x, double y)
            {
                if (x < minX) minX = x; if (y < minY) minY = y;
                if (x > maxX) maxX = x; if (y > maxY) maxY = y;
            }

            void AddSeg(string layer, XYZ p, XYZ q)
            {
                totals[layer] = totals.TryGetValue(layer, out var c) ? c + 1 : 1;
                double x1 = ToMm(p.X), y1 = ToMm(p.Y), x2 = ToMm(q.X), y2 = ToMm(q.Y);
                Grow(x1, y1); Grow(x2, y2);
                if (emitted >= limit) return;
                if (!lines.TryGetValue(layer, out var list)) lines[layer] = list = new List<double[]>();
                list.Add(new[] { x1, y1, x2, y2 });
                emitted++;
            }

            void Walk(IEnumerable<GeometryObject> objs)
            {
                if (objs == null) return;
                foreach (var g in objs)
                {
                    if (g is GeometryInstance gi) { Walk(gi.GetInstanceGeometry()); continue; }
                    string layer = LayerOf(g);
                    if (wantedSet != null && !wantedSet.Contains(layer)) continue;

                    if (g is Line ln && ln.IsBound)
                    {
                        AddSeg(layer, ln.GetEndPoint(0), ln.GetEndPoint(1));
                    }
                    else if (g is PolyLine pl)
                    {
                        var pts = pl.GetCoordinates();
                        for (int k = 0; k + 1 < pts.Count; k++) AddSeg(layer, pts[k], pts[k + 1]);
                    }
                    else if (g is Arc arc)
                    {
                        totals[layer] = totals.TryGetValue(layer, out var c) ? c + 1 : 1;
                        if (emitted >= limit) continue;
                        if (!arcs.TryGetValue(layer, out var al)) arcs[layer] = al = new List<object>();
                        var cen = arc.Center;
                        if (arc.IsBound)
                        {
                            var s = arc.GetEndPoint(0); var e = arc.GetEndPoint(1);
                            al.Add(new { center = new[] { ToMm(cen.X), ToMm(cen.Y) }, radiusMm = ToMm(arc.Radius),
                                         start = new[] { ToMm(s.X), ToMm(s.Y) }, end = new[] { ToMm(e.X), ToMm(e.Y) } });
                        }
                        else
                        {
                            al.Add(new { center = new[] { ToMm(cen.X), ToMm(cen.Y) }, radiusMm = ToMm(arc.Radius), circle = true });
                        }
                        emitted++;
                    }
                }
            }

            Walk(imp.get_Geometry(opt));

            int total = totals.Values.Sum();
            return new
            {
                file = imp.Category?.Name,
                units = "mm (proje koordinatları)",
                totalByLayer = totals.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                total,
                returned = emitted,
                truncated = total > emitted,
                bounds = total == 0 ? null : new { minX, minY, maxX, maxY },
                lines,
                arcs
            };
        }

        // ------------------------------------------------------------------ değiştirme

        private static object CreateWalls(UIApplication app, JsonElement args)
        {
            var doc = Doc(app);
            var level = ResolveLevel(doc, Str(args, "level"));
            double heightMm = Num(args, "heightMm", 3000);
            double baseOffsetMm = Num(args, "baseOffsetMm", 0);
            bool structural = Bool(args, "structural", false);

            ElementId typeId;
            string typeArg = Str(args, "wallTypeId");
            if (typeArg != null)
            {
                typeId = new ElementId(long.Parse(typeArg, CultureInfo.InvariantCulture));
                if (!(doc.GetElement(typeId) is WallType)) throw new ArgumentException("Duvar tipi bulunamadı: " + typeArg + ". list_wall_types ile kontrol edin.");
            }
            else typeId = doc.GetDefaultElementTypeId(ElementTypeGroup.WallType);

            var segments = Segments(args, "segments");
            if (segments.Count == 0) throw new ArgumentException("'segments' boş. Biçim: [[x1,y1,x2,y2], ...] (mm).");

            double tol = app.Application.ShortCurveTolerance;
            double z = level.Elevation;
            var created = new List<long>();
            var skipped = new List<object>();
            var catcher = new FailureCatcher();

            using (var t = new Transaction(doc, "Claude: " + segments.Count + " duvar"))
            {
                var fho = t.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(catcher);
                t.SetFailureHandlingOptions(fho);
                t.Start();

                for (int i = 0; i < segments.Count; i++)
                {
                    var s = segments[i];
                    var p = new XYZ(FromMm(s[0]), FromMm(s[1]), z);
                    var q = new XYZ(FromMm(s[2]), FromMm(s[3]), z);
                    if (p.DistanceTo(q) < tol) { skipped.Add(new { index = i, reason = "çok kısa" }); continue; }
                    try
                    {
                        var w = Wall.Create(doc, Line.CreateBound(p, q), typeId, level.Id, FromMm(heightMm), FromMm(baseOffsetMm), false, structural);
                        created.Add(w.Id.Value);
                    }
                    catch (Exception ex)
                    {
                        skipped.Add(new { index = i, reason = ex.Message });
                    }
                }

                var status = t.Commit();
                if (status != TransactionStatus.Committed)
                    return new { ok = false, message = "Revit işlemi geri aldı; hiçbir duvar oluşturulmadı.", errors = catcher.Errors, warnings = catcher.Warnings };
            }

            return new
            {
                created = created.Count,
                ids = created,
                skipped,
                warnings = catcher.Warnings.Distinct().ToList(),
                level = level.Name,
                wallType = doc.GetElement(typeId)?.Name,
                undo = "Revit'te Ctrl+Z ile geri alınabilir."
            };
        }

        private static object SelectElements(UIApplication app, JsonElement args)
        {
            var uidoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");
            var doc = uidoc.Document;
            var ids = LongList(args, "ids").Select(v => new ElementId(v)).Where(i => doc.GetElement(i) != null).ToList();
            uidoc.Selection.SetElementIds(ids);
            if (Bool(args, "zoom", false) && ids.Count > 0) uidoc.ShowElements(ids);
            return new { selected = ids.Count };
        }

        /// <summary>Uyarıları toplar ve Revit'in modal pencere açmasını engeller; hata olursa işlemi geri alır.</summary>
        private class FailureCatcher : IFailuresPreprocessor
        {
            public readonly List<string> Warnings = new List<string>();
            public readonly List<string> Errors = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor fa)
            {
                bool hasError = false;
                foreach (var f in fa.GetFailureMessages())
                {
                    if (f.GetSeverity() == FailureSeverity.Warning)
                    {
                        Warnings.Add(f.GetDescriptionText());
                        fa.DeleteWarning(f);
                    }
                    else
                    {
                        Errors.Add(f.GetDescriptionText());
                        hasError = true;
                    }
                }
                return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        // ------------------------------------------------------------------ yardımcılar

        private static Document Doc(UIApplication app) =>
            app.ActiveUIDocument?.Document ?? throw new InvalidOperationException("Revit'te açık bir proje yok.");

        private static double ToMm(double ft) => Math.Round(UnitUtils.ConvertFromInternalUnits(ft, UnitTypeId.Millimeters), 1);
        private static double FromMm(double mm) => UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);
        private static double ToM2(double sqft) => Math.Round(UnitUtils.ConvertFromInternalUnits(sqft, UnitTypeId.SquareMeters), 2);

        private static double? SafeMm(Func<double> f)
        {
            try { return ToMm(f()); } catch { return null; }
        }

        private static bool Same(string a, string b) =>
            a != null && b != null && string.Equals(a.Trim(), b.Trim(), StringComparison.CurrentCultureIgnoreCase);

        private static string LevelName(Document doc, Element e)
        {
            var id = e.LevelId;
            if (id == null || id == ElementId.InvalidElementId) return null;
            return doc.GetElement(id)?.Name;
        }

        private static object Brief(Document doc, Element e)
        {
            string typeName = null;
            var tid = e.GetTypeId();
            if (tid != null && tid != ElementId.InvalidElementId) typeName = doc.GetElement(tid)?.Name;
            return new { id = e.Id.Value, category = e.Category?.Name, name = e.Name, type = typeName, level = LevelName(doc, e) };
        }

        private static List<object> Params(Element e) =>
            e.Parameters.Cast<Parameter>()
                .Where(p => p.Definition != null)
                .OrderBy(p => p.Definition.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => (object)new { name = p.Definition.Name, value = ParamValue(p), readOnly = p.IsReadOnly })
                .ToList();

        private static string ParamValue(Parameter p)
        {
            if (!p.HasValue) return null;
            switch (p.StorageType)
            {
                case StorageType.String: return p.AsString();
                case StorageType.ElementId: return p.AsValueString() ?? p.AsElementId().Value.ToString(CultureInfo.InvariantCulture);
                case StorageType.Double: return p.AsValueString() ?? p.AsDouble().ToString(CultureInfo.InvariantCulture);
                case StorageType.Integer: return p.AsValueString() ?? p.AsInteger().ToString(CultureInfo.InvariantCulture);
                default: return null;
            }
        }

        private static Category ResolveCategory(Document doc, string name)
        {
            if (Enum.TryParse(name, true, out BuiltInCategory bic) || Enum.TryParse("OST_" + name, true, out bic))
            {
                var c = Category.GetCategory(doc, bic);
                if (c != null) return c;
            }
            foreach (Category c in doc.Settings.Categories)
                if (Same(c.Name, name)) return c;
            throw new ArgumentException("Kategori bulunamadı: " + name + ". count_by_category çıktısındaki adlardan birini kullanın.");
        }

        private static Level ResolveLevel(Document doc, string arg)
        {
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            if (arg == null)
                throw new ArgumentException("'level' gerekli. Mevcut katlar: " + string.Join(", ", levels.Select(l => l.Name)));
            if (long.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lid))
            {
                var byId = levels.FirstOrDefault(l => l.Id.Value == lid);
                if (byId != null) return byId;
            }
            return levels.FirstOrDefault(l => Same(l.Name, arg))
                   ?? throw new ArgumentException("Kat bulunamadı: " + arg + ". Mevcut katlar: " + string.Join(", ", levels.Select(l => l.Name)));
        }

        // --- JSON argüman okuma

        private static string Str(JsonElement a, string key)
        {
            if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(key, out var v)) return null;
            if (v.ValueKind == JsonValueKind.String) { var s = v.GetString(); return string.IsNullOrWhiteSpace(s) ? null : s; }
            if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
            return null;
        }

        private static double Num(JsonElement a, string key, double def)
        {
            if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(key, out var v)) return def;
            if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
            if (v.ValueKind == JsonValueKind.String &&
                double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
            return def;
        }

        private static bool Bool(JsonElement a, string key, bool def)
        {
            if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(key, out var v)) return def;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            return def;
        }

        private static List<string> StrList(JsonElement a, string key)
        {
            var list = new List<string>();
            if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array)
                foreach (var x in v.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String) list.Add(x.GetString());
            return list;
        }

        private static List<long> LongList(JsonElement a, string key)
        {
            var list = new List<long>();
            if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array)
                foreach (var x in v.EnumerateArray())
                {
                    if (x.ValueKind == JsonValueKind.Number && x.TryGetInt64(out var n)) list.Add(n);
                    else if (x.ValueKind == JsonValueKind.String && long.TryParse(x.GetString(), out var m)) list.Add(m);
                }
            return list;
        }

        /// <summary>[[x1,y1,x2,y2],...] veya [{x1,y1,x2,y2},...] kabul eder.</summary>
        private static List<double[]> Segments(JsonElement a, string key)
        {
            var list = new List<double[]>();
            if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array) return list;
            foreach (var s in v.EnumerateArray())
            {
                if (s.ValueKind == JsonValueKind.Array)
                {
                    var n = s.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetDouble()).ToArray();
                    if (n.Length != 4) throw new ArgumentException("Her parça 4 sayı olmalı: [x1,y1,x2,y2]");
                    list.Add(n);
                }
                else if (s.ValueKind == JsonValueKind.Object)
                {
                    list.Add(new[] { Num(s, "x1", double.NaN), Num(s, "y1", double.NaN), Num(s, "x2", double.NaN), Num(s, "y2", double.NaN) });
                    if (list[list.Count - 1].Any(double.IsNaN)) throw new ArgumentException("Parçada x1,y1,x2,y2 eksik.");
                }
            }
            return list;
        }
    }
}
