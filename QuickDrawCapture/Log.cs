using System;
using System.IO;

namespace QuickDrawCapture
{
    // Small diagnostic log: %AppData%\QuickDrawCapture\log.txt (kept below ~512 KB).
    public static class Log
    {
        static readonly object _lock = new object();
        public static string PathFile => System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuickDrawCapture", "log.txt");

        public static void Write(string msg)
        {
            try
            {
                lock (_lock)
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathFile));
                    var fi = new FileInfo(PathFile);
                    if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
                    File.AppendAllText(PathFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + msg + Environment.NewLine);
                }
            }
            catch
            {
                try { File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "QuickDrawCapture-log.txt"), DateTime.Now + "  " + msg + Environment.NewLine); } catch { }
            }
        }
    }
}
