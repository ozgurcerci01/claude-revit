using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ClaudeRevit
{
    /// <summary>
    /// 127.0.0.1:Port üzerinde satır bazlı JSON dinler.
    /// İstek:  {"command":"list_rooms","args":{...}}
    /// Yanıt:  {"ok":true,"result":...}  veya  {"ok":false,"error":"..."}
    /// </summary>
    internal class TcpBridge
    {
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(120);

        internal static readonly JsonSerializerOptions JsonOut = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        };

        private readonly int _port;
        private readonly CommandQueue _queue;
        private TcpListener _listener;
        private CancellationTokenSource _cts;

        public TcpBridge(int port, CommandQueue queue)
        {
            _port = port;
            _queue = queue;
        }

        public void Start()
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, _port);
            try
            {
                _listener.Start();
            }
            catch (SocketException ex)
            {
                // Büyük ihtimalle ikinci bir Revit açık; ilk açılan bağlantıyı tutar.
                Log.Write("Port " + _port + " kullanılamadı (başka bir Revit açık olabilir): " + ex.Message);
                _listener = null;
                return;
            }
            Task.Run(() => AcceptLoop(_cts.Token));
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
        }

        private async Task AcceptLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct);
                }
                catch
                {
                    if (ct.IsCancellationRequested) return;
                    continue;
                }
                _ = Task.Run(() => HandleClient(client, ct));
            }
        }

        private async Task HandleClient(TcpClient client, CancellationToken ct)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
            {
                try
                {
                    string line;
                    while ((line = await reader.ReadLineAsync(ct)) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        if (line.TrimStart()[0] != '{')
                        {   // JSON değil: tarayıcı (HTTP) ya da başka program. Gövdesindeki komut çalışmasın diye bağlantı kapanır.
                            Log.Write("JSON olmayan bağlantı reddedildi: " + (line.Length > 80 ? line.Substring(0, 80) : line));
                            return;
                        }
                        string response = await Process(line);
                        await writer.WriteLineAsync(response);
                    }
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested) Log.Write("Bağlantı hatası: " + ex.Message);
                }
            }
        }

        private async Task<string> Process(string line)
        {
            try
            {
                using (var doc = JsonDocument.Parse(line))
                {
                    var root = doc.RootElement;
                    string command = root.TryGetProperty("command", out var c) ? c.GetString() : null;
                    if (string.IsNullOrEmpty(command))
                        return Fail("İstekte 'command' yok.");

                    JsonElement args = root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object
                        ? a.Clone()
                        : JsonDocument.Parse("{}").RootElement.Clone();

                    // Kuyruk dışı: Revit bir pencerede beklerken de çalışır.
                    if (command == "revit_dialogs")
                        return JsonSerializer.Serialize(new { ok = true, result = DialogWatch.ListDialogs() }, JsonOut);
                    if (command == "click_dialog")
                        return JsonSerializer.Serialize(new { ok = true, result = DialogWatch.ClickDialog(args) }, JsonOut);

                    if (command == "job_status")
                        return JsonSerializer.Serialize(new { ok = true, result = _queue.Status(args) }, JsonOut);

                    var job = _queue.Enqueue(command, args);
                    var task = job.Tcs.Task;
                    var finished = await Task.WhenAny(task, Task.Delay(CommandTimeout));
                    if (finished != task)
                    {
                        bool iptal = job.TryCancel();   // önce iptal: pencere listesi saniyeler sürebilir, o arada iş başlamasın
                        string open = "";
                        try { open = " Açık pencereler: " + JsonSerializer.Serialize(DialogWatch.ListDialogs(), JsonOut); } catch { }
                        if (iptal)
                            return Fail("Revit 120 saniye içinde komuta başlayamadı; komut İPTAL edildi, model değişmedi. Revit meşgul ya da açık bir pencere bekliyor (revit_dialogs / click_dialog)." + open);
                        return Fail("Komut 120 saniyeyi aştı ve hâlâ çalışıyor. TEKRAR GÖNDERME: job_status {id:" + job.Id + "} ile sonucu sor." + open);
                    }

                    JsonElement result = await task;
                    return JsonSerializer.Serialize(new { ok = true, result }, JsonOut);
                }
            }
            catch (Exception ex)
            {
                var inner = ex is AggregateException ae && ae.InnerException != null ? ae.InnerException : ex;
                return Fail(inner.Message);
            }
        }

        private static string Fail(string message) =>
            JsonSerializer.Serialize(new { ok = false, error = message }, JsonOut);
    }
}
