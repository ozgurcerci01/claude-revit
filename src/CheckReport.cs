using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeRevit
{
    // check_model'in Revit'e bağlı OLMAYAN kısmı: ayarlar, sınıflama, iki tarama arasındaki fark, gruplama.
    // Geometri Commands.Check.cs'te. Burada Revit türü kullanılmaz ki Revit açmadan sınanabilsin.

    /// <summary>Sınıflama kuralı: verilen koşulların HEPSİ tutarsa eleman bu sınıftandır. İlk tutan kural geçerli.</summary>
    internal class CheckRule
    {
        public string Class { get; set; }
        /// <summary>Kategori adları, dilden bağımsız: "Walls", "OST_Walls". Boşsa her kategori.</summary>
        public List<string> Categories { get; set; }
        /// <summary>Tip adında (ailede "Aile Tip") aranan düzenli ifade; büyük/küçük harf ayırmaz.</summary>
        public string Name { get; set; }
        /// <summary>Taşıyıcı ve malzemesi beton mu (kolon, kiriş, duvar) / taşıyıcı döşeme mi.</summary>
        public bool? Concrete { get; set; }
        public bool? Curtain { get; set; }
        public double? MaxThicknessMm { get; set; }

        public bool Matches(CheckFacts f)
        {
            if (Categories != null && Categories.Count > 0 && !Categories.Any(c => string.Equals(Bare(c), f.Category, StringComparison.OrdinalIgnoreCase))) return false;
            if (Concrete.HasValue && Concrete.Value != f.Concrete) return false;
            if (Curtain.HasValue && Curtain.Value != f.Curtain) return false;
            if (MaxThicknessMm.HasValue && !(f.ThicknessMm <= MaxThicknessMm.Value + 0.01)) return false;
            return string.IsNullOrEmpty(Name) || Regex.IsMatch(f.Name ?? "", Name, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        internal static string Bare(string c) => c != null && c.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) ? c.Substring(4) : c;
    }

    /// <summary>Sınıflamanın baktığı bilgiler.</summary>
    internal class CheckFacts
    {
        public string Category, Name;
        public bool Concrete, Curtain;
        public double? ThicknessMm;
    }

    /// <summary>
    /// Ayarlar: %LOCALAPPDATA%\ClaudeRevit\check_model.json (yoksa varsayılanlar). Dosyadaki "classes" kuralları hazır kurallardan ÖNCE
    /// denenir; "pairs" hazır çiftlerin üzerine yazar (0 = o çifte bakma). Yazılmayan her şey varsayılan kalır.
    /// </summary>
    internal class CheckSettings
    {
        public List<CheckRule> Classes { get; set; } = new List<CheckRule>();
        /// <summary>"sınıf|sınıf" → bildirilecek en az ortak hacim (litre).</summary>
        public Dictionary<string, double> Pairs { get; set; } = new Dictionary<string, double>();
        /// <summary>Bu kalınlığa kadar duvar "cladding" (alçıpan, sıva), taşıyıcı olmayan döşeme "none" (kaplama) sayılır.</summary>
        public double CladdingMaxMm { get; set; } = 60;
        /// <summary>Duvar ucu/üstü/altı ile komşusu arasında bu aralıktaki boşluk "yarım kalmış" sayılır.</summary>
        public double GapMinMm { get; set; } = 6;
        public double GapMaxMm { get; set; } = 400;
        /// <summary>Duvarın içinden giden çeliğin önünde, görünen yüze kadar en az bu kadar kalmalı.</summary>
        public double SteelCoverMm { get; set; } = 50;
        /// <summary>Bu kadar ince iç içe girme önemsiz sayılır (rapor: minor).</summary>
        public double MinorMm { get; set; } = 6;

        internal static readonly string[] ClassNames =
            { "concrete", "wall", "cladding", "steel", "ceiling", "opening", "light", "sanitary", "furniture", "stair", "envelope", "filler", "none" };

        private static readonly Dictionary<string, double> DefaultPairs = new Dictionary<string, double>
        {
            { "cladding|concrete", 1 }, { "cladding|wall", 1 }, { "cladding|steel", 1 }, { "wall|concrete", 2 }, { "wall|wall", 5 }, { "steel|concrete", 5 },
            { "ceiling|concrete", 5 }, { "ceiling|steel", 5 }, { "ceiling|opening", 2 },
            { "opening|concrete", 2 }, { "opening|steel", 2 }, { "opening|wall", 2 }, { "opening|cladding", 2 }, { "opening|opening", 2 },
            { "light|concrete", 1 }, { "light|steel", 1 }, { "light|wall", 1 }, { "light|opening", 1 },
            { "sanitary|concrete", 3 }, { "sanitary|wall", 3 }, { "sanitary|opening", 2 },
            { "furniture|concrete", 3 }, { "furniture|wall", 3 }, { "furniture|steel", 3 }, { "furniture|cladding", 3 }, { "furniture|opening", 2 }, { "furniture|furniture", 5 },
            { "stair|wall", 3 }, { "stair|steel", 3 }, { "stair|cladding", 3 }, { "stair|ceiling", 3 },
        };   // wall|steel yok: hafif blok duvar çeliğe göre kesilerek örülür, iç içe olması olağandır; onun yerine "steel cover" kuralı bakar

        private List<CheckRule> _all;

        private IEnumerable<CheckRule> BuiltIn()
        {
            CheckRule R(string cls, params string[] cats) => new CheckRule { Class = cls, Categories = cats.ToList() };
            var r = R("none", "Walls"); r.Curtain = true; yield return r;
            r = R("concrete", "Walls"); r.Concrete = true; yield return r;
            r = R("cladding", "Walls"); r.MaxThicknessMm = CladdingMaxMm; yield return r;
            yield return R("wall", "Walls");
            r = R("none", "Floors"); r.Concrete = false; r.MaxThicknessMm = CladdingMaxMm; yield return r;
            yield return R("concrete", "Floors", "StructuralFoundation");
            r = R("concrete", "StructuralColumns", "StructuralFraming", "Columns"); r.Concrete = true; yield return r;
            yield return R("steel", "StructuralColumns", "StructuralFraming");
            yield return R("ceiling", "Ceilings");
            yield return R("opening", "Doors", "Windows");
            yield return R("light", "LightingFixtures");
            yield return R("sanitary", "PlumbingFixtures");
            yield return R("furniture", "Furniture", "FurnitureSystems", "Casework");
            yield return R("stair", "Stairs");
            yield return R("envelope", "CurtainWallPanels", "Roofs");
        }

        /// <summary>Malzeme sınıfı/adı dökme beton mu: gazbeton, beton blok gibi örme duvar malzemeleri sayılmaz.</summary>
        internal static bool IsConcreteText(string s) =>
            Regex.IsMatch(s ?? "", "concrete|beton", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            && !Regex.IsMatch(s ?? "", "aerated|gaz|masonry|block|blok|brick|cmu|bims", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Elemanın sınıfı; hiçbir kural tutmazsa "none" (karşılaştırılmaz).</summary>
        public string Classify(CheckFacts f)
        {
            _all ??= Classes.Concat(BuiltIn()).ToList();
            return _all.FirstOrDefault(r => r.Matches(f))?.Class ?? "none";
        }

        public static CheckSettings Load(string file)
        {
            var s = File.Exists(file)
                ? JsonSerializer.Deserialize<CheckSettings>(File.ReadAllText(file), new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) ?? new CheckSettings()
                : new CheckSettings();
            s.Classes ??= new List<CheckRule>();
            foreach (var r in s.Classes)
            {
                r.Class = (r.Class ?? "").Trim().ToLowerInvariant();
                if (!ClassNames.Contains(r.Class)) throw new ArgumentException("Ayar dosyasında bilinmeyen sınıf '" + r.Class + "'. Geçerli: " + string.Join(", ", ClassNames));
                if ((r.Categories == null || r.Categories.Count == 0) && string.IsNullOrEmpty(r.Name)) throw new ArgumentException("Ayar dosyasındaki '" + r.Class + "' kuralında categories ya da name olmalı.");
                try { Regex.IsMatch("", r.Name ?? ""); } catch (ArgumentException ex) { throw new ArgumentException("Ayar dosyasında bozuk düzenli ifade '" + r.Name + "': " + ex.Message); }
            }
            var pairs = new Dictionary<string, double>(DefaultPairs);
            foreach (var kv in s.Pairs ?? new Dictionary<string, double>())
            {
                var p = kv.Key.Split('|').Select(x => x.Trim().ToLowerInvariant()).ToArray();
                if (p.Length != 2 || !p.All(x => ClassNames.Contains(x) && x != "none")) throw new ArgumentException("Ayar dosyasında geçersiz çift '" + kv.Key + "' (ör. \"wall|concrete\").");
                string k = p[0] + "|" + p[1], t = p[1] + "|" + p[0];
                if (!pairs.ContainsKey(k) && pairs.ContainsKey(t)) k = t;   // ters yazılan çift iki kez bakılmasın
                if (kv.Value > 0) pairs[k] = kv.Value; else pairs.Remove(k);
            }
            s.Pairs = pairs;
            return s;
        }
    }

    /// <summary>Elemanın "fotoğrafı": iki tarama arasında neyin değiştiğini bulmak için. Kutu mm, hacim litre.</summary>
    internal class CheckSnap
    {
        public long Id { get; set; }
        public string Cat { get; set; }
        public string Type { get; set; }
        public double[] Box { get; set; }
        public double Lt { get; set; }
        public int Faces { get; set; }
        /// <summary>Görünmez ışık kaynağının [alt, üst] kotu, gövdenin altına göre; yoksa boş.</summary>
        public double[] Light { get; set; }
        public string Comment { get; set; }
    }

    internal class CheckFinding
    {
        /// <summary>clash | gap | cover</summary>
        public string Rule { get; set; }
        /// <summary>clash: "sınıf|sınıf"; gap: end | top | bottom; cover: steel</summary>
        public string Kind { get; set; }
        /// <summary>Asma tavanın üstünde kalıyor: görünmez.</summary>
        public bool Hidden { get; set; }
        public long A { get; set; }
        public long B { get; set; }
        public string AType { get; set; }
        public string BType { get; set; }
        public double Lt { get; set; }
        public double Mm { get; set; }
        public double[] Box { get; set; }
        public string Note { get; set; }
        public string Key() => Rule + "|" + Kind + "|" + A + "|" + B;
    }

    internal class CheckScan
    {
        public string Date { get; set; }
        public List<CheckSnap> Snaps { get; set; } = new List<CheckSnap>();
        public List<CheckFinding> Findings { get; set; } = new List<CheckFinding>();
    }

    internal class CheckIgnore
    {
        public string Key { get; set; }
        public string What { get; set; }
        public string Reason { get; set; }
        public string Date { get; set; }
    }

    internal class CheckChange
    {
        public string What { get; set; }
        public long Id { get; set; }
        public string Cat { get; set; }
        public string Type { get; set; }
        public string Detail { get; set; }
    }

    internal class CheckGroup
    {
        public int No { get; set; }
        /// <summary>major | normal | minor</summary>
        public string Severity { get; set; }
        public string What { get; set; }
        public string A { get; set; }
        public string B { get; set; }
        public int Count { get; set; }
        /// <summary>Kabul edilmiş hâlde (baseline) olmayan bulgu sayısı.</summary>
        public int New { get; set; }
        public double[] Mm { get; set; }
        public double Lt { get; set; }
        public List<CheckFinding> Items { get; set; }
    }

    internal static class CheckReport
    {
        internal static readonly JsonSerializerOptions Json = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private static readonly Dictionary<string, string> Tr = new Dictionary<string, string>
        {
            { "concrete", "beton" }, { "wall", "duvar" }, { "cladding", "kaplama" }, { "steel", "çelik" }, { "ceiling", "asma tavan" }, { "opening", "kapı/pencere" }, { "light", "lamba" },
            { "sanitary", "vitrifiye" }, { "furniture", "mobilya" }, { "stair", "merdiven" }, { "envelope", "dış kabuk" }, { "filler", "dolgu" },
        };

        internal static string Describe(CheckFinding f)
        {
            if (f.Rule == "clash") return string.Join(" × ", f.Kind.Split('|').Select(x => Tr.TryGetValue(x, out var t) ? t : x)) + " iç içe";
            if (f.Rule == "cover") return "çelik, duvarın görünen yüzüne çok yakın (mm = önünde kalan)";
            return "duvarın " + (f.Kind == "end" ? "ucu" : f.Kind == "top" ? "üstü" : "altı") + " boş kalmış" + (f.Hidden ? " (asma tavan içinde)" : "");
        }

        /// <summary>İki tarama arasındaki fark.</summary>
        internal static List<CheckChange> Diff(List<CheckSnap> old, List<CheckSnap> now)
        {
            var A = old.ToDictionary(x => x.Id); var B = now.ToDictionary(x => x.Id); var d = new List<CheckChange>();
            void Add(string what, CheckSnap x, string det) => d.Add(new CheckChange { What = what, Id = x.Id, Cat = x.Cat, Type = x.Type, Detail = det });
            string Cut(string s) => s == null ? "" : s.Length > 40 ? s.Substring(0, 40) + "…" : s;
            string Sign(double v) => (v > 0 ? "+" : "") + v;
            foreach (var y in now)
            {
                if (!A.TryGetValue(y.Id, out var x)) { Add("yeni", y, ""); continue; }
                if (x.Type != y.Type) Add("tipi değişti", y, x.Type + " → " + y.Type);
                var df = y.Box.Select((v, k) => v - x.Box[k]).ToArray();
                if (df.Max(Math.Abs) > 1)
                {
                    bool moved = Enumerable.Range(0, 3).All(k => Math.Abs(df[k] - df[k + 3]) <= 2);
                    string[] ax = { "x0", "y0", "z0", "x1", "y1", "z1" };
                    Add(moved ? "taşındı" : "boyu değişti", y, moved ? $"x {df[0]} y {df[1]} z {df[2]} mm"
                        : "kenarlar " + string.Join(" ", df.Select((v, k) => (v, k)).Where(q => Math.Abs(q.v) > 1).Select(q => ax[q.k] + " " + Sign(q.v))) + " mm");
                }
                else if (Math.Abs(x.Lt - y.Lt) > Math.Max(0.5, x.Lt * 0.002) || x.Faces != y.Faces) Add("içi değişti (delik, birleşim, katman)", y, $"{x.Lt} → {y.Lt} lt");
                if (!(x.Light ?? Array.Empty<double>()).SequenceEqual(y.Light ?? Array.Empty<double>())) Add("ışık kaynağı kaydı", y, $"gövde altına göre [{string.Join(", ", x.Light ?? Array.Empty<double>())}] → [{string.Join(", ", y.Light ?? Array.Empty<double>())}] mm");
                if ((x.Comment ?? "") != (y.Comment ?? "")) Add("yorumu değişti", y, "\"" + Cut(x.Comment) + "\" → \"" + Cut(y.Comment) + "\"");
            }
            foreach (var x in old) if (!B.ContainsKey(x.Id)) Add("SİLİNDİ", x, "");
            return d;
        }

        /// <summary>Aynı türden bulguları tek satırda toplar; yeni ve önemli olan üstte. ignored: kabul listesinden düşen sayısı.</summary>
        internal static List<CheckGroup> Group(List<CheckFinding> all, CheckScan baseline, ICollection<string> ignore, CheckSettings s, out int ignored)
        {
            var known = new HashSet<string>((baseline?.Findings ?? new List<CheckFinding>()).Select(f => f.Key()));
            var open = all.Where(f => !ignore.Contains(f.Key())).ToList(); ignored = all.Count - open.Count;
            var groups = open.GroupBy(f => string.Join("|", f.Rule, f.Kind, f.Hidden, f.AType, f.BType)).Select(g =>
            {
                var l = g.OrderByDescending(f => f.Lt).ThenByDescending(f => f.Mm).ToList(); var b = l[0];
                double maxMm = l.Max(f => f.Mm), maxLt = l.Max(f => f.Lt);
                string sev = b.Hidden || (b.Rule == "clash" && maxMm <= s.MinorMm) ? "minor"
                    : (b.Rule == "clash" && maxLt >= 5 && b.Kind.Split('|').Any(x => x == "concrete" || x == "steel")) || (b.Rule == "gap" && b.Kind == "end") || b.Rule == "cover" ? "major" : "normal";
                return new CheckGroup
                {
                    Severity = sev, What = Describe(b), A = b.AType, B = b.BType, Count = l.Count, New = baseline == null ? 0 : l.Count(f => !known.Contains(f.Key())),
                    Mm = new[] { l.Min(f => f.Mm), maxMm }, Lt = Math.Round(l.Sum(f => f.Lt)), Items = l
                };
            }).OrderByDescending(g => g.New > 0).ThenBy(g => g.Severity == "major" ? 0 : g.Severity == "normal" ? 1 : 2).ThenByDescending(g => g.Lt).ThenByDescending(g => g.Count).ToList();
            for (int i = 0; i < groups.Count; i++) groups[i].No = i + 1;
            return groups;
        }

        internal static T Read<T>(string file) where T : class => File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllText(file)) : null;
        internal static void Write(string file, object o) { Directory.CreateDirectory(Path.GetDirectoryName(file)); File.WriteAllText(file, JsonSerializer.Serialize(o, o.GetType(), Json)); }
    }
}
