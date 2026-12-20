using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Tasks;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>
    /// Revit API sadece Revit'in kendi iş parçacığında kullanılabilir.
    /// TCP'den gelen istekler bu kuyruğa girer; ExternalEvent ile Revit boşta olduğunda çalıştırılır.
    /// </summary>
    internal class CommandQueue : IExternalEventHandler
    {
        private class Pending
        {
            public string Command;
            public JsonElement Args;
            public TaskCompletionSource<object> Tcs;
        }

        private readonly ConcurrentQueue<Pending> _queue = new ConcurrentQueue<Pending>();
        private readonly ExternalEvent _event;

        public CommandQueue()
        {
            _event = ExternalEvent.Create(this);
        }

        public Task<object> Enqueue(string command, JsonElement args)
        {
            var p = new Pending
            {
                Command = command,
                Args = args,
                Tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            _queue.Enqueue(p);
            _event.Raise();
            return p.Tcs.Task;
        }

        public void Execute(UIApplication app)
        {
            while (_queue.TryDequeue(out var p))
            {
                try
                {
                    DialogWatch.ClaudeBusy = true;
                    p.Tcs.SetResult(Commands.Run(app, p.Command, p.Args));
                }
                catch (Exception ex)
                {
                    Log.Write("Komut hatası (" + p.Command + "): " + ex);
                    p.Tcs.SetException(ex);
                }
                finally { DialogWatch.ClaudeBusy = false; }
            }
        }

        public string GetName() => "ClaudeRevit komut kuyruğu";
    }
}
