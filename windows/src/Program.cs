// fanctl for Windows – fan control for the NCT6687D on MSI boards + NVIDIA GPUs.
// Port of https://github.com/craftking3665/fanctl (MIT License, Copyright (c) 2026 craftking3665).
//
// A single thread. Each tick (default 1 s) reads a few sensors and writes fan duties only
// when they change. Between ticks it sleeps and wakes up immediately when a command arrives.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;

[assembly: System.Reflection.AssemblyTitle("fanctl")]
[assembly: System.Reflection.AssemblyProduct("fanctl für Windows")]
[assembly: System.Reflection.AssemblyVersion(Fanctl.Program.Version + ".0")]

namespace Fanctl
{
    public static class Program
    {
        public const string Version = "0.1.0";
        public const string ServiceName = "fanctl";

        /// Set by Ctrl+C, closing the window, or the service being stopped
        public static readonly ManualResetEvent Stop = new ManualResetEvent(false);
        static readonly ManualResetEvent done = new ManualResetEvent(false);
        static readonly AutoResetEvent resumed = new AutoResetEvent(false), suspend = new AutoResetEvent(false), suspended = new AutoResetEvent(false);
        static long ticks; // progress marker for the watchdog
        static double bootUntil;

        /// The service may start before the drivers are ready: true = waited a moment, try again.
        public static bool RetryAtBoot()
        {
            if (Clock.Now >= bootUntil) return false;
            if (Stop.WaitOne(500)) throw new FanctlException("abgebrochen");
            Interlocked.Increment(ref ticks);
            return true;
        }

