using System;
using System.IO;

namespace ClaudeRevit
{
    /// <summary>
    /// %LOCALAPPDATA%\ClaudeRevit\ClaudeRevit.log dosyasına kısa kayıt tutar (sorun gidermek için).
    /// Revit %TEMP%'i oturuma özel klasöre yönlendirdiği için TEMP kullanılmıyor.
    /// </summary>
    internal static class Log
    {
        private static readonly object Lock = new object();
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeRevit");
        public static readonly string PathName = Path.Combine(Folder, "ClaudeRevit.log");

        public static void Write(string message)
        {
            try
            {
                lock (Lock)
                {
                    Directory.CreateDirectory(Folder);
                    var fi = new FileInfo(PathName);
                    if (fi.Exists && fi.Length > 5_000_000) File.Delete(PathName);  // büyümesin
                    File.AppendAllText(PathName, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + Environment.NewLine);
                }
            }
            catch { }
        }
    }
}
