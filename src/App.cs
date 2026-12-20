using System;
using Autodesk.Revit.UI;

namespace ClaudeRevit
{
    /// <summary>
    /// Revit açılınca çalışır: komut kuyruğunu ve yerel TCP dinleyicisini başlatır.
    /// Sadece 127.0.0.1 (bu bilgisayar) dinlenir; dışarıdan bağlantı kabul edilmez.
    /// </summary>
    public class App : IExternalApplication
    {
        public const int Port = 48884;

        internal static CommandQueue Queue;
        internal static TcpBridge Server;

        public Result OnStartup(UIControlledApplication application)
        {
            try
            {
                Queue = new CommandQueue();
                Server = new TcpBridge(Port, Queue);
                Server.Start();
                DialogWatch.Attach(application);
                Log.Write("ClaudeRevit başladı, port " + Port);
            }
            catch (Exception ex)
            {
                // Eklenti hatası Revit'i asla durdurmasın.
                Log.Write("Başlatma hatası: " + ex);
            }
            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            try { Server?.Stop(); } catch { }
            return Result.Succeeded;
        }
    }
}
