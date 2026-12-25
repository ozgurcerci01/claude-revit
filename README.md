# ClaudeRevit

**Claude ↔ Autodesk Revit 2027 bridge (MCP), written from scratch — no Autodesk MCP server.**
Lets Claude (Claude Desktop / Claude Code) read and edit a Revit model: walls, floors, doors, stairs, toposolids, views, materials, model checking, glTF/DWFx export and more. **86 tools.**

Built on a real construction project (steel + reinforced concrete commercial building) by a site engineer learning Revit, together with Claude. Every tool was tried on a live model and fixed by trial and error.

![Claude building a small office in Revit](docs/demo_build.gif)

| Rooms tagged, walls coloured by type (`tag_rooms`, `color_by_parameter`) | 3D view (`create_3d_view`) |
|---|---|
| ![plan](docs/plan.png) | ![3d](docs/d3.png) |

*Demo model built for these pictures — not project data.*

> 🇹🇷 Türkçe özet aşağıda. Tool descriptions are in Turkish (Claude understands them in any language).

## What's new in 0.4.0

**Safer editing**
- A Revit *error* during a command no longer opens a dialog and blocks the queue: the transaction is rolled back and the error text comes back in the answer. A rolled-back command is never reported as successful.
- Timeouts: a command that has not started after 120 s is **cancelled**; one that is still running returns a job number → ask with the new `job_status` tool instead of sending it again.
- Delete / overwrite guards: `delete_elements` has `dryRun` (lists the doors and openings that would go too) and needs `force` for pinned or IFC elements; `delete_ifc_members` only counts by default with `all`/`typeNames`; `delete_claude_views` needs `name`, `ids` or `all:true`; family makers need `overwrite:true` and type changes `updateType:true`; `view_filter`, `set_section_box`, `apply_view_graphics` need `force:true` on your own views.
- `click_dialog` looks for the exact button name first and refuses ambiguous matches. Connections that do not speak JSON (a web page trying the port) are closed.

