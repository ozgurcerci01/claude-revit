using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace ClaudeRevit
{
    /// <summary>
    /// Revit pencere/uyarı yakalayıcı: bilgisayar başında kimse yokken Revit'te açılan
    /// pencereler komutları kilitliyordu. Üç parça:
    ///  1) DialogBoxShowing: her pencereyi kayda alır; kurallar dosyasında (dialog_kurallari.json)
    ///     eşleşen varsa kendiliğinden cevaplar.
    ///  2) FailuresProcessing: Claude komutu çalışırken çıkan yalnız-uyarıları (warning) siler, kayda alır.
    ///  3) Kuyruk dışı (TCP iş parçacığında) komutlar: revit_dialogs = Revit'in açık pencereleri ve
    ///     düğmeleri (UI Automation); click_dialog = pencere + düğme adına göre tıklar. Revit bir
    ///     pencerede beklerken de çalışır.
    /// </summary>
    internal static class DialogWatch
    {
        internal static volatile bool ClaudeBusy;
        // Claude komutunda Revit hatası çıkınca geri alınan işlemlerin hata metinleri (CommandQueue okur).
        private static readonly ConcurrentQueue<string> Rollbacks = new ConcurrentQueue<string>();
        internal static List<string> TakeRollbacks() { var l = new List<string>(); while (Rollbacks.TryDequeue(out var s)) l.Add(s); return l; }
        private static readonly ConcurrentQueue<object> Recent = new ConcurrentQueue<object>();
        private static string RulesPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeRevit", "dialog_kurallari.json");

        // Özellik (property) olmalı: System.Text.Json alanları (field) yazmaz/okumaz → dosya "[{}]" kalıyordu.
        private class Rule { public string Match { get; set; } public int Result { get; set; } public string Note { get; set; } }

        // Hazır kural YOK: pencereyi kendiliğinden cevaplamak (ör. "kaydetmedin" hatırlatmasında kaydetmek) kullanıcının kararıdır.
        // Örnek kural README'de; Match = pencere kimliği ya da metninin parçası, Result = basılacak düğmenin kodu.
        private static readonly Rule[] Defaults = Array.Empty<Rule>();

        internal static void Attach(UIControlledApplication app)
        {
            app.DialogBoxShowing += OnDialog;
            app.ControlledApplication.FailuresProcessing += OnFailures;
            if (!File.Exists(RulesPath))
            {
                try { File.WriteAllText(RulesPath, JsonSerializer.Serialize(Defaults, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }

        private static List<Rule> LoadRules()
        {
            try { return JsonSerializer.Deserialize<List<Rule>>(File.ReadAllText(RulesPath)) ?? Defaults.ToList(); }
            catch { return Defaults.ToList(); }
        }

        private static void Remember(object o)
        {
            Recent.Enqueue(o);
            while (Recent.Count > 50 && Recent.TryDequeue(out _)) { }
        }

        private static void OnDialog(object sender, DialogBoxShowingEventArgs e)
        {
            try
            {
                string msg = (e as TaskDialogShowingEventArgs)?.Message ?? (e as MessageBoxShowingEventArgs)?.Message ?? "";
                string kind = e.GetType().Name.Replace("ShowingEventArgs", "");
                string id = e.DialogId ?? "";
                string hay = id + " | " + msg;
                var rule = LoadRules().FirstOrDefault(r => !string.IsNullOrEmpty(r.Match) && hay.IndexOf(r.Match, StringComparison.OrdinalIgnoreCase) >= 0);
                string action = "bekliyor (kural yok)";
                if (rule != null)
                {
                    e.OverrideResult(rule.Result);
                    action = "otomatik: " + rule.Result + " (" + rule.Note + ")";
                }
                Remember(new { time = DateTime.Now.ToString("HH:mm:ss"), kind, dialogId = id, message = Trim(msg), claudeBusy = ClaudeBusy, action });
                Log.Write($"Pencere [{kind}] {id}: {Trim(msg)} -> {action}");
            }
            catch (Exception ex) { Log.Write("DialogWatch hata: " + ex.Message); }
        }

        private static void OnFailures(object sender, FailuresProcessingEventArgs e)
        {
            try
            {
                var fa = e.GetFailuresAccessor();
                var msgs = fa.GetFailureMessages();
                if (msgs.Count == 0) return;
                var texts = msgs.Select(m => m.GetSeverity() + ": " + m.GetDescriptionText()).Distinct().ToList();
                bool onlyWarnings = msgs.All(m => m.GetSeverity() == FailureSeverity.Warning);
                string action = "Revit'e bırakıldı";
                if (ClaudeBusy && onlyWarnings)
                {
                    fa.DeleteAllWarnings();
                    action = "uyarılar silindi (Claude komutu)";
                }
                else if (ClaudeBusy && e.GetProcessingResult() == FailureProcessingResult.ProceedWithRollBack) action = "komut kendisi geri alıyor";
                else if (ClaudeBusy)
                {   // Hata penceresi açılıp kuyruğu 120 sn kilitlemesin: işlemi geri al, metni komuta ilet.
                    var o = fa.GetFailureHandlingOptions();
                    o.SetClearAfterRollback(true); o.SetForcedModalHandling(false);
                    fa.SetFailureHandlingOptions(o);
                    e.SetProcessingResult(FailureProcessingResult.ProceedWithRollBack);
                    foreach (var m in msgs.Where(m => m.GetSeverity() != FailureSeverity.Warning))
                    {
                        string ids = string.Join(",", m.GetFailingElementIds().Take(5).Select(i => i.Value));
                        Rollbacks.Enqueue(Trim(m.GetDescriptionText()) + (ids == "" ? "" : " [" + ids + "]"));
                    }
                    action = "işlem geri alındı (Claude komutu)";
                }
                Remember(new { time = DateTime.Now.ToString("HH:mm:ss"), kind = "Failure", messages = texts.Take(5).ToList(), count = msgs.Count, claudeBusy = ClaudeBusy, action });
                Log.Write("Uyarı (" + msgs.Count + "): " + string.Join(" / ", texts.Take(3)) + " -> " + action);
            }
            catch (Exception ex) { Log.Write("FailuresProcessing hata: " + ex.Message); }
        }

        private static string Trim(string s) => s == null ? "" : (s.Length > 300 ? s.Substring(0, 300) + "…" : s).Replace("\r", " ").Replace("\n", " ");

        // ---------- Kuyruk dışı komutlar (TCP iş parçacığı) ----------

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern void mouse_event(int f, int x, int y, int d, int e);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
        private delegate bool EnumProc(IntPtr h, IntPtr l);

        private static List<IntPtr> RevitWindows()
        {
            uint me = (uint)Process.GetCurrentProcess().Id;
            var list = new List<IntPtr>();
            EnumWindows((h, l) => { GetWindowThreadProcessId(h, out uint pid); if (pid == me && IsWindowVisible(h)) list.Add(h); return true; }, IntPtr.Zero);
            return list;
        }

        private static readonly ControlType[] Clickable = { ControlType.Button, ControlType.Hyperlink, ControlType.ListItem, ControlType.RadioButton, ControlType.CheckBox };

        /// <summary>Ana Revit penceresi dışındaki görünür pencereler + düğmeleri + metinleri; son olaylar.</summary>
        internal static object ListDialogs()
        {
            var main = Process.GetCurrentProcess().MainWindowHandle;
            var wins = new List<object>();
            foreach (var h in RevitWindows())
            {
                if (h == main) continue;
                try
                {
                    var el = AutomationElement.FromHandle(h);
                    var title = el.Current.Name;
                    var r = el.Current.BoundingRectangle;
                    if (r.Width < 60 || r.Height < 40) continue;
                    var all = el.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                    var buttons = new List<string>(); var texts = new List<string>();
                    foreach (AutomationElement c in all)
                    {
                        var n = c.Current.Name; if (string.IsNullOrWhiteSpace(n)) continue;
                        if (Clickable.Contains(c.Current.ControlType)) { if (!buttons.Contains(n)) buttons.Add(n); }
                        else if (c.Current.ControlType == ControlType.Text && texts.Count < 15 && !texts.Contains(n)) texts.Add(n);
                    }
                    if (string.IsNullOrEmpty(title) && buttons.Count == 0) continue;
                    wins.Add(new { title, size = $"{(int)r.Width}x{(int)r.Height}", texts, buttons });
                }
                catch { }
            }
            return new { openWindows = wins, recentEvents = Recent.ToArray().Reverse().Take(15).ToList(), rulesFile = RulesPath };
        }

        /// <summary>Başlığı (parça) eşleşen penceredeki, adı (parça) eşleşen düğmeye basar: önce Invoke/Select, olmazsa fare tıklaması.</summary>
        internal static object ClickDialog(JsonElement args)
        {
            string wt = args.TryGetProperty("window", out var w) ? w.GetString() ?? "" : "";
            string bt = args.TryGetProperty("button", out var b) ? b.GetString() ?? "" : "";
            if (bt == "") throw new InvalidOperationException("'button' gerekli.");
            var main = Process.GetCurrentProcess().MainWindowHandle;
            // Önce tam ad; parça eşleşmesi yalnız tek aday varsa ("Save" → "Do not save" basılmasın). Ana pencere yalnız başka aday yoksa.
            var tam = new List<(IntPtr h, AutomationElement el, AutomationElement c, string n)>(); var parca = new List<(IntPtr h, AutomationElement el, AutomationElement c, string n)>();
            foreach (bool ana in new[] { false, true })
            {
                if (ana && (wt == "" || tam.Count + parca.Count > 0)) break;
                foreach (var h in RevitWindows())
                {
                    if ((h == main) != ana) continue;
                    var el = AutomationElement.FromHandle(h);
                    if (wt != "" && (el.Current.Name ?? "").IndexOf(wt, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    foreach (AutomationElement c in el.FindAll(TreeScope.Descendants, Condition.TrueCondition))
                    {
                        var n = c.Current.Name ?? "";
                        if (!Clickable.Contains(c.Current.ControlType)) continue;
                        if (n.Trim().Equals(bt.Trim(), StringComparison.OrdinalIgnoreCase)) tam.Add((h, el, c, n));
                        else if (n.IndexOf(bt, StringComparison.OrdinalIgnoreCase) >= 0) parca.Add((h, el, c, n));
                    }
                }
            }
            if (tam.Count == 0 && parca.Select(x => x.n).Distinct().Count() > 1)
                throw new InvalidOperationException($"'{bt}' birden fazla düğmeye uyuyor, basılmadı: " + string.Join(" | ", parca.Select(x => x.n).Distinct().Take(8)) + ". Tam adını ver.");
            if (tam.Select(x => x.h).Distinct().Count() > 1)
                throw new InvalidOperationException($"'{bt}' birden fazla pencerede var, basılmadı: " + string.Join(" | ", tam.Select(x => x.el.Current.Name).Distinct().Take(8)) + ". 'window' ver.");
            if (tam.Count + parca.Count > 0)
            {
                var (h, el, c, n) = tam.Count > 0 ? tam[0] : parca[0];
                string how;
                if (c.TryGetCurrentPattern(InvokePattern.Pattern, out var ip)) { ((InvokePattern)ip).Invoke(); how = "invoke"; }
                else if (c.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp)) { ((SelectionItemPattern)sp).Select(); how = "select"; }
                else
                {
                    var r = c.Current.BoundingRectangle;
                    SetForegroundWindow(h);
                    SetCursorPos((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2));
                    System.Threading.Thread.Sleep(150);
                    mouse_event(2, 0, 0, 0, 0); mouse_event(4, 0, 0, 0, 0);
                    how = "fare";
                }
                Log.Write($"click_dialog: '{el.Current.Name}' -> '{n}' ({how})");
                return new { clicked = n, window = el.Current.Name, how };
            }
            throw new InvalidOperationException($"Pencere/düğme bulunamadı: '{wt}' / '{bt}'. Önce revit_dialogs.");
        }
    }
}