        delegate bool CtrlHandler(int type);
        [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(CtrlHandler h, bool add);
        static readonly CtrlHandler onCtrl = delegate
        {
            // Closing the window kills the process as soon as this returns: hand the fans back first.
            Stop.Set();
            done.WaitOne(4500);
            return true;
        };

        const string Usage = @"fanctl {0} – Lüftersteuerung

Aufruf: fanctl [-c DATEI] BEFEHL

Dienst / Einrichtung:
  detect                 Gefundene Chips, Sensoren, Lüfter und Grafikkarten zeigen (Administrator)
  check                  Konfiguration prüfen und einmal durchrechnen (schreibt nichts)
  run [--dry-run]        Regelung starten (Administrator; --dry-run schreibt nichts)
  calibrate [KANAL]      Lüfter vermessen: Zuordnung, max. Drehzahl, Stopp/Anlauf (Administrator)
  restore                Lüfter an BIOS/Treiber zurückgeben (nach einem Absturz)

Steuern (spricht mit dem laufenden Dienst):
  status                 Temperaturen, Lüfter, Modus
  boost [SEK|off]        Alle Lüfter auf 100 % (sonst 30 s, 0 = bis 'auto')
  set LÜFTER|all PROZENT [SEK]
                         Lüfter fest einstellen (auf Wunsch nur für eine Weile)
  auto [LÜFTER|all]      Zurück zu den Kurven (beendet auch den Boost)
  profile [NAME]         Profile zeigen / wechseln (bleibt nach Neustart erhalten)
  json [brief]           Zustand als JSON (für das Lüfter-Fenster)

Automatik (Profil nach Uhrzeit / Programm, die erste passende Regel gewinnt):
  automation [on|off]    Zeigen / einschalten / ausschalten
  rules                  Regeln zeigen (▶ = gerade aktiv)
  rule add time VON BIS PROFIL [TAGE]
                         z. B. rule add time 22:00 07:00 quiet mo-fr
  rule add program NAME PROFIL
                         z. B. rule add program cs2 gaming · blender* · @steam
  rule del|up|down N     Regel löschen / Rang ändern

Optionen:
  -c, --config DATEI     Konfiguration (sonst {1})
  -n, --dry-run          Nur rechnen, nichts schreiben
";

        /// The console's code page usually has no '→' or '▶'; when the output goes to a file or
        /// another program, replace them instead of printing question marks.
        sealed class PlainWriter : TextWriter
        {
            readonly TextWriter w;
            public PlainWriter(TextWriter inner) { w = inner; }
            public override Encoding Encoding { get { return w.Encoding; } }
            static string Map(string s) { return s.Replace("→", "->").Replace("▶", ">").Replace("■", "#").Replace("–", "-").Replace("⚠", "!").Replace("…", "...").Replace("↔", "<->").Replace("≥", ">=").Replace("•", "-").Replace("═", "=").Replace("─", "-"); }
            public override void Write(char c) { w.Write(Map(c.ToString())); }
            public override void Write(string s) { if (s != null) w.Write(Map(s)); }
            public override void Write(char[] b, int i, int n) { w.Write(Map(new string(b, i, n))); }
            public override void Flush() { w.Flush(); }
        }

        static int Main(string[] args)
        {
            if (!Environment.UserInteractive) { ServiceBase.Run(new Service(args)); return 0; }

            Encoding old = null;
            try
            {
                if (Console.IsOutputRedirected) Console.SetOut(new PlainWriter(Console.Out));
                else { old = Console.OutputEncoding; Console.OutputEncoding = new UTF8Encoding(false); }
                if (Console.IsErrorRedirected) Console.SetError(new PlainWriter(Console.Error));
            }
            catch (IOException) { }
            int rc;
            try { rc = Cli(args); }
            catch (FanctlException e) { Console.Error.WriteLine("fanctl: " + e.Message); rc = 1; }
            // Without a handler Windows ends the process on the spot and nothing hands the fans back.
            catch (Exception e) { Console.Error.WriteLine(e); rc = 1; }
            Console.Out.Flush();
            if (old != null) Console.OutputEncoding = old;
            done.Set();
            return rc;
        }

        static int Cli(string[] args)
        {
            string cfg;
            bool dry;
            List<string> rest = Args(args, out cfg, out dry);
            if (rest == null) { Console.Error.Write(string.Format(Usage, Version, Paths.Config)); return 2; }
            string cmd = rest.Count > 0 ? rest[0] : "status";
            switch (cmd)
            {
                case "help": Console.Write(string.Format(Usage, Version, Paths.Config)); return 0;
                case "version": Console.WriteLine("fanctl " + Version); return 0;
                case "detect": Hwmon.Detect(); return 0;
                case "check": Check(Config.Load(cfg)); return 0;
                case "run":
                    SetConsoleCtrlHandler(onCtrl, true);
                    Run(Config.Load(cfg), dry, null);
                    return 0;
                case "calibrate":
                    SetConsoleCtrlHandler(onCtrl, true);
                    Calibrate.Run(Config.Load(cfg), rest.Count > 1 ? rest[1] : null);
                    return 0;
                case "restore":
                    int n = State.Restore();
                    Console.WriteLine(n < 0 ? "Nichts zurückzugeben." : n + " Lüfter an BIOS/Treiber zurückgegeben.");
                    return 0;
                case "status": case "boost": case "set": case "auto": case "ping": case "profile": case "profiles":
                case "json": case "automation": case "rule": case "rules":
                    string r = Client.Request(Client.Pipe(), rest.Count == 0 ? "status" : string.Join(" ", rest), 3000);
                    if (r.StartsWith("Error: ", StringComparison.Ordinal)) throw new FanctlException(r.Substring(7).TrimEnd());
                    Console.Write(r);
                    return 0;
            }
            Console.Error.Write(string.Format(Usage, Version, Paths.Config));
            return 2;
        }

        static List<string> Args(string[] args, out string cfg, out bool dry)
        {
            cfg = Paths.Config;
            dry = false;
            List<string> rest = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "-c": case "--config":
                        if (++i >= args.Length) return null;
                        cfg = args[i];
                        break;
                    case "-n": case "--dry-run": dry = true; break;
                    case "-h": case "--help": rest.Insert(0, "help"); break;
                    case "-V": case "--version": rest.Insert(0, "version"); break;
                    default: rest.Add(args[i]); break;
                }
            }
            return rest;
        }

        static string StateDir(bool dry)
        {
            string e = Environment.GetEnvironmentVariable("STATE_DIRECTORY");
            if (!string.IsNullOrEmpty(e)) return e;
            return dry ? Path.Combine(Path.GetTempPath(), "fanctl-dry-run") : Paths.Data;
        }

        static void Check(Config cfg)
        {
            using (Ctl c = new Ctl(cfg, true, StateDir(true)))
            {
                c.Tick();
                Console.Write(c.Status());
                Console.WriteLine("\nKonfiguration in Ordnung (" + cfg.Sensors.Count + " Sensoren, " + cfg.Fans.Count + " Lüfter).");
            }
        }

