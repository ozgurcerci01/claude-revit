#!/usr/bin/env node
// ClaudeRevit köprüsü: Claude (MCP, stdio) <-> Revit eklentisi (TCP 127.0.0.1:48884)
// Ek paket gerektirmez; sadece Node.js.
'use strict';

const net = require('net');
const readline = require('readline');

const HOST = '127.0.0.1';
const PORT = Number(process.env.CLAUDE_REVIT_PORT || 48884);
const TIMEOUT_MS = 130000;
const SERVER_INFO = { name: 'claude-revit', version: '0.4.0' };

const log = (...a) => process.stderr.write('[claude-revit] ' + a.join(' ') + '\n');

// --------------------------------------------------------------- araç tanımları
const seg = {
  type: 'array',
  description: 'Duvar eksen çizgileri, mm cinsinden: [[x1,y1,x2,y2], ...]',
  items: { type: 'array', items: { type: 'number' }, minItems: 4, maxItems: 4 },
};

const TOOLS = [
  {
    name: 'model_info',
    description: 'Revit sürümü, açık proje (ad, dosya yolu, aktif görünüş) ve katlar (kot mm). Bağlantıyı test etmek için de kullanılır.',
    inputSchema: { type: 'object', properties: {} },
  },
  {
    name: 'list_rooms',
    description: 'Odaları numara, ad, kat, alan (m²) ve çevre (mm) ile listeler; kat bazında toplam alan verir.',
    inputSchema: { type: 'object', properties: { level: { type: 'string', description: 'Sadece bu kat (isteğe bağlı)' } } },
  },
  {
    name: 'count_by_category',
    description: 'Modeldeki fiziksel elemanları kategori bazında sayar (duvar, kapı, pencere, kolon...). Malzeme, güneş yolu, eskiz gibi fiziksel olmayanlar hariç.',
    inputSchema: {
      type: 'object',
      properties: {
        includeAnnotation: { type: 'boolean', description: 'Etiket/ölçü gibi açıklama elemanlarını da say (tüm elemanlar)' },
        physicalOnly: { type: 'boolean', description: 'Varsayılan true: sadece 3B kutusu olan model elemanları' },
      },
    },
  },
  {
    name: 'list_elements',
    description: 'Bir kategorideki elemanları id, ad, tip ve kat ile listeler.',
    inputSchema: {
      type: 'object',
      properties: {
        category: { type: 'string', description: "Kategori: 'Walls', 'OST_Doors' veya Revit'teki görünen ad" },
        level: { type: 'string', description: 'Sadece bu kat (isteğe bağlı)' },
        limit: { type: 'number', description: 'En fazla kaç eleman (varsayılan 200)' },
      },
      required: ['category'],
    },
  },
  {
    name: 'get_selection',
    description: "Kullanıcının Revit'te o an seçili tuttuğu elemanlar.",
    inputSchema: { type: 'object', properties: {} },
  },
  {
    name: 'get_parameters',
    description: 'Bir elemanın tüm parametreleri ve değerleri (proje birimleriyle).',
    inputSchema: {
      type: 'object',
      properties: {
        elementId: { type: 'number' },
        includeType: { type: 'boolean', description: 'Tip parametrelerini de getir' },
      },
      required: ['elementId'],
    },
  },
  {
    name: 'list_wall_types',
    description: 'Projedeki duvar tipleri: id, ad, tür, kalınlık (mm), varsayılan olan.',
    inputSchema: { type: 'object', properties: {} },
  },
  {
    name: 'list_cad_imports',
    description: "Projeye içe alınmış veya bağlanmış DWG'ler: id, dosya adı ve katman listesi.",
    inputSchema: { type: 'object', properties: {} },
  },
  {
    name: 'get_cad_lines',
    description: "Bir DWG'nin çizgi ve yaylarını katman bazında, proje koordinatlarında mm olarak okur. Önce katmanları list_cad_imports ile görüp sadece gereken katmanları istemek verimlidir.",
    inputSchema: {
      type: 'object',
      properties: {
        importId: { type: 'number', description: 'list_cad_imports çıktısındaki id' },
        layers: { type: 'array', items: { type: 'string' }, description: 'Sadece bu katmanlar (isteğe bağlı)' },
        limit: { type: 'number', description: 'En fazla kaç çizgi/yay (varsayılan 3000)' },
      },
      required: ['importId'],
    },
  },
  {
    name: 'create_walls',
    description: "MODELİ DEĞİŞTİRİR. Verilen eksen çizgilerinden duvar oluşturur (tek işlem, Revit'te Ctrl+Z ile geri alınır). Çizgiler duvar ekseni kabul edilir.",
    inputSchema: {
      type: 'object',
      properties: {
        level: { type: 'string', description: 'Kat adı veya id' },
        segments: seg,
        wallTypeId: { type: 'number', description: 'list_wall_types çıktısındaki id (yoksa varsayılan tip)' },
        heightMm: { type: 'number', description: 'Duvar yüksekliği, mm (varsayılan 3000)' },
        baseOffsetMm: { type: 'number', description: 'Taban ötelemesi, mm (varsayılan 0)' },
        structural: { type: 'boolean', description: 'Taşıyıcı duvar mı (varsayılan hayır)' },
      },
      required: ['level', 'segments'],
    },
  },
  {
    name: 'create_walls_from_cad',
    description:
      "DWG/DXF katmanlarındaki duvar çizgilerinden Revit içinde duvar üretir; koordinatlar sohbete gelmez. " +
      "Çift çizgili duvarlarda paralel çiftleri eşleştirip eksen ve kalınlık bulur, köşe/T birleşimlerine uzatır, en yakın kalınlıktaki duvar tipini seçer. " +
      "Varsayılan dryRun=true: sadece özet döner (duvar sayısı, kalınlık grupları, seçilen tipler, eşleşmeyen çizgiler). " +
      "dryRun=false MODELİ DEĞİŞTİRİR (tek işlem, Ctrl+Z); önce kullanıcıya özeti gösterip onay alın.",
    inputSchema: {
      type: 'object',
      properties: {
        importId: { type: 'number', description: 'list_cad_imports çıktısındaki id' },
        layers: { type: 'array', items: { type: 'string' }, description: 'Duvar katmanları (zorunlu), ör. ["DUVAR_GDM"]' },
        level: { type: 'string', description: 'Kat adı veya id (dryRun=false için zorunlu)' },
        dryRun: { type: 'boolean', description: 'Varsayılan true: modeli değiştirmeden özet' },
        mode: { type: 'string', enum: ['pairs', 'lines'], description: "pairs: çift çizgi → eksen (varsayılan). lines: her çizgi bir duvar ekseni" },
        wallTypeId: { type: 'number', description: 'Tüm duvarlar için bu tip (verilmezse kalınlığa göre otomatik)' },
        typeMap: { type: 'object', description: 'Kalınlığa göre tip: {"200": 111111, "300": 222222}. ±thicknessTolMm içinde eşleşir' },
        heightMm: { type: 'number', description: 'Yükseklik, mm (varsayılan 3000; topLevel varsa kullanılmaz)' },
        topLevel: { type: 'string', description: 'Üst kat: duvar bu kata bağlanır (isteğe bağlı)' },
        baseOffsetMm: { type: 'number', description: 'Taban ötelemesi, mm' },
        structural: { type: 'boolean' },
        minThicknessMm: { type: 'number', description: 'Çift çizgi en az aralık (varsayılan 60)' },
        maxThicknessMm: { type: 'number', description: 'Çift çizgi en çok aralık (varsayılan 650)' },
        minLengthMm: { type: 'number', description: 'Bundan kısa duvar/parça atılır (varsayılan 100)' },
        bridgeGapMm: { type: 'number', description: 'Aynı doğrultudaki eksenler arası bu kadar boşluğu kapat (kapı/pencere açıklıkları için ör. 2500; varsayılan 0)' },
        joinDistMm: { type: 'number', description: 'Köşe/T birleşiminde eksen ucunu en çok bu kadar uzat (varsayılan 500; duvar kolon yüzünde bitiyorsa gerekir)' },
        bridgeAtColumns: { type: 'boolean', description: 'Varsayılan true: aynı doğrultudaki eksen boşluğunda (model veya bağlı RVT/IFC) kolon varsa duvarı kesintisiz geçir' },
        columnGapMaxMm: { type: 'number', description: 'Kolon yerinde kapatılacak en büyük boşluk (varsayılan 1500)' },
        mergeGapMm: { type: 'number', description: 'Çizgi parçalarını birleştirme toleransı (varsayılan 5)' },
        angleTolDeg: { type: 'number', description: 'Paralellik toleransı, derece (varsayılan 1)' },
        thicknessTolMm: { type: 'number', description: 'typeMap eşleşme toleransı (varsayılan 15)' },
      },
      required: ['importId', 'layers'],
    },
  },
  {
    name: 'list_link_elements',
    description: "Bağlı RVT modellerindeki (ör. IFC'den gelen) elemanlar: tip, plan merkezi ve boyutu, kot aralığı (mm, ana proje koordinatı). Modeli değiştirmez.",
    inputSchema: {
      type: 'object',
      properties: {
        category: { type: 'string', description: "Kategori, ör. 'StructuralColumns', 'Walls', 'Doors'" },
        link: { type: 'string', description: 'Sadece adı bunu içeren link (isteğe bağlı)' },
        level: { type: 'string', description: 'Ana projedeki kat: sadece bu katın 1 m üstünü kesen elemanlar (isteğe bağlı)' },
        limit: { type: 'number', description: 'En fazla kaç eleman (varsayılan 200)' },
      },
      required: ['category'],
    },
  },
  {
    name: 'export_view_image',
    description: "Revit görünüşünü PNG olarak kaydeder ve dosya yolunu döner (sonra Read ile bakılır). Bölge verilirse (boxMm / centerMm / elementIds) görünüşün kırpma kutusu geçici ayarlanır ve TEK resim alınır: aktif görünüş şartı yok, model değişmez (geri alınır). Bölge yoksa aktif görünüşün ekrandaki kısmı. Token için küçük tut.",
    inputSchema: {
      type: 'object',
      properties: {
        view: { type: 'string', description: 'Görünüş adı veya id (verilmezse aktif görünüş)' },
        boxMm: { type: 'array', items: { type: 'number' }, description: 'Bölge: planda [x1,y1,x2,y2] mm; kesit/3D [x1,y1,z1,x2,y2,z2]' },
        heightMm: { type: 'number', description: 'centerMm ile dikdörtgen: yükseklik mm (sizeMm genişlik olur)' },
        mmPerPx: { type: 'number', description: 'Ölçek: piksel başına mm (örn. 20). Verilirse genişlik buna göre hesaplanır (en çok 8000 px)' },
        hideGrids: { type: 'boolean', description: 'Bölgeli resimde aks/kot/kesit işaretlerini gizle (varsayılan true)' },
        hideCategories: { type: 'array', items: { type: 'number' }, description: 'Ek gizlenecek kategori id (BuiltInCategory sayısı)' },
        outFile: { type: 'string', description: 'Resmi ayrıca bu mutlak yola kopyala' },
        screen: { type: 'boolean', description: 'true: eski yöntem (ekranı yakınlaştırıp ekrandan al)' },
        widthPx: { type: 'number', description: 'Genişlik, piksel (varsayılan 1000; bölgeli 2000; en çok 8000)' },
        fitView: { type: 'boolean', description: 'true: ekrandaki kısım yerine tüm görünüş' },
        centerMm: { type: 'array', items: { type: 'number' }, description: 'Bu noktaya yakınlaş: planda [x, y], kesit/görünüş/3D de [x, y, z] mm (proje koordinatı, aktif görünüş)' },
        sizeMm: { type: 'number', description: 'centerMm ile: görülecek kare kenarı, mm (varsayılan 6000)' },
        elementIds: { type: 'array', items: { type: 'number' }, description: 'Bu elemanlara yakınlaş (ana model id)' },
        marginMm: { type: 'number', description: 'elementIds ile: kenar boşluğu, mm (varsayılan 1500)' },
        keepZoom: { type: 'boolean', description: 'true: ekranı yakınlaşmış bırak (varsayılan: eski görünüme döner)' },
      },
    },
  },
  {
    name: 'list_types',
    description: "Yüklü aile tipleri (id, aile, tip adı). Varsayılan kategoriler: taşıyıcı kolon, kiriş (framing), kolon, genel model.",
    inputSchema: {
      type: 'object',
      properties: {
        category: { type: 'string', description: "Tek kategori (ör. 'StructuralFraming')" },
        filter: { type: 'string', description: 'Aile veya tip adında geçen metin' },
      },
    },
  },
  {
    name: 'load_family',
    description: "Diskten .rfa aile yükler (modeli değiştirir, Ctrl+Z ile geri alınır).",
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string' },
        paths: { type: 'array', items: { type: 'string' } },
      },
    },
  },
  {
    name: 'create_plates_from_ifc',
    description: "tools/ifc-plates.js çıktısından (ifc_plates.json) birleşim levhalarını DirectShape katı olarak oluşturur (kategori Structural Plates/Connections, malzeme IFC'deki). Comments='IFC:<guid>', var olanı atlar. dryRun varsayılan true. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        file: { type: 'string', description: 'varsayılan %LOCALAPPDATA%\\ClaudeRevit\\ifc_plates.json' },
        dryRun: { type: 'boolean', description: 'varsayılan true' },
      },
    },
  },
  {
    name: 'export_gltf',
    description: "3D görünüşü glTF ikili dosyasına (.glb) aktarır (Twinmotion için). Hiyerarşi kategori → eleman, malzeme adları Revit'teki gibi, metre, Y yukarı, yüz yönleri düzeltilmiş. Linkler aktarılmaz. Varsayılan dosya %LOCALAPPDATA%\\ClaudeRevit\\export\\<proje>.glb. Modeli değiştirmez.",
    inputSchema: {
      type: 'object',
      properties: {
        view: { type: 'string', description: '3D görünüş adı/id (verilmezse aktif 3D görünüş)' },
        file: { type: 'string', description: '.glb yolu' },
        excludeCategories: { type: 'array', items: { type: 'string' }, description: "Revit'te görünen kategori adları, ör. ['Toposolid']" },
        onlyCategories: { type: 'array', items: { type: 'string' } },
        merge: { type: 'string', description: "'type' (varsayılan: tip başına tek nesne), 'category' veya 'none' (her eleman ayrı, yavaş içe alım)" },
        detail: { type: 'number', description: 'Eğri bölme inceliği 0 (kaba) … 15 (ince); verilmezse görünüşünki' },
        doubleSided: { type: 'boolean', description: 'Varsayılan true. false: saydam olmayan malzemeler tek yüzlü yazılır (Godot gibi motorlarda yansımalar siyah çıkmasın); cam iki yüzlü kalır' },
      },
    },
  },
  {
    name: 'export_dwf',
    description: "3D görünüşü 3D DWFx dosyasına aktarır (Autodesk Viewer'a yüklemek için). Dosya %LOCALAPPDATA%\\ClaudeRevit\\export\\<name>.dwfx. Modeli değiştirmez.",
    inputSchema: {
      type: 'object',
      properties: {
        view: { type: 'string', description: "3D görünüş adı/id (varsayılan '{3D}')" },
        views: { type: 'array', items: { type: 'string' }, description: 'birden fazla görünüş (ad/id) → tek DWFx' },
        name: { type: 'string', description: 'dosya adı (uzantısız)' },
      },
    },
  },
  {
    name: 'hide_in_view',
    description: "Elemanları bir görünüşte KALICI gizler (unhide:true gösterir). Seçim hepsi VE: categories, commentsAny (Comments'te biri geçsin), typeAny (aile/tip adında); commentsNone/typeNone hariç tutar; ids eklenir. Sadece 'Claude - ' görünüşleri (force:true hariç). dryRun:true sadece sayar.",
    inputSchema: {
      type: 'object',
      properties: {
        view: { type: 'string', description: 'görünüş adı/id (verilmezse aktif)' },
        categories: { type: 'array', items: { type: 'string' } },
        commentsAny: { type: 'array', items: { type: 'string' } },
        commentsNone: { type: 'array', items: { type: 'string' } },
        typeAny: { type: 'array', items: { type: 'string' } },
        typeNone: { type: 'array', items: { type: 'string' } },
        ids: { type: 'array', items: { type: 'number' } },
        unhide: { type: 'boolean' },
        force: { type: 'boolean' },
        dryRun: { type: 'boolean' },
      },
    },
  },
  {
    name: 'list_view_sets',
    description: 'Projedeki view/sheet setlerini (Print/Export/Publish setleri) ve içindeki görünüşleri listeler. Salt okunur.',
    inputSchema: { type: 'object', properties: {} },
  },
  {
    name: 'assign_materials',
    description: "IFC malzemelerini (S235JR, S275JR, C30/37 ...) projede oluşturur (taşıyıcı özellikleriyle) ve Comments='IFC:<guid>' elemanlara atar. Kaynak: tools/ifc-materials.js çıktısı (ifc_materials.json). fixFamilies: 'Claude ...' ailelerinde geometri malzemesini Structural Material'a bağlar. dryRun varsayılan true. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        file: { type: 'string', description: 'guid→malzeme JSON (varsayılan %LOCALAPPDATA%\\ClaudeRevit\\ifc_materials.json)' },
        extra: { type: 'object', description: 'ek {guid: malzeme} eşleşmeleri' },
        fixFamilies: { type: 'boolean', description: 'varsayılan true' },
        dryRun: { type: 'boolean', description: 'varsayılan true' },
      },
    },
  },
  {
    name: 'create_floor_opening',
    description: "Döşemeye (ör. radye) dikey boşluk açar; döşeme silinmez. Her halka ayrı boşluk. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        floorId: { type: 'number' },
        loops: { type: 'array', items: { type: 'array', items: { type: 'array', items: { type: 'number' } } }, description: '[[[x,y],...], ...] mm' },
        comment: { type: 'string', description: 'boşlukların Comments değeri' },
      },
      required: ['floorId', 'loops'],
    },
  },
  {
    name: 'set_slab_shape',
    description: "Döşeme şekil düzenleme (Modify Sub Elements): köşe/nokta kotlarını döşeme üstüne göre değiştirir (eğim için). points yoksa köşeleri listeler. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        floorId: { type: 'number' },
        points: { type: 'array', items: { type: 'object', properties: { x: { type: 'number' }, y: { type: 'number' }, offsetMm: { type: 'number' } } }, description: '[{x,y,offsetMm}] mm; köşeye tolMm içindeyse köşe, değilse yeni nokta' },
        tolMm: { type: 'number', description: 'varsayılan 300' },
        reset: { type: 'boolean', description: 'önce şekli sıfırla' },
      },
      required: ['floorId'],
    },
  },
  {
    name: 'copy_3d_views',
    description: "Kullanıcının 3D görünüşlerinin KOPYASI (asıllar değişmez): section box x/y = minMm/maxMm, z kaynağın kutusundan (yoksa zMinMm..zMaxMm), displayStyle (Realistic = kenarsız), shadows (geçici şablonla). Ad = kaynak + suffix. dryRun varsayılan true.",
    inputSchema: { type: 'object', properties: {
      views: { type: 'array', items: { type: 'number' } }, minMm: { type: 'array', items: { type: 'number' } }, maxMm: { type: 'array', items: { type: 'number' } },
      zMinMm: { type: 'number' }, zMaxMm: { type: 'number' }, suffix: { type: 'string' }, displayStyle: { type: 'string' }, shadows: { type: 'boolean' },
      shadowFromView: { type: 'number', description: 'gölgesi elle açılmış görünüş id' }, dryRun: { type: 'boolean' } }, required: ['views', 'minMm', 'maxMm'] },
  },
  {
    name: 'set_section_box',
    description: "3D görünüşün kesit kutusunu ayarlar. minMm/maxMm [x,y,z] mm, dünya koordinatı; null öğe mevcut değeri korur (ör. maxMm:[null,null,-200] yalnız üstü indirir). Modeli değiştirir.",
    inputSchema: { type: 'object', properties: { force: { type: 'boolean' }, view: { type: 'number' }, minMm: { type: 'array' }, maxMm: { type: 'array' } }, required: ['view'] },
  },
  {
    name: 'apply_view_graphics',
    description: "from görünüşünün Graphic Display Options'ını (gölge, ışık, arka plan) views'a aktarır (geçici şablon). Modeli değiştirir.",
    inputSchema: { type: 'object', properties: { force: { type: 'boolean' }, from: { type: 'number' }, views: { type: 'array', items: { type: 'number' } } }, required: ['from', 'views'] },
  },
  {
    name: 'create_altyapi',
    description: "Altyapı: JSON dosyasından rögar, drenaj bacası ve künkleri DirectShape (Generic Models) olarak kurar; Comments ALTYAPI:<ad>. dryRun varsayılan true. Modeli değiştirir.",
    inputSchema: { type: 'object', properties: {
      file: { type: 'string', description: 'JSON dosyasının MUTLAK yolu' }, dryRun: { type: 'boolean' }, replace: { type: 'boolean', description: 'eski ALTYAPI: elemanlarını silip yeniden kur' } },
      required: ['file'] },
  },
  {
    name: 'create_trenches',
    description: "Kanal ızgarası: çizgi tabanlı Generic Model ailesi (boşluk + üstte çelik ızgara) üretir/yükler, p1→p2 boyunca yerleştirir ve hostId döşemesini oyar. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        items: { type: 'array', items: { type: 'object', properties: {
          p1: { type: 'array', items: { type: 'number' } }, p2: { type: 'array', items: { type: 'number' } }, width: { type: 'number' } } } },
        depth: { type: 'number', description: 'mm, varsayılan 300' }, grateT: { type: 'number', description: 'ızgara kalınlığı mm, 30' },
        hostId: { type: 'number', description: 'oyulacak döşeme (radye)' }, topZ: { type: 'number', description: 'mutlak mm; yoksa host üstü' },
        level: { type: 'string' }, comment: { type: 'string' }, rebuild: { type: 'boolean' },
      },
      required: ['items'],
    },
  },
  {
    name: 'create_stairs',
    description: "Düz kollu merdiven (Stair by Component). Kollar sırayla çıkılır, aralarına otomatik sahanlık. p1 = kolun alt ucu (eksen, mm). Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        baseLevel: { type: 'string' }, topLevel: { type: 'string' },
        runs: { type: 'array', items: { type: 'object', properties: {
          p1: { type: 'array', items: { type: 'number' } }, p2: { type: 'array', items: { type: 'number' } }, width: { type: 'number' } } } },
        risers: { type: 'number' }, treadDepth: { type: 'number' },
        typeName: { type: 'string' }, comment: { type: 'string' }, railings: { type: 'boolean' },
      },
      required: ['baseLevel', 'topLevel', 'runs'],
    },
  },
  {
    name: 'create_railings',
    description: "Korkuluk. list:true → korkuluk/küpeşte/tutamak tipleri (salt okunur). Yoksa MODELİ DEĞİŞTİRİR (tek Transaction, Ctrl+Z): typeName + paths (açık çoklu çizgi, mm, kat kotunda döşeme üstüne) ve/veya stairs (merdiven id'leri, kolların iki yanına).",
    inputSchema: {
      type: 'object',
      properties: {
        list: { type: 'boolean' }, typeName: { type: 'string' }, comment: { type: 'string' },
        paths: { type: 'array', items: { type: 'object', properties: {
          pts: { type: 'array', items: { type: 'array', items: { type: 'number' } } }, level: { type: 'string' },
          baseOffsetMm: { type: 'number' }, flip: { type: 'boolean' }, comment: { type: 'string' }, ad: { type: 'string' } } } },
        stairs: { type: 'array', items: { type: 'number' } },
      },
    },
  },
  {
    name: 'create_ceilings',
    description: "Asma tavan. list:true → tavan tipleri (salt okunur). Yoksa MODELİ DEĞİŞTİRİR (tek Transaction, Ctrl+Z): typeName, level, heightMm (kattan), ceilings: [{loops:[dış halka, ...boşluklar] ([[x,y],...] mm), comment}].",
    inputSchema: {
      type: 'object',
      properties: {
        list: { type: 'boolean' }, typeName: { type: 'string' }, level: { type: 'string' }, heightMm: { type: 'number' }, comment: { type: 'string' },
        ceilings: { type: 'array', items: { type: 'object', properties: {
          loops: { type: 'array', items: { type: 'array', items: { type: 'array', items: { type: 'number' } } } }, comment: { type: 'string' } } } },
      },
    },
  },
  {
    name: 'delete_elements',
    description: "dryRun:true siler gibi yapıp birlikte gidecekleri (kapı, boşluk) listeler; pinli/IFC elemanlar force:true ister. Verilen id'deki elemanları siler (bağlı alt elemanlarla). SADECE kullanıcı onay verdikten sonra kullan. Ctrl+Z ile geri alınır.",
    inputSchema: { type: 'object', properties: { dryRun: { type: 'boolean' }, force: { type: 'boolean' }, ids: { type: 'array', items: { type: 'number' } } }, required: ['ids'] },
  },
  {
    name: 'get_locations',
    description: "Elemanların konumu (mm): çizgi uçları p1/p2 (duvar, kiriş, line-based), nokta + dönüş (kolon, aile), dikdörtgen duvar boşluğu köşeleri; duvar kalınlığı, Location Line ve sınır kutusu. Salt okunur.",
    inputSchema: { type: 'object', properties: { ids: { type: 'array', items: { type: 'number' } } }, required: ['ids'] },
  },
  {
    name: 'move_elements',
    description: "Elemanları verilen vektörle taşır (Revit Move). vectorMm [dx,dy] veya [dx,dy,dz]. Modeli değiştirir; Ctrl+Z ile geri alınır.",
    inputSchema: {
      type: 'object',
      properties: {
        ids: { type: 'array', items: { type: 'number' } },
        vectorMm: { type: 'array', items: { type: 'number' }, description: '[dx,dy] veya [dx,dy,dz] mm' },
      },
      required: ['ids', 'vectorMm'],
    },
  },
  {
    name: 'set_wall_ends',
    description: "Duvar konum çizgisinin uçlarını değiştirir (uzat/kısalt/kaydır). Verilmeyen uç yerinde kalır, kot korunur. Önce get_locations ile mevcut uçlara bak. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        walls: {
          type: 'array',
          items: {
            type: 'object',
            properties: { id: { type: 'number' }, p1: { type: 'array', items: { type: 'number' } }, p2: { type: 'array', items: { type: 'number' } }, disallowJoin: { type: 'boolean', description: 'true: değişen uçta birleşim kapalı kalsın (Revit köşeye geri çekmesin; ör. hatıl kolon yüzünde bitsin)' } },
            required: ['id'],
          },
          description: '[{id, p1:[x,y]?, p2:[x,y]?, disallowJoin?}] mm',
        },
      },
      required: ['walls'],
    },
  },
  {
    name: 'join_elements',
    description: "Elemanları birleştirir: duvar uçlarında Revit birleşimini açar (create_concrete_from_ifc kapatır) ve kutuları değen duvar–döşeme çiftlerine Join Geometry uygular; aradaki çizgiler kaybolur. wallJoins:false → duvarlara dokunmaz, duvar–duvar çiftlerini de Join Geometry ile birleştirir. Modeli değiştirir (Ctrl+Z).",
    inputSchema: {
      type: 'object',
      properties: {
        ids: { type: 'array', items: { type: 'number' } },
        wallJoins: { type: 'boolean', description: 'duvar uç birleşimini aç (varsayılan true)' },
        joinGeometry: { type: 'boolean', description: 'Join Geometry uygula (varsayılan true)' },
      },
      required: ['ids'],
    },
  },
  {
    name: 'wall_joins',
    description: "Duvar uçlarında birleşim izni, birleştiği duvarlar ve gövdenin taban izi (köşe/T ölçümü için). Salt okunur.",
    inputSchema: { type: 'object', properties: { ids: { type: 'array', items: { type: 'number' } } }, required: ['ids'] },
  },
  {
    name: 'create_facade_panels',
    description: "JSON dosyasından düşey V oluklu sandviç cephe panelleri (DirectShape, 1 m modül; çatı eğimine ve boşluklara göre kesilir). dryRun varsayılan; face: tek cephe; max: cephe başına en çok panel. Dosyayı tools/cephe-panel.js üretir. Modeli değiştirir.",
    inputSchema: { type: 'object', properties: { file: { type: 'string' }, dryRun: { type: 'boolean' }, face: { type: 'string' }, max: { type: 'number' } }, required: ['file'] },
  },
  {
    name: 'list_materials',
    description: "Projedeki malzemeleri listeler (filter: ad/sınıf içinde arama). Salt okunur.",
    inputSchema: { type: 'object', properties: { filter: { type: 'string' } } },
  },
  {
    name: 'set_material_appearance',
    description: "Malzemenin render görüntüsünü (Appearance) düz renge çevirir; geometri değişmez. colorRgb yoksa Shading rengi. dryRun varsayılan. Modeli değiştirir (Ctrl+Z).",
    inputSchema: { type: 'object', properties: { material: { type: 'string' }, colorRgb: { type: 'array', items: { type: 'number' } }, roughness: { type: 'number' }, dryRun: { type: 'boolean' } }, required: ['material'] },
  },
  {
    name: 'set_type_material',
    description: "Döşeme/duvar/çatı tipinin taşıyıcı katman malzemesini değiştirir; newName verilirse önce tipi çoğaltır (kalınlık aynı). Aynı tipi kullanan her eleman değişir. Modeli değiştirir (Ctrl+Z).",
    inputSchema: { type: 'object', properties: { typeId: { type: 'number' }, newName: { type: 'string' }, material: { type: 'string' } }, required: ['typeId', 'material'] },
  },
  {
    name: 'view_filter',
    description: "Kullanıcının görünüşleri force:true ister. Görünüş filtresi (Comments içinde metin) oluşturur (varsa categories ile kategori ekler; alt kategori Plates olur), görünüşlere ekler ve görünürlüğünü ayarlar. views: id listesi, 'all' (tüm plan/3D/kesit/görünüş) veya boş (aktif görünüş). Aç/kapa: visible true/false.",
    inputSchema: { type: 'object', properties: { force: { type: 'boolean' }, name: { type: 'string' }, categories: { type: 'array', items: { type: 'string' } }, contains: { type: 'string' },
      views: { description: "id listesi veya 'all'" }, visible: { type: 'boolean' } }, required: ['name'] },
  },
  {
    name: 'get_floor_boundary',
    description: "Döşemenin çizim halkalarını (dış hat + boşluklar) [[x,y],...] mm olarak verir. Salt okunur.",
    inputSchema: { type: 'object', properties: { floorId: { type: 'number' } }, required: ['floorId'] },
  },
  {
    name: 'set_floor_boundary',
    description: "Var olan döşemenin dış hattını (Edit Boundary) yeniden yazar: loop [[x,y],...] mm, holes isteğe bağlı. Id/tip/parametreler korunur; eğimli döşemede şekil noktalarını sonra set_slab_shape ile kontrol et. Modeli değiştirir (Ctrl+Z).",
    inputSchema: { type: 'object', properties: { floorId: { type: 'number' }, loop: { type: 'array', items: { type: 'array', items: { type: 'number' } } },
      holes: { type: 'array', items: { type: 'array', items: { type: 'array', items: { type: 'number' } } } } }, required: ['floorId', 'loop'] },
  },
  {
    name: 'place_family',
    description: "Bileşen (mobilya, vitrifiye...) yerleştirir. items:[{typeId, p:[x,y,(z kat üstü)] mm, rotationDeg, hostId?, mark?}], level. Modeli değiştirir (Ctrl+Z).",
    inputSchema: { type: 'object', properties: { items: { type: 'array', items: { type: 'object' } }, level: { type: 'string' }, comment: { type: 'string' } }, required: ['items', 'level'] },
  },
  {
    name: 'rotate_elements',
    description: "Noktasal elemanları kendi yerleşim noktaları etrafında döndürür (derece, saat yönü tersi). Modeli değiştirir.",
    inputSchema: { type: 'object', properties: { ids: { type: 'array', items: { type: 'number' } }, angleDeg: { type: 'number' } }, required: ['ids', 'angleDeg'] },
  },
  {
    name: 'create_text_families',
    description: "Aynı adlı aile varsa durur; overwrite:true üzerine yazar. Zemine yatay yazı aileleri (Generic Model + Model Text, her yazı ayrı aile 'Claude Yazı <yazı>'). texts:[...], heightMm (300), depthMm (2), rgb, showInPlan (false: planda görünmez). Yazı orijinde ortalı; yerleştirme place_family ile. Modeli değiştirir (aile yükler).",
    inputSchema: { type: 'object', properties: { overwrite: { type: 'boolean' }, texts: { type: 'array', items: { type: 'string' } }, heightMm: { type: 'number' }, depthMm: { type: 'number' }, rgb: { type: 'array', items: { type: 'number' } }, showInPlan: { type: 'boolean' } }, required: ['texts'] },
  },
  {
    name: 'create_furniture_family',
    description: "Aynı adlı aile varsa durur; overwrite:true üzerine yazar. Düşey ekstrüzyonlardan basit mobilya ailesi üretip yükler. solids:[{loop:[[x,y]..] veya box:[x0,y0,x1,y1], z0, z1, material, rgb}] mm.",
    inputSchema: { type: 'object', properties: { overwrite: { type: 'boolean' }, name: { type: 'string' }, solids: { type: 'array', items: { type: 'object' } } }, required: ['name', 'solids'] },
  },
  {
    name: 'create_doors',
    description: "Duvara kapı yerleştirir. doors:[{mark, wallId, typeId, p:[x,y] açıklık ortası mm, openDir:[dx,dy] kanadın açıldığı yön, hingeDir:[dx,dy] menteşe tarafı (çift kanatta yok)}]. Aynı mark + duvar varsa tip/yer/yön günceller. openSign/handSign aile kuralı (±1). Modeli değiştirir (Ctrl+Z).",
    inputSchema: { type: 'object', properties: { doors: { type: 'array', items: { type: 'object' } }, openSign: { type: 'number' }, handSign: { type: 'number' }, comment: { type: 'string' } }, required: ['doors'] },
  },
  {
    name: 'create_wall_opening',
    description: "Duvara dikdörtgen boşluk açar (Wall Opening). p1/p2: duvar boyunca iki uç [x,y] mm (eksene izdüşürülür), bottomMm duvar tabanından, heightMm. Taşımak için: sil + yeniden aç veya move_elements. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        wallId: { type: 'number' },
        p1: { type: 'array', items: { type: 'number' } },
        p2: { type: 'array', items: { type: 'number' } },
        bottomMm: { type: 'number', description: 'duvar tabanından alt kenar (varsayılan 0)' },
        heightMm: { type: 'number', description: 'boşluk yüksekliği (varsayılan 2100)' },
        comment: { type: 'string' },
      },
      required: ['wallId', 'p1', 'p2'],
    },
  },
  {
    name: 'place_image',
    description: "Resmi (jpg/png) plan görünüşüne yerleştirir: merkez ve genişlik mm, arka planda (vaziyet altlığı, uydu). Resim model eksenine göre önceden döndürülmüş olmalı. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string' }, viewId: { type: 'number' },
        centerMm: { type: 'array', items: { type: 'number' } }, widthMm: { type: 'number' }, name: { type: 'string' },
      },
      required: ['path', 'viewId'],
    },
  },
  {
    name: 'create_toposolid',
    description: "Noktalardan toposolid (arazi): JSON dosyası {outer:[[x,y]], holes:[[[x,y]]], points:[[x,y,z]]} mm, mutlak z. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: { updateType: { type: 'boolean' }, file: { type: 'string' }, typeName: { type: 'string' }, newTypeName: { type: 'string', description: 'yoksa typeName/ilk tipten çoğaltılır' }, material: { type: 'string' }, thicknessMm: { type: 'number' }, colorRgb: { type: 'array', items: { type: 'number' } }, levelId: { type: 'number' }, comments: { type: 'string' } },
      required: ['file'],
    },
  },
  {
    name: 'create_topo_subdivision',
    description: "Toposolid alt bölgesi (subdivision): ana arazinin loop [[x,y]] (mm) içindeki kısmına ayrı malzeme, heightMm (varsayılan 1). Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: { hostId: { type: 'number' }, loop: { type: 'array', items: { type: 'array', items: { type: 'number' } } }, material: { type: 'string' }, copyFrom: { type: 'string', description: 'material yoksa bundan çoğaltılır' }, heightMm: { type: 'number' }, comments: { type: 'string' } },
      required: ['hostId', 'loop'],
    },
  },
  {
    name: 'split_toposolid',
    description: "Toposolid'i loop [[x,y]] (mm) ile böler; loop içindeki parçalar newTypeName tipine (malzeme material, yoksa copyFrom'dan çoğaltılır) geçer. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: { updateType: { type: 'boolean' }, id: { type: 'number' }, loop: { type: 'array', items: { type: 'array', items: { type: 'number' } } }, newTypeName: { type: 'string' }, material: { type: 'string' }, copyFrom: { type: 'string' } },
      required: ['id', 'loop'],
    },
  },
  {
    name: 'set_material_image',
    description: "Malzemenin render görüntüsüne resim dokusu bağlar (gerçek ölçü sizeMm [w,h], offsetMm [x,y]); ör. uydu resmi araziye. Realistic/renderda görünür. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: { material: { type: 'string' }, path: { type: 'string' }, sizeMm: { type: 'array', items: { type: 'number' } }, offsetMm: { type: 'array', items: { type: 'number' } }, colorRgb: { type: 'array', items: { type: 'number' } }, repeat: { type: 'boolean', description: 'true: doku döşenir (asfalt/çim); varsayılan false (tek resim, uydu)' } },
      required: ['material', 'path', 'sizeMm'],
    },
  },
  {
    name: 'excavate_toposolid',
    description: "Araziyi (toposolid) verilen elemanlarla kazar (Revit Excavate), ör. bodrum radyesi. remove:true kazıyı kaldırır. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        elementIds: { type: 'array', items: { type: 'number' }, description: 'kazacak elemanlar' },
        toposolidIds: { type: 'array', items: { type: 'number' }, description: 'yoksa tüm toposolidler' },
        remove: { type: 'boolean' },
      },
      required: ['elementIds'],
    },
  },
  {
    name: 'create_concrete_from_ifc',
    description: "tools/ifc-solids.js çıktısından (ifc_solids.json) betonarme döşeme ve perde oluşturur. Tipler kalınlığa göre otomatik ('Claude BA Döşeme 100', 'Claude BA Perde 300'). dryRun varsayılan true. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: {
        kinds: { type: 'array', items: { type: 'string' }, description: "'slab', 'wall' (varsayılan ikisi)" },
        ifcIds: { type: 'array', items: { type: 'number' } },
        dryRun: { type: 'boolean' },
        material: { type: 'string', description: 'malzeme adı (varsayılan: Concrete, Cast-in-Place)' },
        file: { type: 'string' },
      },
    },
  },
  {
    name: 'create_pipe_family',
    description: "Aynı adlı aile varsa durur; overwrite:true üzerine yazar. Şablondan boru (CHS) veya dolu çubuk kesitli taşıyıcı kiriş ailesi üretip projeye yükler. Her boru için ayrı aile (familyPrefix+name), tek tip. t yoksa dolu çubuk. Modeli değiştirir.",
    inputSchema: {
      type: 'object',
      properties: { overwrite: { type: 'boolean' },
        pipes: { type: 'array', items: { type: 'object', properties: { name: { type: 'string' }, shape: { type: 'string', description: "'pipe' (varsayılan), 'L' veya 'RECT' (h yükseklik, b genişlik)" }, material: { type: 'string', description: "'steel' (varsayılan) veya 'concrete'" }, d: { type: 'number', description: 'boru: dış çap mm' }, t: { type: 'number', description: 'et/kol kalınlığı mm (boruda yoksa dolu)' }, h: { type: 'number', description: 'L: düşey kol mm' }, b: { type: 'number', description: 'L: yatay kol mm (yoksa h)' } }, required: ['name'] } },
        familyPrefix: { type: 'string', description: "varsayılan 'Claude Boru '" },
        template: { type: 'string' },
        outDir: { type: 'string' },
      },
      required: ['pipes'],
    },
  },
  {
    name: 'create_type',
    description: "Var olan tipi çoğaltıp yeni tip yapar ve tip parametrelerini ayarlar (uzunluk mm, açı derece). Aynı adlı tip varsa onu günceller.",
    inputSchema: {
      type: 'object',
      properties: {
        fromTypeId: { type: 'number' },
        name: { type: 'string' },
        params: { type: 'object', description: "{ 'h': 260, 'b': 260, ... } parametre adı Revit'teki gibi" },
      },
      required: ['fromTypeId', 'name'],
    },
  },
  {
    name: 'create_members_from_ifc',
    description: "tools/ifc-axes.js çıktısındaki IFC çubuklarını (kolon, kiriş, çapraz, aşık) ana modelde oluşturur. dryRun varsayılan true. Kolon tipi -> düşey kolon, framing tipi -> kiriş/çapraz. Comments='IFC:<guid>' yazar; tekrar çalışınca var olanları atlar.",
    inputSchema: {
      type: 'object',
      properties: {
        map: { type: 'object', description: "{ 'HEB260': tipId, 'KUSAK|CC250-3-27-80': tipId } — 'AD|PROFİL' önce, sonra 'PROFİL'" },
        names: { type: 'array', items: { type: 'string' }, description: "Sadece bu IFC adları (ör. 'KOLON')" },
        profiles: { type: 'array', items: { type: 'string' } },
        ifcIds: { type: 'array', items: { type: 'number' } },
        limit: { type: 'number' },
        dryRun: { type: 'boolean' },
        columnRotationDeg: { type: 'number', description: 'Kolon dönüşüne ek açı (aile yönü farkı için)' },
        beamRotationDeg: { type: 'number' },
        beamRotationSign: { type: 'number', description: '1 veya -1' },
        verticalRotationDeg: { type: 'number', description: 'Düşey çubuklarda (kuşak dikmesi) ek kesit dönüşü' },
        zJustification: { type: 'string', description: 'Center (varsayılan), Top, Bottom, Origin' },
        disallowJoins: { type: 'boolean', description: 'Uç birleşimlerini kapat (varsayılan true, IFC geometrisi korunur)' },
        file: { type: 'string' },
      },
    },
  },
  {
    name: 'compare_with_ifc',
    description: "IFC'den oluşturulan elemanları (Comments='IFC:<guid>') linkteki aynı GUID'li elemanla sınır kutusu üzerinden karşılaştırır. Salt okunur. Tip başına uygun sayısı ve en kötü sapmalar.",
    inputSchema: {
      type: 'object',
      properties: {
        tolMm: { type: 'number', description: 'Tolerans mm (varsayılan 10)' },
        ids: { type: 'array', items: { type: 'number' }, description: 'Sadece bu ana model id leri' },
      },
    },
  },
  {
    name: 'delete_ifc_members',
    description: "all/typeNames varsayılan olarak yalnız sayar; silmek için dryRun:false. create_members_from_ifc ile oluşturulan elemanları siler (Comments='IFC:...'). Modeli değiştirir; Ctrl+Z ile geri alınır.",
    inputSchema: {
      type: 'object',
      properties: { dryRun: { type: 'boolean' },
        ids: { type: 'array', items: { type: 'number' } },
        typeNames: { type: 'array', items: { type: 'string' }, description: "Tip adları, ör. 'IPE400'" },
        all: { type: 'boolean' },
      },
    },
  },
  {
    name: 'open_view',
    description: "Verilen görünüşü (ad veya id) Revit'te aktif yapar.",
    inputSchema: { type: 'object', properties: { view: { type: 'string' } }, required: ['view'] },
  },
  {
    name: 'create_section',
    description: "Plandaki p1→p2 çizgisinde düşey kesit görünüşü oluşturur (ad 'Claude - ...', detay Fine) ve açar. Bakış yönü çizginin soluna; flip:true ile sağına. Modeli değiştirir (yeni görünüş).",
    inputSchema: {
      type: 'object',
      properties: {
        p1: { type: 'array', items: { type: 'number' }, description: '[x, y] mm' },
        p2: { type: 'array', items: { type: 'number' }, description: '[x, y] mm' },
        name: { type: 'string' },
        zMinMm: { type: 'number', description: 'Alt sınır (varsayılan -1000)' },
        zMaxMm: { type: 'number', description: 'Üst sınır (varsayılan 11000)' },
        depthMm: { type: 'number', description: 'Görüş derinliği (varsayılan 1000)' },
        flip: { type: 'boolean' },
        open: { type: 'boolean', description: 'Oluşturunca aç (varsayılan true)' },
        detailLevel: { type: 'string', description: 'Coarse, Medium, Fine (varsayılan)' },
      },
      required: ['p1', 'p2'],
    },
  },
  {
    name: 'create_plan',
    description: "Verilen mutlak kotta yatay kesen kat planı oluşturur (ad 'Claude - ...', detay Fine, kırpma kapalı) ve açar. Modeli değiştirir (yeni görünüş).",
    inputSchema: {
      type: 'object',
      properties: {
        cutMm: { type: 'number', description: 'Kesit kotu, mutlak mm' },
        name: { type: 'string' },
        level: { type: 'string', description: 'Bağlı kat (verilmezse kotun altındaki en yakın)' },
        aboveMm: { type: 'number', description: 'Üst sınır = kesit + bu (varsayılan 1000)' },
        belowMm: { type: 'number', description: 'Alt sınır/derinlik = kesit − bu (varsayılan 1000)' },
        detailLevel: { type: 'string' },
        open: { type: 'boolean' },
      },
      required: ['cutMm'],
    },
  },
  {
    name: 'create_3d_view',
    description: "3D görünüş ('Claude - ...'): kutu room (numara/ad, virgülle çok) / elementIds / minMm-maxMm; level verilirse z = kat..üst kat. perspective:true = oda içinden göz hizası (eyeMm/targetMm yoksa otomatik köşe → oda ortası). highlightIds (ya da highlight:true → elementIds) turuncu, diğerleri soluk ve seçili. hideCategories (ör. Ceilings, Roofs). outFile (mutlak .png) + widthPx ile resim; deleteAfter:true resimden sonra siler. from:'güney' gibi yön adı; room verilince duvarlar saydam. Varsayılan ShadingWithEdges, aks/kot/ışık kaynağı gizli, aynı adlı eski görünüşü değiştirir. lookAt:<id> = elemana karşıdan bak (göz noktasını en boş yönde kendisi bulur). clearView (varsayılan açık) göz–hedef arasını kapatan döşeme/duvarı yalnız o görüntüde gizler, 'hidden' ile bildirir. views:[{...}] + outDir = tek çağrıda birçok geçici görüntü (ekranda açılmaz, kendini siler).",
    inputSchema: {
      type: 'object',
      properties: {
        name: { type: 'string' },
        room: { type: 'string', description: "Oda numarası/adı ya da id; virgülle birden fazla. Ör. '101' veya 'Salon 101'" },
        level: { type: 'string', description: 'Kat adı; kutunun z aralığı ve oda araması için' },
        elementIds: { type: 'array', items: { type: 'number' } },
        marginMm: { type: 'number', description: 'Yatay pay (500)' },
        marginBelowMm: { type: 'number' }, marginAboveMm: { type: 'number' },
        minMm: { type: 'array', items: { type: 'number' } },
        maxMm: { type: 'array', items: { type: 'number' } },
        direction: { type: 'array', items: { type: 'number' }, description: 'İzometrik bakış yönü [dx,dy,dz]' },
        from: { type: 'string', description: "Bakılan taraf: güney, kuzeydoğu, batı, üst… (direction yerine)" },
        ghostWalls: { type: 'boolean', description: 'Duvar/kolon saydam (room verilince varsayılan true)' },
        wallTransparency: { type: 'number' },
        perspective: { type: 'boolean' },
        eyeMm: { type: 'array', items: { type: 'number' }, description: '[x,y] ya da [x,y,z mutlak]' },
        targetMm: { type: 'array', items: { type: 'number' } },
        eyeHeightMm: { type: 'number', description: 'Kat üstü göz yüksekliği (1600)' },
        highlightIds: { type: 'array', items: { type: 'number' } },
        highlight: { type: 'boolean' },
        fadeOthers: { type: 'boolean' }, fadeTransparency: { type: 'number' },
        hideCategories: { type: 'array', items: { type: 'string' } },
        hideAnnotations: { type: 'boolean' },
        displayStyle: { type: 'string', description: 'Wireframe, HLR, Shading, ShadingWithEdges (varsayılan), Realistic' },
        detailLevel: { type: 'string' },
        outFile: { type: 'string' }, widthPx: { type: 'number' },
        lookAt: { type: 'number', description: 'Karşıdan bakılacak eleman id' }, distanceMm: { type: 'number', description: 'lookAt uzaklığı (3500)' }, sideDeg: { type: 'number', description: 'lookAt yandan açı (15)' },
        clearView: { type: 'boolean' },
        views: { type: 'array', items: { type: 'object' }, description: 'Birden fazla geçici görüntü; ortak ayarlar dışarıda' }, outDir: { type: 'string', description: 'views için mutlak klasör' },
        deleteAfter: { type: 'boolean' }, replace: { type: 'boolean' },
        open: { type: 'boolean' }, select: { type: 'boolean' },
      },
    },
  },
  {
    name: 'set_view_props',
    description: "Görünüş ayarı: detailLevel, scale, displayStyle, discipline. Sadece 'Claude - ' görünüşleri; kullanıcının görünüşü için önce sor ve force:true ver.",
    inputSchema: {
      type: 'object',
      properties: {
        view: { type: 'string', description: 'Ad veya id (verilmezse aktif)' },
        detailLevel: { type: 'string' }, scale: { type: 'number' },
        displayStyle: { type: 'string' }, discipline: { type: 'string', description: 'Architectural, Structural, Coordination ...' },
        force: { type: 'boolean' },
      },
    },
  },
  {
    name: 'temp_view',
    description: "Geçici gizle / yalıt / sıfırla (Revit'teki HH/HI/HR; kaydedilmez). links:true tüm link ve CAD'leri kapsar. Bizim elemanları IFC'den ayırmak için kullan.",
    inputSchema: {
      type: 'object',
      properties: {
        mode: { type: 'string', description: 'hide (varsayılan), isolate, reset' },
        view: { type: 'string' },
        ids: { type: 'array', items: { type: 'number' } },
        categories: { type: 'array', items: { type: 'string' } },
        links: { type: 'boolean' },
      },
    },
  },
  {
    name: 'list_views',
    description: "Görünüşleri listeler: id, ad, tür, Claude'un mu, pafta no, detay, aktif mi.",
    inputSchema: { type: 'object', properties: { type: { type: 'string', description: 'ör. FloorPlan, Section, ThreeD' } } },
  },
  {
    name: 'delete_claude_views',
    description: "name, ids ya da all:true zorunlu. Adı 'Claude - ' ile başlayan görünüşleri siler (name verilirse sadece onu).",
    inputSchema: { type: 'object', properties: { ids: { type: 'array', items: { type: 'number' } }, all: { type: 'boolean' }, name: { type: 'string' } } },
  },
  {
    name: 'set_parameters',
    description: "Elemanların örnek parametrelerini ayarlar (uzunluk mm, açı derece). Modeli değiştirir; Ctrl+Z ile geri alınır.",
    inputSchema: {
      type: 'object',
      properties: { force: { type: 'boolean' },
        ids: { type: 'array', items: { type: 'number' } },
        params: { type: 'object', description: "{ 'Cross-Section Rotation': 180, 'Comments': 'x' }" },
      },
      required: ['ids', 'params'],
    },
  },
  {
    name: 'wall_type_layers',
    description: "Duvar tiplerinin katmanları (işlev, malzeme, mm). ids verilmezse tüm Basic duvar tipleri. Salt okunur.",
    inputSchema: { type: 'object', properties: { ids: { type: 'array', items: { type: 'number' } } } },
  },
  {
    name: 'create_wall_type',
    description: "MODELİ DEĞİŞTİRİR. Basic duvar tipini çoğaltıp çekirdek (Structure) katmanını coreMm yapar; sıva katmanları aynı kalır. Aynı adlı tip varsa günceller.",
    inputSchema: {
      type: 'object',
      properties: {
        fromTypeId: { type: 'number' }, name: { type: 'string' },
        coreMm: { type: 'number', description: 'Çekirdek katman kalınlığı, mm' },
        coreMaterial: { type: 'string', description: 'İsteğe bağlı: çekirdek malzemesi adı' },
      },
      required: ['fromTypeId', 'name', 'coreMm'],
    },
  },
  {
    name: 'change_type',
    description: "MODELİ DEĞİŞTİRİR. Elemanların tipini değiştirir. nonStructural:true duvarlarda Structural işaretini kaldırır. Ctrl+Z ile geri alınır.",
    inputSchema: {
      type: 'object',
      properties: { ids: { type: 'array', items: { type: 'number' } }, typeId: { type: 'number' }, nonStructural: { type: 'boolean' } },
      required: ['ids', 'typeId'],
    },
  },
  {
    name: 'select_elements',
    description: "Verilen id'deki elemanları Revit'te seçili yapar; istenirse onlara yakınlaştırır.",
    inputSchema: {
      type: 'object',
      properties: {
        ids: { type: 'array', items: { type: 'number' } },
        zoom: { type: 'boolean' },
      },
      required: ['ids'],
    },
  },
  {
    name: 'check_model',
    description: "Bütün modeli tarar, YALNIZ OKUR: iç içe giren elemanlar (clash, litre), yarım kalan duvarlar (gap: ucu/üstü/altı ile komşusu arasında küçük boşluk), duvarın görünen yüzüne çok yakın çelik (cover), kabul edilen taramadan beri değişenler (change). Akış: ilk modelde action:'classes' ile hangi tipin hangi sınıfa düştüğüne bak, gerekirse ayar dosyasını düzelt → 'scan' → bulguları kullanıcıya göster → 'accept' (bilinen hâl). Modeli değiştirdikten sonra expectedIds = bilerek değiştirdiklerin ile tekrar tara; 'unexpected' satırı varsa incele. Kullanıcı \"sahada böyle\" derse action:'ignore', no, reason. Bakmadıkları: çelik-çelik birleşimleri, tesisat, linkler, cephe/çatı paneli.",
    inputSchema: {
      type: 'object',
      properties: {
        action: { type: 'string', enum: ['scan', 'classes', 'accept', 'ignore'], description: "varsayılan 'scan'" },
        rules: { type: 'array', items: { type: 'string', enum: ['clash', 'gap', 'cover', 'change'] }, description: "yalnız bu kurallar (boş = hepsi; 'accept' için tam tarama gerekir)" },
        expectedIds: { type: 'array', items: { type: 'number' }, description: 'Bilerek değiştirilen elemanlar' },
        minor: { type: 'boolean', description: 'Önemsizleri de yaz (≤6 mm iç içe, asma tavan içinde kalan)' },
        no: { type: 'number', description: "ignore: son rapordaki satır numarası" },
        reason: { type: 'string', description: 'ignore: neden sorun değil' },
        settings: { type: 'string', description: 'Ayar dosyası (varsayılan %LOCALAPPDATA%\\ClaudeRevit\\check_model.json; yoksa hazır kurallar)' },
        modelKey: { type: 'string', description: "Tarama klasörünün adı (varsayılan dosya adı); 'farklı kaydet'ten sonra eski karşılaştırmayı sürdürmek için" },
        maxRows: { type: 'number' }, maxSeconds: { type: 'number', description: 'Süre sınırı (100)' },
      },
    },
  },
  // ---- Pencere yakalayıcı ve iş durumu: Revit bir pencerede beklerken de çalışır (kuyruk dışı)
  {
    name: 'job_status',
    description: 'Kuyruk dışı: 120 saniyeyi aşan komutun sonucunu sorar (id zaman aşımı mesajında yazar). id verilmezse son 15 işi listeler. Zaman aşan komutu tekrar göndermeden önce bunu çağır.',
    inputSchema: { type: 'object', properties: { id: { type: 'number' } } },
  },
  {
    name: 'revit_dialogs',
    description: "Revit'te açık pencereleri (başlık, metin, düğmeler) ve son pencere/uyarı olaylarını listeler. Kuyruk dışı: Revit bir diyalogda takılıyken de cevap verir. Zaman aşımında önce bunu çağır. Otomatik kurallar: %LOCALAPPDATA%\\ClaudeRevit\\dialog_kurallari.json.",
    inputSchema: { type: 'object', properties: {} },
  },
  {
    name: 'click_dialog',
    description: "Revit penceresindeki bir düğmeye basar (UI Automation; olmazsa fare). window = başlık parçası (boş = ana pencere dışındaki ilk eşleşen), button = düğme adı/parçası. Kullanıcı izni (19.12.2026): uyarıları ekran görüntüsüne/revit_dialogs'a bakıp seçebilirsin.",
    inputSchema: { type: 'object', properties: { window: { type: 'string' }, button: { type: 'string' } }, required: ['button'] },
  },
  // ---- revit-mcp'den uyarlananlar
  {
    name: 'run_code',
    description: "C# metot gövdesini Revit'te derleyip çalıştırır (Revit'i yeniden açmadan sorgu). Değişkenler: doc, uidoc, app, cikti (StringBuilder; cikti.AppendLine). 'return' ile değer döndür (Element/ElementId/liste özetlenir). VARSAYILAN SALT OKUNUR: değişiklikler geri alınır. write:true modeli değiştirir; yalnız kullanıcı onayıyla kullan. Uzunluklar Revit içinde feet.",
    inputSchema: {
      type: 'object',
      properties: {
        code: { type: 'string', description: 'Metot gövdesi, ör. return new FilteredElementCollector(doc).OfClass(typeof(Wall)).GetElementCount();' },
        write: { type: 'boolean', description: 'true = değişikliği kaydet (tek Ctrl+Z). Varsayılan false.' },
        usings: { type: 'string', description: "Ek using satırları, ör. 'using System.IO;'" },
        ownTransaction: { type: 'boolean', description: "true (write:true ile): sarmalayıcı işlem yok, betik kendi Transaction / StairsEditScope'unu açar. Uyarı yutucu: new UyariYut() (scope.Commit veya FailureHandlingOptions)." },
      },
      required: ['code'],
    },
  },
  {
    name: 'create_dimensions',
    description: "Plan/kesit görünüşünde zincir ölçü koyar. ids sırasıyla: aks (Grid), kat, referans düzlemi, duvar (yan yüz) veya aile örneği (kolon: merkez düzlemi). Çizgi 'line' [x1,y1,x2,y2] mm, yoksa ilk–son eleman arası + offsetMm. Yalnız 'Claude - ' görünüşleri (force:true hariç). Ölçü değerlerini mm döndürür.",
    inputSchema: {
      type: 'object',
      properties: {
        ids: { type: 'array', items: { type: 'number' } },
        view: { type: 'string', description: 'Görünüş adı/id; yoksa aktif görünüş' },
        line: { type: 'array', items: { type: 'number' } },
        offsetMm: { type: 'number', description: 'Varsayılan 1000' },
        wallFace: { type: 'string', enum: ['exterior', 'interior'] },
        force: { type: 'boolean' },
      },
      required: ['ids'],
    },
  },
  {
    name: 'material_quantities',
    description: 'Malzemeye göre metraj: kategori|malzeme başına eleman sayısı, alan m², hacim m³. category/categories ya da ids; level ile süz.',
    inputSchema: {
      type: 'object',
      properties: {
        category: { type: 'string' },
        categories: { type: 'array', items: { type: 'string' } },
        ids: { type: 'array', items: { type: 'number' } },
        level: { type: 'string' },
      },
    },
  },
  {
    name: 'color_by_parameter',
    description: "Görünüşte bir kategorinin elemanlarını parametre değerine göre renklendirir (parameter:'Type' = tip adı). Lejant (değer, adet, renk) döndürür. clear:true renkleri kaldırır. Yalnız 'Claude - ' görünüşleri (force:true hariç).",
    inputSchema: {
      type: 'object',
      properties: {
        category: { type: 'string' },
        parameter: { type: 'string' },
        view: { type: 'string' },
        clear: { type: 'boolean' },
        force: { type: 'boolean' },
      },
      required: ['category'],
    },
  },
  {
    name: 'tag_rooms',
    description: "Plan görünüşündeki etiketsiz (yerleşik, kapalı) odalara oda etiketi koyar. Yalnız 'Claude - ' görünüşleri (force:true hariç; kullanıcı görünüşü için onay al).",
    inputSchema: { type: 'object', properties: { view: { type: 'string' }, force: { type: 'boolean' } } },
  },
  {
    name: 'tag_walls',
    description: "Görünüşteki etiketsiz duvarlara duvar etiketi koyar (proje içinde Wall Tag ailesi yüklü olmalı). typeAny: tip adında geçenlerle süz. Yalnız 'Claude - ' görünüşleri (force:true hariç).",
    inputSchema: {
      type: 'object',
      properties: {
        view: { type: 'string' },
        typeAny: { type: 'array', items: { type: 'string' } },
        leader: { type: 'boolean' },
        force: { type: 'boolean' },
      },
    },
  },
  {
    name: 'filter_elements',
    description: "Gelişmiş sorgu: category (+level) + where şartları + box (mm). op: =, !=, >, <, >=, <=, contains, empty, notempty. Uzunluk mm, alan m², hacim m³ olarak karşılaştırılır; param:'Type' tip adı. show: döndürülecek parametre adları.",
    inputSchema: {
      type: 'object',
      properties: {
        category: { type: 'string' },
        level: { type: 'string' },
        where: {
          type: 'array',
          items: {
            type: 'object',
            properties: { param: { type: 'string' }, op: { type: 'string' }, value: { type: 'string' } },
            required: ['param'],
          },
        },
        box: {
          type: 'object',
          properties: { min: { type: 'array', items: { type: 'number' } }, max: { type: 'array', items: { type: 'number' } } },
        },
        show: { type: 'array', items: { type: 'string' } },
        limit: { type: 'number' },
      },
      required: ['category'],
    },
  },
];
const TOOL_NAMES = new Set(TOOLS.map((t) => t.name));

