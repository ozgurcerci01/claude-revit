using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>Kuyruktaki tek iş. Durum: 0 bekliyor, 1 çalışıyor, 2 bitti, 3 hata, 4 iptal.</summary>
    internal class Job
    {
        private static int _son;
        public readonly int Id = Interlocked.Increment(ref _son);
        public string Command;
        public JsonElement Args;
        public DateTime Queued = DateTime.Now;
        public DateTime? Started, Finished;
        public JsonElement? Result;
        public string Error;
        public readonly TaskCompletionSource<JsonElement> Tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _state;
        public int State => Volatile.Read(ref _state);
        public string StateName => new[] { "bekliyor", "çalışıyor", "bitti", "hata", "iptal" }[State];
        public bool TryStart() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;
        /// <summary>Yalnız henüz başlamamış iş iptal edilebilir.</summary>
        public bool TryCancel() => Interlocked.CompareExchange(ref _state, 4, 0) == 0;
        public void Done(bool ok) { Finished = DateTime.Now; Volatile.Write(ref _state, ok ? 2 : 3); }
    }

    /// <summary>
    /// Revit API sadece Revit'in kendi iş parçacığında kullanılabilir.
    /// TCP'den gelen istekler bu kuyruğa girer; ExternalEvent ile Revit boşta olduğunda çalıştırılır.
    /// Son 50 işin sonucu saklanır (job_status): zaman aşımından sonra da sonuç alınabilir.
    /// </summary>
    internal class CommandQueue : IExternalEventHandler
    {
        private readonly ConcurrentQueue<Job> _queue = new ConcurrentQueue<Job>();
        private readonly List<Job> _son = new List<Job>();
        private readonly ExternalEvent _event;

        public CommandQueue()
        {
            _event = ExternalEvent.Create(this);
        }

        public Job Enqueue(string command, JsonElement args)
        {
            var j = new Job { Command = command, Args = args };
            lock (_son) { _son.Add(j); if (_son.Count > 50) _son.RemoveAt(0); }
            _queue.Enqueue(j);
            _event.Raise();
            return j;
        }

        /// <summary>job_status (kuyruk dışı): id verilirse o işin sonucu, verilmezse son işlerin listesi.</summary>
        public object Status(JsonElement args)
        {
            lock (_son)
            {
                if (args.TryGetProperty("id", out var e) && e.TryGetInt32(out int id))
                {
                    var j = _son.FirstOrDefault(x => x.Id == id) ?? throw new ArgumentException("İş bulunamadı: " + id + " (son 50 iş saklanır).");
                    return new { id = j.Id, command = j.Command, state = j.StateName, seconds = Sure(j), error = j.Error, result = j.Result };
                }
                return new { jobs = _son.AsEnumerable().Reverse().Take(15).Select(j => new { id = j.Id, command = j.Command, state = j.StateName, at = j.Queued.ToString("HH:mm:ss"), seconds = Sure(j), error = j.Error }).ToList() };
            }
        }

        private static double? Sure(Job j) => j.Started == null ? (double?)null : Math.Round(((j.Finished ?? DateTime.Now) - j.Started.Value).TotalSeconds, 1);

        public void Execute(UIApplication app)
        {
            while (_queue.TryDequeue(out var j))
            {
                if (!j.TryStart()) { Log.Write("İptal edilmiş iş atlandı: " + j.Id + " " + j.Command); continue; }
                j.Started = DateTime.Now;
                try
                {
                    DialogWatch.TakeRollbacks();
                    DialogWatch.ClaudeBusy = true;
                    // Sonuç burada JSON'a çevrilir: içinde tembel sorgu/Revit nesnesi varsa Revit iş parçacığında okunur.
                    var res = JsonSerializer.SerializeToElement(Commands.Run(app, j.Command, j.Args), TcpBridge.JsonOut);
                    var geri = DialogWatch.TakeRollbacks();
                    j.Result = res;
                    if (geri.Count > 0)
                    {
                        string r = res.GetRawText(); if (r.Length > 1500) r = r.Substring(0, 1500) + "…";
                        throw new InvalidOperationException("REVIT İŞLEMİ GERİ ALDI, model değişmedi (birden çok işlem varsa yalnız hatalı olan): " + string.Join(" / ", geri.Distinct().Take(6)) + " | komutun çıktısı: " + r);
                    }
                    j.Done(true);
                    j.Tcs.SetResult(res);
                }
                catch (Exception ex)
                {
                    var geri = DialogWatch.TakeRollbacks();
                    string ek = geri.Count > 0 ? " | Revit hatası: " + string.Join(" / ", geri.Distinct().Take(6)) : "";
                    Log.Write("Komut hatası (" + j.Command + "): " + ex + ek);
                    j.Error = ex.Message + ek;
                    j.Done(false);
                    j.Tcs.SetException(ek == "" ? ex : new InvalidOperationException(ex.Message + ek));
                }
                finally { DialogWatch.ClaudeBusy = false; }
            }
        }

        public string GetName() => "ClaudeRevit komut kuyruğu";
    }
}