        /// The control loop. `ready` is set once fans and pipe are set up.
        static void Run(Config cfg, bool dry, ManualResetEvent ready)
        {
            if (!dry && !Admin.Is) throw new FanctlException("'run' braucht Administratorrechte – oder 'run --dry-run' benutzen");
            string pipe = dry ? Paths.DryPipe : cfg.Socket;
            using (Server srv = new Server(pipe, dry ? null : cfg.SocketGroup))
            {
                if (!dry && State.Restore() >= 0) Log.Line("Voriger Lauf endete unsauber: Lüfter zuerst an BIOS/Treiber zurückgegeben");
                using (Ctl ctl = new Ctl(cfg, dry, StateDir(dry)))
                {
                    Log.Line("fanctl läuft" + (dry ? " (PROBELAUF, schreibt nichts)" : "") + ": " + ctl.SensorCount + " Sensoren, " + ctl.FanCount + " Lüfter, alle " + (int)(cfg.Interval * 1000) + " ms, Pipe " + pipe);
                    if (ready != null) ready.Set();
                    Loop(cfg, dry, srv, ctl);
                }
            }
        }

        static void Loop(Config cfg, bool dry, Server srv, Ctl ctl)
        {
            double next = Clock.Now;
            WaitHandle[] w = { Stop, resumed, suspend, null };
            int asleep = 0;
            while (true)
            {
                // Sleep was announced but did not happen (waiting stands still during real sleep).
                asleep = ctl.Paused ? asleep + 1 : 0;
                if (asleep > 30) { ctl.Resumed(); next = 0; }
                if (Clock.Now >= next)
                {
                    double t = Clock.Now;
                    ctl.Tick();
                    if (dry) Log.Line(ctl.Line());
                    next = t + cfg.Interval;
                }
                Interlocked.Increment(ref ticks);
                w[3] = srv.Ready;
                int ms = Math.Max((int)((next - Clock.Now) * 1000), 0) + 1;
                switch (WaitHandle.WaitAny(w, Math.Min(ms, 10000)))
                {
                    case 0: return;
                    case 1: ctl.Resumed(); next = 0; break;
                    case 2: ctl.Suspend(); suspended.Set(); break;
                    case 3:
                        srv.Serve(delegate(string msg)
                        {
                            bool changed;
                            string r = ctl.Command(msg, out changed);
                            if (changed) next = 0;
                            return r;
                        });
                        break;
                }
            }
        }

        // ───────────────────────────── Windows service ─────────────────────────────

        sealed class Service : ServiceBase
        {
            readonly string[] args;
            Thread thread;
            readonly ManualResetEvent ready = new ManualResetEvent(false);

            public Service(string[] a)
            {
                args = a;
                base.ServiceName = Program.ServiceName;
                CanShutdown = true;
                CanHandlePowerEvent = true;
                AutoLog = false;
            }

            protected override void OnStart(string[] ignored)
            {
                Log.ToFile = true;
                bootUntil = Clock.Now + 30;
                thread = new Thread(Work);
                thread.Start();
                new Thread(Watchdog) { IsBackground = true }.Start();
                ready.WaitOne(5000);
            }

            void Work()
            {
                int rc = 0;
                try
                {
                    string cfg;
                    bool dry;
                    Args(args, out cfg, out dry);
                    Program.Run(Config.Load(cfg), dry, ready);
                }
                catch (Exception e)
                {
                    // Everything has been handed back by now (Ctl.Dispose). A non-zero code makes Windows restart the service.
                    Log.Line("Beendet: " + (e is FanctlException ? e.Message : e.ToString()));
                    rc = 1;
                }
                done.Set();
                if (rc != 0) Environment.Exit(rc);
            }

            /// A driver call that never returns would leave the fans at their last speed. Exit instead:
            /// Windows restarts the service, and that hands the fans back first. Counts loop turns of its
            /// own instead of comparing clocks, so sleeping does not trigger it.
            static void Watchdog()
            {
                long seen = -1;
                int stuck = 0;
                while (!done.WaitOne(1000))
                {
                    long t = Interlocked.Read(ref ticks);
                    stuck = t == seen ? stuck + 1 : 0;
                    seen = t;
                    if (stuck < 60) continue;
                    Log.Line("Regelung hängt seit 60 s – Neustart");
                    Environment.Exit(2);
                }
            }

            protected override void OnStop()
            {
                Program.Stop.Set();
                RequestAdditionalTime(10000);
                thread.Join(10000);
            }
            protected override void OnShutdown() { OnStop(); }

            protected override bool OnPowerEvent(PowerBroadcastStatus s)
            {
                if (s == PowerBroadcastStatus.ResumeAutomatic) resumed.Set();
                if (s == PowerBroadcastStatus.Suspend) { suspended.Reset(); suspend.Set(); suspended.WaitOne(1500); }
                return true;
            }
        }
    }
}
