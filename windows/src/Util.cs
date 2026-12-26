// Paths, log file, small helpers.

using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace Fanctl
{
    public static class Paths
    {
        public const string DefaultPipe = "fanctl";
        public const string DryPipe = "fanctl-dry-run";
        public static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "fanctl");
        public static readonly string Config = Path.Combine(Data, "fanctl.toml");
        /// Original fan state while fanctl is in control. Exists only as long as something has to be handed back.
        public static readonly string State = Path.Combine(Data, "fanctl.state");
        public static readonly string LogFile = Path.Combine(Data, "fanctl.log");
        public static readonly string App = AppDomain.CurrentDomain.BaseDirectory;
    }

    public static class Files
    {
        /// Write to a temporary file and swap it in, so a crash never leaves half a file.
        public static void WriteAtomic(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            using (FileStream f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] b = new UTF8Encoding(false).GetBytes(text);
                f.Write(b, 0, b.Length);
                f.Flush(true);
            }
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }
    }

    public static class Clock
    {
        /// Monotonic seconds
        public static double Now { get { return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency; } }
    }

    /// Console in the foreground, C:\ProgramData\fanctl\fanctl.log in the service.
    public static class Log
    {
        const long MaxSize = 256 * 1024;
        public static bool ToFile;

        public static void Line(string s)
        {
            if (!ToFile) { Console.Error.WriteLine(s); return; }
            try
            {
                FileInfo fi = new FileInfo(Paths.LogFile);
                if (fi.Exists && fi.Length > MaxSize)
                {
                    File.Delete(Paths.LogFile + ".old");
                    fi.MoveTo(Paths.LogFile + ".old");
                }
                File.AppendAllText(Paths.LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + s + "\r\n", Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static class Admin
    {
        public static bool Is
        {
            get
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }
    }
}