// --------------------------------------------------------------- Revit'e istek
function callRevit(command, args) {
  return new Promise((resolve, reject) => {
    const sock = net.createConnection({ host: HOST, port: PORT });
    let buf = '';
    let done = false;
    const finish = (fn, v) => { if (!done) { done = true; sock.destroy(); fn(v); } };

    sock.setEncoding('utf8');
    sock.setTimeout(TIMEOUT_MS, () => finish(reject, new Error('Revit zamanında yanıt vermedi.')));
    sock.on('connect', () => sock.write(JSON.stringify({ command, args: args || {} }) + '\n'));
    sock.on('data', (d) => {
      buf += d;
      const i = buf.indexOf('\n');
      if (i < 0) return;
      try {
        const msg = JSON.parse(buf.slice(0, i));
        if (msg.ok) finish(resolve, msg.result);
        else finish(reject, new Error(msg.error || 'Bilinmeyen hata'));
      } catch (e) {
        finish(reject, new Error('Revit yanıtı okunamadı: ' + e.message));
      }
    });
    sock.on('error', (e) => {
      if (e.code === 'ECONNREFUSED')
        finish(reject, new Error("Revit'e bağlanılamadı. Revit 2027 açık mı ve ClaudeRevit eklentisi yüklendi mi? (Revit'i açınca 'Always Load' seçilmiş olmalı.)"));
      else finish(reject, e);
    });
    sock.on('close', () => finish(reject, new Error('Revit bağlantısı beklenmedik şekilde kapandı.')));
  });
}