**New**
- `check_model`: scans the whole model without changing it — see [below](#checking-the-model).
- `create_3d_view`: `room`, `lookAt:<id>` (faces the element, finds a free eye point), `perspective`, `highlightIds`, `clearView`, `outFile`, and `views:[…]` + `outDir` for many temporary pictures in one call (the model does not change).

  ![create_3d_view: a room at eye level](docs/room_view.png)

- `export_gltf`: `doubleSided:false` writes opaque materials single-sided (glass stays double-sided). Use it for Godot, where double-sided surfaces came out black in reflections.

**Changed behaviour:** scripts that relied on silent overwriting or on `delete_claude_views` without arguments must now pass the flags above. Dialog auto-answer rules start empty (see below).

**Tried on a real model** (steel + concrete building, 12,386 elements): `check_model` scans it in about 12 s without changing it. We compared it with our own older checker, which knows our family names: with the default rules it found 84 of the 96 known findings, with three class rules in `check_model.json` all 96. A few dozen solids (5–39 per scan) could not be intersected by Revit; the answer reports them as `geometryErrors`. A moved and a deleted chair were both reported, the deleted one as `unexpected`. `export_gltf doubleSided:false`: 52 opaque materials came out single-sided, the 2 glass ones stayed double-sided, same triangle count.

## How it works

```
Claude ──MCP stdio──> bridge/revit-bridge.js   (Node.js, zero dependencies)
       ──TCP 127.0.0.1:48884, one JSON per line {"command","args"} → {"ok","result"|"error"}──>
src/  (C# Revit add-in, net10.0-windows): TcpBridge → CommandQueue (ExternalEvent) → Commands*.cs
```
- Each command runs in **one Transaction** → one Ctrl+Z in Revit. If Revit reports an error, it is rolled back.
- Units: millimetres, m². Many editing tools default to `dryRun: true` (report first, change later).
- Listens only on localhost.

## Requirements

- Windows 10/11, **Revit 2027**
- .NET SDK 10 (`dotnet build`; Visual Studio not needed)
- Node.js 18+
- Claude Desktop or Claude Code

## Install

1. Close Revit and Claude.
2. Double-click `kur.cmd` (or `powershell -ExecutionPolicy Bypass -File kur.ps1`). It builds the add-in into `bin\`, writes `%APPDATA%\Autodesk\Revit\Addins\2027\ClaudeRevit.addin`, and adds `claude-revit` to the Claude Desktop config (backup first).
3. Open Revit → "Always Load" on the security prompt → open a project → in Claude type *"model info"*.

**Claude Code:** add to `.mcp.json`:
```json
{ "mcpServers": { "claude-revit": { "command": "node", "args": ["<path>/bridge/revit-bridge.js"] } } }
```

Direct TCP without MCP (testing): `node -e "require('./tools/rc')('model_info').then(r=>console.log(r))"`

## Checking the model

![check_model finding: the end of a lining wall (orange) stops short of the concrete wall](docs/check_model.png)

`check_model` reads the real solid geometry and reports four things:

| Rule | Finds |
|---|---|
| `clash` | elements inside each other (shared volume in litres) |
| `gap` | unfinished walls: 6–400 mm left between a wall end / top / bottom and its neighbour |
| `cover` | steel running inside a wall with less than 50 mm to the visible face (walls parallel to X or Y only) |
| `change` | everything added, deleted, moved, resized or retyped since the last accepted scan; pass `expectedIds` and the rest is marked `unexpected` |

Order of work: `action:"classes"` (which type falls in which class) → `scan` → look at the findings → `accept` (this is now the known state) → edit the model → `scan` with `expectedIds`. Use `ignore` + `reason` for findings that are right on site.

Elements are compared by class, not by family name: `concrete, wall, cladding, steel, ceiling, opening, light, sanitary, furniture, stair, envelope, filler, none`. Classes come from the category, thickness and structural material. If your types are named differently, add rules in `%LOCALAPPDATA%\ClaudeRevit\check_model.json` (all keys optional; your rules are tried first):

```json
{
  "classes": [
    { "class": "concrete", "categories": ["Walls"], "name": "shear|core" },
    { "class": "filler", "categories": ["GenericModel"], "name": "column box" },
    { "class": "none", "name": "^Temp" }
  ],
  "pairs": { "wall|steel": 3, "furniture|furniture": 0 },
  "claddingMaxMm": 60, "gapMinMm": 6, "gapMaxMm": 400, "steelCoverMm": 50, "minorMm": 6
}
```
`name` is a regular expression on the family + type name; `pairs` is the smallest shared volume (litres) to report, 0 = do not compare. Not checked: steel–steel connections, MEP, linked models, façade/roof panels.

Run `classes` first and look for types in the wrong class. In our model three rules were enough: shear walls named in another language → `concrete`, plasterboard linings thicker than 60 mm → `cladding`, windows modelled as Generic Models → `opening`.

## Dialog rules

Revit dialogs are logged and can be answered automatically. There are **no rules by default**. Add them to `%LOCALAPPDATA%\ClaudeRevit\dialog_kurallari.json`; this example saves the project when Revit reminds you:
```json
[ { "Match": "You have not saved your project recently", "Result": 1001, "Note": "save the project" } ]
```

## Adding a tool

1. Add a `case "my_tool":` and a method in a `src/Commands*.cs` file.
2. Add an entry with the same name to `TOOLS` in `bridge/revit-bridge.js`.
3. Rebuild with Revit closed: `dotnet build src\ClaudeRevit.csproj -c Release -o bin`, restart Claude.

## Lessons learned (Revit API gotchas)

- Moving a wall end: joined corners pull it back → disallow joins at that end first, then check neighbours.
- Changing a wall type keeps one core face fixed → the wall shifts; move it back to its axis.
- Growing a wall into an adjacent element via parameters is silently reverted: change top → middle → bottom in order and verify.
- A door cannot be hosted in a lintel/bond-beam wall ("Can't cut instance") → infill wall in the opening, host the door there.
- Editing the boundary of a *structural* floor sketch crashed Revit → delete and recreate instead.
- Extrusion roof: Level Offset does not move geometry.
- A new `Material.Create` needs an appearance asset, otherwise renders/glTF come out dark.
- Long jobs (family load, DWF, glb) can exceed the 120 s timeout but still finish — ask `job_status`, do not resend.
- `System.Text.Json` ignores public *fields*: use properties, or the file is written as `[{}]`.
- `ReferenceIntersector` does not work in perspective views → use an isometric 3D view without a section box for the rays.
- To answer a Revit *error* without a dialog, use `FailuresProcessing`: `SetClearAfterRollback(true)` + `SetForcedModalHandling(false)`, then `ProceedWithRollBack` — and tell the caller, because `Commit()` does not throw.
- `blender -b` does not load the OptiX preference: enable the GPU in the script.

## Folder

| | |
|---|---|
| `src/` | C# add-in |
| `bridge/revit-bridge.js` | MCP server (tool list) |
| `tools/rc.js` | direct TCP client |
| `tools/dxf-summary.js`, `dxf-png.js`, `overlay-png.js` | DXF summary / PNG preview / overlay |
| `tools/tara.js` | privacy scan before publishing |
| `kur.cmd`, `kur.ps1` | installer |

## Tools

| Tool | Description (TR) |
|---|---|
| `model_info` | Revit sürümü, açık proje (ad, dosya yolu, aktif görünüş) ve katlar (kot mm). |
| `list_rooms` | Odaları numara, ad, kat, alan (m²) ve çevre (mm) ile listeler; kat bazında toplam alan verir. |
| `count_by_category` | Modeldeki fiziksel elemanları kategori bazında sayar (duvar, kapı, pencere, kolon...). |
| `list_elements` | Bir kategorideki elemanları id, ad, tip ve kat ile listeler. |
| `get_selection` | Kullanıcının Revit'te o an seçili tuttuğu elemanlar. |
| `get_parameters` | Bir elemanın tüm parametreleri ve değerleri (proje birimleriyle). |
| `list_wall_types` | Projedeki duvar tipleri: |
| `list_cad_imports` | Projeye içe alınmış veya bağlanmış DWG'ler: |
| `get_cad_lines` | Bir DWG'nin çizgi ve yaylarını katman bazında, proje koordinatlarında mm olarak okur. |
| `create_walls` | MODELİ DEĞİŞTİRİR. |
| `create_walls_from_cad` | DWG/DXF katmanlarındaki duvar çizgilerinden Revit içinde duvar üretir; koordinatlar sohbete gelmez. |
| `list_link_elements` | Bağlı RVT modellerindeki (ör. |
| `export_view_image` | Görünüşü PNG kaydeder. `boxMm` + `mmPerPx` ile bölgeyi TEK resimde, birebir ölçekte alır (kırpma geçici, model değişmez); aktif görünüş şartı yok. |
| `list_types` | Yüklü aile tipleri (id, aile, tip adı). |
| `load_family` | Diskten .rfa aile yükler (modeli değiştirir, Ctrl+Z ile geri alınır). |
| `create_plates_from_ifc` | tools/ifc-plates.js çıktısından (ifc_plates.json) birleşim levhalarını DirectShape katı olarak oluşturur (kategori Structural Plates/Connections, malzeme IFC'deki). |
| `export_gltf` | 3D görünüşü glTF ikili dosyasına (.glb) aktarır (Twinmotion, Godot…). `doubleSided:false` = tek yüzlü malzemeler (cam hariç). |
| `export_dwf` | 3D görünüşü 3D DWFx dosyasına aktarır (Autodesk Viewer'a yüklemek için). |
| `hide_in_view` | Elemanları bir görünüşte KALICI gizler (unhide:true gösterir). |
| `list_view_sets` | Projedeki view/sheet setlerini (Print/Export/Publish setleri) ve içindeki görünüşleri listeler. |
| `assign_materials` | IFC malzemelerini (S235JR, S275JR, C30/37 ...) projede oluşturur (taşıyıcı özellikleriyle) ve Comments='IFC:<guid>' elemanlara atar. |
| `create_floor_opening` | Döşemeye (ör. |
| `set_slab_shape` | Döşeme şekil düzenleme (Modify Sub Elements): |
| `copy_3d_views` | Kullanıcının 3D görünüşlerinin KOPYASI (asıllar değişmez): |
| `set_section_box` | 3D görünüşün kesit kutusunu ayarlar. |
| `apply_view_graphics` | from görünüşünün Graphic Display Options'ını (gölge, ışık, arka plan) views'a aktarır (geçici şablon). |
| `create_altyapi` | Altyapı: |
| `create_trenches` | Kanal ızgarası: |
| `create_stairs` | Düz kollu merdiven (Stair by Component). |
| `create_railings` | Korkuluk. |
| `create_ceilings` | Asma tavan. |
| `delete_elements` | Verilen id'deki elemanları siler (bağlı alt elemanlarla). `dryRun` birlikte gidecekleri listeler; pinli/IFC eleman `force` ister. |
| `get_locations` | Elemanların konumu (mm): |
| `move_elements` | Elemanları verilen vektörle taşır (Revit Move). |
| `set_wall_ends` | Duvar konum çizgisinin uçlarını değiştirir (uzat/kısalt/kaydır). |
| `join_elements` | Elemanları birleştirir: |
| `wall_joins` | Duvar uçlarında birleşim izni, birleştiği duvarlar ve gövdenin taban izi (köşe/T ölçümü için). |
| `create_facade_panels` | JSON dosyasından düşey V oluklu sandviç cephe panelleri (DirectShape, 1 m modül; çatı eğimine ve boşluklara göre kesilir). |
| `list_materials` | Projedeki malzemeleri listeler (filter: |
| `set_material_appearance` | Malzemenin render görüntüsünü (Appearance) düz renge çevirir; geometri değişmez. |
| `set_type_material` | Döşeme/duvar/çatı tipinin taşıyıcı katman malzemesini değiştirir; newName verilirse önce tipi çoğaltır (kalınlık aynı). |
| `view_filter` | Görünüş filtresi (Comments içinde metin) oluşturur (varsa categories ile kategori ekler; alt kategori Plates olur), görünüşlere ekler ve görünürlüğünü ayarlar. |
| `get_floor_boundary` | Döşemenin çizim halkalarını (dış hat + boşluklar) [[x,y],...] mm olarak verir. |
| `set_floor_boundary` | Var olan döşemenin dış hattını (Edit Boundary) yeniden yazar: |
| `place_family` | Bileşen (mobilya, vitrifiye...) yerleştirir. |
| `rotate_elements` | Noktasal elemanları kendi yerleşim noktaları etrafında döndürür (derece, saat yönü tersi). |
| `create_text_families` | Zemine yatay yazı aileleri (Generic Model + Model Text, her yazı ayrı aile 'Claude Yazı <yazı>'). Var olan aile için `overwrite`. |
| `create_furniture_family` | Düşey ekstrüzyonlardan basit mobilya ailesi üretip yükler. Var olan aile için `overwrite`. |
| `create_doors` | Duvara kapı yerleştirir. |
| `create_wall_opening` | Duvara dikdörtgen boşluk açar (Wall Opening). |
| `place_image` | Resmi (jpg/png) plan görünüşüne yerleştirir: |
| `create_toposolid` | Noktalardan toposolid (arazi): |
| `create_topo_subdivision` | Toposolid alt bölgesi (subdivision): |
| `split_toposolid` | Toposolid'i loop [[x,y]] (mm) ile böler; loop içindeki parçalar newTypeName tipine (malzeme material, yoksa copyFrom'dan çoğaltılır) geçer. |
| `set_material_image` | Malzemenin render görüntüsüne resim dokusu bağlar (gerçek ölçü sizeMm [w,h], offsetMm [x,y]); ör. |
| `excavate_toposolid` | Araziyi (toposolid) verilen elemanlarla kazar (Revit Excavate), ör. |
| `create_concrete_from_ifc` | tools/ifc-solids.js çıktısından (ifc_solids.json) betonarme döşeme ve perde oluşturur. |
| `create_pipe_family` | Şablondan boru (CHS) veya dolu çubuk kesitli taşıyıcı kiriş ailesi üretip projeye yükler. Var olan aile için `overwrite`. |
| `create_type` | Var olan tipi çoğaltıp yeni tip yapar ve tip parametrelerini ayarlar (uzunluk mm, açı derece). |
| `create_members_from_ifc` | tools/ifc-axes.js çıktısındaki IFC çubuklarını (kolon, kiriş, çapraz, aşık) ana modelde oluşturur. |
| `compare_with_ifc` | IFC'den oluşturulan elemanları (Comments='IFC:<guid>') linkteki aynı GUID'li elemanla sınır kutusu üzerinden karşılaştırır. |
| `delete_ifc_members` | create_members_from_ifc ile oluşturulan elemanları siler (Comments='IFC:...'). `all`/`typeNames` varsayılan olarak yalnız sayar; silmek için `dryRun:false`. |
| `open_view` | Verilen görünüşü (ad veya id) Revit'te aktif yapar. |
| `create_section` | Plandaki p1→p2 çizgisinde düşey kesit görünüşü oluşturur (ad 'Claude - ...', detay Fine) ve açar. |
| `create_plan` | Verilen mutlak kotta yatay kesen kat planı oluşturur (ad 'Claude - ...', detay Fine, kırpma kapalı) ve açar. |
| `create_3d_view` | Kesit kutulu 3D görünüş (ad 'Claude - ...'): izometrik ya da göz hizası; `room`, `lookAt`, `highlightIds`, `outFile`. `views` + `outDir` = tek çağrıda birçok geçici resim. |
| `set_view_props` | Görünüş ayarı: |
| `temp_view` | Geçici gizle / yalıt / sıfırla (Revit'teki HH/HI/HR; kaydedilmez). |
| `list_views` | Görünüşleri listeler: |
| `delete_claude_views` | Adı 'Claude - ' ile başlayan görünüşleri siler; `name`, `ids` ya da `all:true` zorunlu. |
| `set_parameters` | Elemanların örnek parametrelerini ayarlar (uzunluk mm, açı derece). |
| `wall_type_layers` | Duvar tiplerinin katmanları (işlev, malzeme, mm). |
| `create_wall_type` | MODELİ DEĞİŞTİRİR. |
| `change_type` | MODELİ DEĞİŞTİRİR. |
| `select_elements` | Verilen id'deki elemanları Revit'te seçili yapar; istenirse onlara yakınlaştırır. |
| `run_code` | C# betiği çalıştırır (Roslyn). Varsayılan SALT OKUNUR (işlem geri alınır); `write:true` ile kaydeder, `ownTransaction:true` ile betik kendi Transaction'ını açar. |
| `create_dimensions` | Elemanlar/referanslar arasına ölçü çizer (yalnız "Claude - " görünüşlerinde). |
| `material_quantities` | Malzeme bazında alan / hacim metrajı. |
| `color_by_parameter` | Bir parametre değerine göre elemanları renklendirir (görünüşe özel). |
| `tag_rooms` | Odalara etiket koyar. |
| `tag_walls` | Duvarlara etiket koyar. |
| `filter_elements` | Kategori + parametre koşuluna göre eleman süzer. |
| `check_model` | Bütün modeli tarar, yalnız okur: iç içe girenler, yarım kalan duvarlar, yüze çok yakın çelik, kabul edilen taramadan beri değişenler. |
| `job_status` | 120 saniyeyi aşan komutun durumu ve sonucu; `id` verilmezse son işler. |
| `revit_dialogs` | Açık Revit pencereleri/uyarıları ve düğmeleri (komut kuyruğu dışında çalışır; Revit takıldığında). |
| `click_dialog` | Bir Revit penceresinde düğmeye basar. |

## Türkçe özet

Claude ile Revit 2027 arasında, Autodesk MCP kullanmadan yazılmış bir köprü. Bir şantiye mühendisi Revit'i öğrenirken Claude ile birlikte, gerçek bir proje üzerinde deneye yanıla geliştirildi. Kurulum: Revit ve Claude kapalıyken `kur.cmd`'ye çift tıklayın. Yeni komut: `Commands*.cs`'e `case` + metot ve `revit-bridge.js` TOOLS'a aynı adla tanım.

**0.4.0:** Revit hatasında işlem geri alınır ve hata metni döner; zaman aşan komut iptal edilir ya da `job_status` ile izlenir; silme ve üzerine yazma `dryRun` / `force` / `overwrite` ister; `check_model` modeli değiştirmeden tarar (ayar dosyası: `check_model.json`); `create_3d_view` tek çağrıda çok resim verir; `export_gltf` tek yüzlü malzeme yazabilir. `check_model` 12.386 elemanlı gerçek bir modelde denendi: tarama yaklaşık 12 sn, üç sınıf kuralıyla bilinen 96 bulgunun 96'sı.

## License

MIT — see `LICENSE`. Not affiliated with Autodesk or Anthropic. Use at your own risk; work on a copy of your model.

Some tools (`run_code`, `create_dimensions`, `material_quantities`, `color_by_parameter`, `tag_rooms`, `tag_walls`, `filter_elements`) were adapted from ideas in [mcp-servers-for-revit](https://github.com/mcp-servers-for-revit/mcp-servers-for-revit) (MIT).