// --------------------------------------------------------------- MCP (JSON-RPC, stdio)
function send(obj) { process.stdout.write(JSON.stringify(obj) + '\n'); }
const reply = (id, result) => send({ jsonrpc: '2.0', id, result });
const replyError = (id, code, message) => send({ jsonrpc: '2.0', id, error: { code, message } });

async function handle(msg) {
  const { id, method, params } = msg;
  const isRequest = id !== undefined && id !== null;

  switch (method) {
    case 'initialize':
      return reply(id, {
        protocolVersion: (params && params.protocolVersion) || '2025-06-18',
        capabilities: { tools: {} },
        serverInfo: SERVER_INFO,
        instructions: "Revit 2027'ye bağlı araçlar. Uzunluklar mm, alanlar m². create_walls modeli değiştirir; kullanmadan önce kullanıcıya ne yapılacağını özetle.",
      });
    case 'ping':
      return reply(id, {});
    case 'tools/list':
      return reply(id, { tools: TOOLS });
    case 'tools/call': {
      const name = params && params.name;
      if (!TOOL_NAMES.has(name)) return replyError(id, -32602, 'Bilinmeyen araç: ' + name);
      try {
        const result = await callRevit(name, (params && params.arguments) || {});
        return reply(id, { content: [{ type: 'text', text: JSON.stringify(result) }] });
      } catch (e) {
        return reply(id, { content: [{ type: 'text', text: 'Hata: ' + e.message }], isError: true });
      }
    }
    default:
      if (method && method.startsWith('notifications/')) return; // yanıt gerekmez
      if (isRequest) return replyError(id, -32601, 'Desteklenmeyen metot: ' + method);
  }
}

const rl = readline.createInterface({ input: process.stdin, terminal: false });
rl.on('line', (line) => {
  if (!line.trim()) return;
  let msg;
  try { msg = JSON.parse(line); } catch { return log('Geçersiz JSON:', line.slice(0, 200)); }
  const batch = Array.isArray(msg) ? msg : [msg];
  for (const m of batch) {
    pending++;
    handle(m)
      .catch((e) => log('İşleme hatası:', e.stack || e))
      .finally(() => { pending--; if (closed && pending === 0) process.exit(0); });
  }
});
let pending = 0;
let closed = false;
rl.on('close', () => { closed = true; if (pending === 0) process.exit(0); });
log('hazır, Revit portu ' + PORT);
