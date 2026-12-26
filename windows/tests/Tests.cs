// Tests without real hardware: a simulated NCT6687D and a simulated graphics card.
// Nothing here loads a driver or touches a fan. Run with .\build.ps1 -Test

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Fanctl
{
    /// NCT6687D as seen through the I/O ports, including the configuration handshake.
    sealed class FakeEc : IPorts
    {
        public readonly byte[] Reg = new byte[0x10000];
        public readonly List<string> Writes = new List<string>(); // fan-related writes only
        public bool Dead, IgnoreMode;
        int slot, sioIndex, page = 0xFF, index;
        const int Base = 0xA20;

        public FakeEc()
        {
            Reg[0x180] = 0x80;
            for (int i = 0; i < 7; i++) Reg[0x100 + i * 2] = (byte)(35 + i);
            for (int i = 0; i < 8; i++) { SetRpm(i + 1, i == 0 ? 800 : i == 2 ? 600 : 0); Reg[0x160 + i] = 90; Reg[0xA28 + i] = (byte)(10 + i); }
            Reg[0xCF8] = 0x40; // locked
        }
        public void SetRpm(int n, int rpm) { Reg[0x140 + (n - 1) * 2] = (byte)(rpm >> 8); Reg[0x141 + (n - 1) * 2] = (byte)rpm; }
        public int Mode { get { return Reg[0xA00]; } }
        public int Target(int n) { return Reg[0xA28 + n - 1]; }

        public void Select(int s) { slot = s; }
        public void FindBars() { }
        public byte In(int port)
        {
            if (Dead) return 0xFF;
            if (port == 0x4F && slot == 1)
                switch (sioIndex) { case 0x20: return 0xD5; case 0x21: return 0x92; case 0x30: return 1; case 0x60: return Base >> 8; case 0x61: return Base & 0xFF; }
            if (port == Base + 4) return (byte)page;
            if (port == Base + 6) return Reg[(page << 8) | index];
            return 0xFF;
        }
        public void Out(int port, int v)
        {
            if (Dead) return;
            if (port == 0x4E) sioIndex = v;
            else if (port == Base + 4) page = v;
            else if (port == Base + 5) index = v;
            else if (port == Base + 6) Write((page << 8) | index, (byte)v);
        }
        void Write(int a, byte v)
        {
            bool open = (Reg[0xCF8] & 0x48) == 0x08;
            if (a == 0xA01) { Reg[0xCF8] = (byte)(v == 0x80 ? 0x08 : 0x60); return; } // open / checked and locked
            if (a >= 0xA28 && a < 0xA30)
            {
                if (!open) throw new Exception("duty written outside the configuration phase");
                Reg[a] = v;
                Writes.Add("t" + (a - 0xA27) + "=" + v);
            }
            else if (a == 0xA00) { if (!IgnoreMode) Reg[a] = v; Writes.Add("m=" + v); }
            else throw new Exception("unexpected write to 0x" + a.ToString("X"));
            for (int i = 0; i < 8; i++) if ((Reg[0xA00] & (1 << i)) != 0) Reg[0x160 + i] = Reg[0xA28 + i]; else Reg[0x160 + i] = 90;
        }
    }

    sealed class FakeTemp : Chip
    {
        public double T;
        public bool Fail;
        readonly string label;
        public FakeTemp(string name, string l, double t) { Name = name; label = l; T = t; }
        public override int TempCount { get { return 1; } }
        public override string TempLabel(int n) { return label; }
        public override double ReadTemp(int n) { if (Fail) throw new FanctlException("kaputt"); return T; }
    }

    sealed class FakeGpu : Nvml
    {
        public double T = 40;
        public bool Fail, FailSet, Held;
        public int Pct = 44, Sets;
        public override int Count { get { return 1; } }
        public override string Name(int g) { return "Test"; }
        public override double Temp(int g) { if (Fail) throw new FanctlException("kaputt"); return T; }
        public override int Fans(int g) { return 1; }
        public override int Speed(int g, int f) { return Pct; }
        public override void MinMax(int g, out int lo, out int hi) { lo = 41; hi = 100; }
        public override bool Manual(int g, int f) { return Held; }
        public override void Set(int g, int f, int p) { if (FailSet) throw new FanctlException("nein"); Held = true; Pct = p; Sets++; }
        public override void SetDefault(int g, int f) { Held = false; Pct = 44; }
    }

    static class Tests
    {
        static int count, failed;
        static void Eq(object want, object got, string what)
        {
            count++;
            if (Equals(want, got)) return;
            failed++;
            Console.WriteLine("  FEHLER " + what + ": erwartet " + want + ", bekommen " + got);
        }
        static void Ok(bool b, string what) { Eq(true, b, what); }
        static void Throws(Action a, string what)
        {
            bool t = false;
            try { a(); } catch (FanctlException) { t = true; }
            Ok(t, what);
        }

        static string dir;
        static string toml;
        static FakeEc ec;
        static FakeTemp cpu, nvme;
        static FakeGpu gpu;
        static double now;

        /// Fresh simulated PC, optionally keeping the state directory
        static Ctl Make(bool dry, bool fresh)
        {
            if (fresh && Directory.Exists(dir)) Directory.Delete(dir, true);
            State.File = Path.Combine(dir, "fanctl.state");
            if (fresh)
            {
                ec = new FakeEc();
                cpu = new FakeTemp("coretemp", "Package id 0", 45);
                nvme = new FakeTemp("nvme", "Composite", 40);
                gpu = new FakeGpu();
                now = 1000;
            }
            Hwmon.Replace(new List<Chip> { cpu, new Nct6687(ec, false), nvme });
            Nvml.Replace(gpu);
            Ctl c = new Ctl(Config.FromStr(toml), dry, dir, delegate { return now; });
            c.Auto.ProcSource = delegate { return new HashSet<string>(); };
            c.Auto.Clock = delegate { return new DateTime(2026, 12, 26, 12, 0, 0); };
            return c;
        }
        static void Run(Ctl c, int secs) { for (int i = 0; i < secs; i++) { now += 1; c.Tick(); } }
        static string Do(Ctl c, string cmd) { bool ch; string r = c.Command(cmd, out ch); if (ch) c.Tick(); return r; }

        static void TestConfig()
        {
            Config c = Config.FromStr(toml);
            Eq(6, c.Sensors.Count, "Sensoren");
            Eq("cpu,sys1,gpu", string.Join(",", c.Fans.ConvertAll(delegate(FanCfg f) { return f.Name; })), "Lüfter");
            Eq("standard,quiet,gaming,fullload,max", string.Join(",", c.Profiles.ConvertAll(delegate(ProfileCfg x) { return x.Id; })), "Profile");
            c = Config.FromStr("[sensor.a]\nchip=\"x\"\ninput=1 # k\n[fan.f]\nchip=\"y\"\npwm=2\ncurve.a=[\n [30, 20], # x\n [60,100]\n]\n");
            Eq(2, c.Fans[0].Curves[0].Pts.Length, "mehrzeilige Kurve");
            Eq(60.0, c.Fans[0].Curves[0].Pts[1].T, "mehrzeilige Kurve T");
            Throws(delegate { Config.FromStr("[fan.f]\nchip=\"y\"\npwm=1\ncurve.nope=[[1,2]]"); }, "unbekannter Sensor");
            Throws(delegate { Config.FromStr("[fan.f]\nchip=\"y\"\npwm=1\ntypo=1"); }, "Tippfehler");
            Pt[] p = { new Pt(40, 20), new Pt(60, 40), new Pt(80, 100) };
            Eq(20.0, Ctl.Eval(p, 30), "Kurve 30"); Eq(30.0, Ctl.Eval(p, 50), "Kurve 50");
            Eq(70.0, Ctl.Eval(p, 70), "Kurve 70"); Eq(100.0, Ctl.Eval(p, 95), "Kurve 95");
        }

        static void TestAuto()
        {
            Eq(Auto.AllDays, Auto.ParseDays(""), "alle Tage");
            Eq(0x1f, Auto.ParseDays("mon-fri"), "mon-fri"); Eq(0x1f, Auto.ParseDays("mo-fr"), "mo-fr");
            Eq(0x60, Auto.ParseDays("sa-so"), "sa-so"); Eq(0x71, Auto.ParseDays("fri-mon"), "fri-mon");
            Eq("sat-sun", Auto.DaysText(Auto.ParseDays("sat,sun")), "sat,sun");
            Throws(delegate { Auto.ParseDays("xyz"); }, "Tag xyz");
            Eq(450, Auto.ParseHm("7:30"), "7:30"); Eq(1380, Auto.ParseHm("23"), "23");
            Throws(delegate { Auto.ParseHm("24:00"); }, "24:00");
            Ok(Auto.Glob("cs2", "cs2"), "glob 1"); Ok(!Auto.Glob("cs2", "cs2x"), "glob 2"); Ok(Auto.Glob("blender*", "blender-4.2"), "glob 3");
            Ok(Auto.Glob("*craft*", "minecraft-launcher"), "glob 4"); Ok(!Auto.Glob("*.exe", "steamwebhelper"), "glob 5");
            Ok(Auto.Matches("cs2", "cs2.exe") && Auto.Matches("cs2.exe", "cs2.exe") && !Auto.Matches("cs", "cs2.exe"), "mit und ohne .exe");
            Throws(delegate { Rule.NewProgram("*.exe", "gaming"); }, "*.exe trifft alles");
            Ok(Auto.Processes().Contains("explorer.exe"), "Prozessliste");

            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Auto a = new Auto(dir);
            Eq(2, a.Rules.Count, "Startregeln");
            a.Rules.Add(Rule.NewTime("08:00", "12:30", "mon-fri", "standard"));
            a.Enabled = false;
            a.Save();
            Auto b = new Auto(dir);
            Ok(!b.Enabled && b.Rules.Count == 3 && b.Rules[2].From == 480 && b.Rules[2].To == 750 && b.Rules[2].Days == 0x1f, "speichern und laden");
        }

        static void TestControl()
        {
            using (Ctl c = Make(false, true))
            {
                Ok(File.Exists(State.File), "Zustandsdatei vor dem ersten Schreiben");
                Eq(0, ec.Writes.Count, "noch nichts geschrieben");
                Run(c, 1);
                Eq(5, ec.Mode, "nur Kanal 1 und 3 von Hand"); // bits 0 and 2
                Ok(gpu.Held, "Grafikkarte übernommen");
                Eq(41, gpu.Pct, "Grafik auf Minimum");
                Run(c, 30);
                Eq((int)Math.Round(c.FanPct(0) * 2.55, MidpointRounding.AwayFromZero), ec.Target(1), "CPU-Wert im Chip");
                int n = ec.Writes.Count;
                Run(c, 60);
                Eq(n, ec.Writes.Count, "bei gleicher Temperatur wird nichts geschrieben");

                cpu.T = 85; Run(c, 15);
                Ok(c.FanPct(0) > 90, "CPU heiß → schnell"); Ok(c.FanPct(1) > 70, "Gehäuse zieht mit");
                cpu.T = 45; Run(c, 3);
                Ok(c.FanPct(0) > 80, "langsam herunter"); Run(c, 60);
                Ok(c.FanPct(0) < 30, "wieder leise");

                ec.Reg[0xA00] = 0; Run(c, 12); // the BIOS takes over
                Eq(5, ec.Mode, "BIOS-Übernahme erkannt");

                Ok(Do(c, "boost 5").StartsWith("Boost"), "boost"); Eq(100.0, c.FanPct(0), "Boost sofort"); Eq(255, ec.Target(3), "Boost Gehäuse"); Eq(100, gpu.Pct, "Boost Grafik");
                Run(c, 6); Ok(c.Status().Contains("Modus: auto"), "Boost endet von selbst");
                Do(c, "set cpu 0"); Run(c, 60); Eq(20.0, c.FanPct(0), "CPU nie unter 20 %");
                Ok(ec.Target(1) >= 51, "auch nicht im Chip");
                Do(c, "set sys1 60 5"); Eq(60.0, c.FanPct(1), "set mit Zeit"); Run(c, 40); Ok(c.FanPct(1) < 40, "set läuft ab");
                Do(c, "auto");
                Ok(Do(c, "set foo 5").StartsWith("Error: "), "unbekannter Lüfter"); Ok(Do(c, "blah").StartsWith("Error: "), "unbekannter Befehl");
                Ok(Do(c, "set cpu -5").StartsWith("Error: "), "negativ"); Ok(Do(c, "set cpu 101").StartsWith("Error: "), "über 100");

                Do(c, "profile max"); Run(c, 10); Eq(100.0, c.FanPct(1), "Profil max");
                Do(c, "profile quiet"); Run(c, 60); Eq(20.0, c.FanPct(0), "Profil leise");

                cpu.T = 93; Run(c, 1); Eq(100.0, c.FanPct(0), "kritisch"); Eq(100, gpu.Pct, "kritisch: auch Grafik"); Ok(c.Json(true).Contains("\"mode\":\"critical\""), "kritisch in json");
                cpu.T = 45; Run(c, 80);

                Ok(c.Json(true).Contains("\"unit\":\"RPM\"") && c.Json(false).Contains("\"feedback\":null"), "json");
            }
            Eq(0, ec.Mode, "Beenden: BIOS steuert wieder"); Eq(10, ec.Target(1), "alter Wert zurück"); Eq(12, ec.Target(3), "alter Wert zurück (3)");
            Ok(!gpu.Held, "Beenden: Treiber steuert wieder"); Ok(!File.Exists(State.File), "Zustandsdatei weg");
            using (Ctl c = Make(false, false)) { c.Tick(); Ok(c.Status().Contains("Leise"), "Profil gemerkt"); }
        }

        static void TestFailures()
        {
            using (Ctl c = Make(false, true))
            {
                Run(c, 5);
                cpu.Fail = true; Run(c, 1);
                Eq(100.0, c.FanPct(0), "CPU-Sensor weg → sofort 100 %"); Eq(5, ec.Mode, "noch in der Hand");
                Run(c, (int)Ctl.Handover + 1);
                Ok(c.FanReleased(0) && c.FanReleased(1), "nach 10 s abgegeben"); Eq(0, ec.Mode, "BIOS steuert"); Ok(!c.FanReleased(2) && gpu.Held, "Grafik unberührt");
                Do(c, "boost 5"); Eq(0, ec.Mode, "bleibt beim BIOS trotz Boost"); Do(c, "auto");
                cpu.Fail = false; Run(c, 3); Eq(0, ec.Mode, "wartet, bis der Sensor sicher läuft");
                Run(c, (int)Ctl.Handover); Eq(5, ec.Mode, "wieder übernommen");
                gpu.Fail = true; Run(c, 15); Ok(!gpu.Held, "Grafik-Sensor weg → Treiber"); gpu.Fail = false; Run(c, 15); Ok(gpu.Held, "Grafik wieder da");

                c.Suspend(); Eq(0, ec.Mode, "Energiesparen: BIOS"); Ok(!gpu.Held, "Energiesparen: Treiber");
                Run(c, 5); Eq(0, ec.Mode, "bleibt so"); c.Resumed(); Run(c, 1); Eq(5, ec.Mode, "nach dem Aufwachen");

                gpu.FailSet = true; Run(c, 70); Do(c, "boost 3"); Ok(c.Status().Contains("Schreibfehler"), "Schreibfehler sichtbar"); Eq(255, ec.Target(1), "andere Lüfter laufen weiter");
                gpu.FailSet = false; Run(c, 5); Ok(!c.Status().Contains("Schreibfehler"), "erholt sich");

                ec.Dead = true; Run(c, 15); // the chip no longer answers: must not crash
                ec.Dead = false; Run(c, 25); Eq(5, ec.Mode, "Chip wieder da");
            }

            // killed: no Dispose
            Ctl k = Make(false, true); Run(k, 5);
            Eq(5, ec.Mode, "vor dem Abschuss"); Ok(File.Exists(State.File), "Zustandsdatei liegt da");
            int restored = State.Restore();
            Eq(3, restored, "restore zählt Lüfter"); Eq(0, ec.Mode, "restore: BIOS"); Ok(!gpu.Held, "restore: Treiber"); Eq(10, ec.Target(1), "restore: alter Wert"); Eq(-1, State.Restore(), "zweites restore");

            k = Make(false, true); Run(k, 5); ec.IgnoreMode = true;
            Throws(delegate { State.Restore(); }, "Rückgabe wird geprüft"); Ok(File.Exists(State.File), "Zustandsdatei bleibt für den nächsten Versuch");
            ec.IgnoreMode = false; Eq(3, State.Restore(), "nächster Versuch");

            // main sensor missing at startup → fan is not taken
            Make(false, true).Dispose();
            Hwmon.Replace(new List<Chip> { new Nct6687(ec, false), nvme });
            ec.Writes.Clear();
            using (Ctl c = new Ctl(Config.FromStr(toml), false, dir, delegate { return now; })) { Run(c, 5); Eq(1, c.FanCount, "ohne CPU-Sensor nur Grafik"); Eq(0, ec.Mode, "Mainboard unberührt"); }

            ec = new FakeEc(); ec.Dead = true;
            Throws(delegate { new Nct6687(ec, false); }, "kein Chip");
        }

        static void TestDry()
        {
            using (Ctl c = Make(true, true))
            {
                Run(c, 20); Do(c, "boost"); Do(c, "profile max"); Run(c, 5);
                Eq(100.0, c.FanPct(0), "Probelauf rechnet");
            }
            Eq(0, ec.Writes.Count, "Probelauf schreibt nichts (Mainboard)"); Eq(0, gpu.Sets, "Probelauf schreibt nichts (Grafik)"); Ok(!File.Exists(State.File), "keine Zustandsdatei");
        }

        static void TestRules()
        {
            using (Ctl c = Make(true, true))
            {
                HashSet<string> procs = new HashSet<string>();
                DateTime t = new DateTime(2026, 12, 26, 12, 0, 0); // Saturday
                c.Auto.ProcSource = delegate { return procs; };
                c.Auto.Clock = delegate { return t; };
                Do(c, "rule add program blender fullload"); Do(c, "rule up 3");
                Run(c, 6); Ok(c.Status().Contains("Ausgewogen"), "keine Regel");
                procs.Add("blender.exe"); Run(c, 6); Ok(c.Status().Contains("CPU-Volllast"), "Programmregel");
                procs.Clear(); Run(c, 6); Ok(c.Status().Contains("CPU-Volllast"), "Nachlauf"); Run(c, 25); Ok(c.Status().Contains("Ausgewogen"), "Nachlauf vorbei");
                t = t.Date.AddHours(23.5); Run(c, 6); Ok(c.Status().Contains("Leise"), "Nachtregel"); t = t.AddHours(2); Run(c, 6); Ok(c.Status().Contains("Leise"), "über Mitternacht");
                Ok(Do(c, "profile gaming").Contains("pausiert"), "Klick pausiert die Automatik"); Ok(c.Status().Contains("Gaming"), "Klick wirkt");
                Do(c, "automation on"); Ok(c.Status().Contains("Leise"), "Automatik wieder an");
                Do(c, "rule del 3"); Ok(c.Status().Contains("Gaming"), "zurück zum gewählten Profil");
                Do(c, "rule add time 08:00 09:00 quiet mo-fr"); Run(c, 6); Ok(c.Status().Contains("Gaming"), "falscher Tag");
                Ok(Do(c, "rule del 9").StartsWith("Error"), "falsche Nummer"); Ok(Do(c, "rule add time 25:00 1:00 quiet").StartsWith("Error"), "falsche Zeit"); Ok(Do(c, "rule add program x nix").StartsWith("Error"), "falsches Profil");
            }
        }

        static void TestPipe()
        {
            string name = "fanctl-test-" + System.Diagnostics.Process.GetCurrentProcess().Id;
            using (Server s = new Server(name, "INTERACTIVE"))
            {
                bool stop = false;
                Thread t = new Thread((ThreadStart)delegate { while (!stop) if (s.Ready.WaitOne(50)) s.Serve(delegate(string m) { return "<" + m + ">ä" + new string('x', m == "groß" ? 200000 : 0); }); });
                t.Start();
                for (int i = 0; i < 50; i++) Eq("<ping " + i + ">ä", Client.Request(name, "ping " + i, 3000), "Pipe");
                Eq(200007, Client.Request(name, "groß", 3000).Length, "lange Antwort");
                Ok(Client.Exists(name) && !Client.Exists(name + "x"), "Pipe gefunden");
                using (System.IO.Pipes.NamedPipeClientStream dumb = new System.IO.Pipes.NamedPipeClientStream(".", name))
                {
                    dumb.Connect(1000); // connects and says nothing
                    double t0 = Clock.Now;
                    Eq("<x>ä", Client.Request(name, "x", 3000), "hängender Client blockiert nicht"); Ok(Clock.Now - t0 < 2, "kurze Wartezeit");
                }
                Throws(delegate { new Server(name, null); }, "zweiter Dienst");
                stop = true; t.Join();
            }
            Throws(delegate { Client.Request(name, "ping", 200); }, "kein Dienst");
        }

        static int Main(string[] args)
        {
            dir = Path.Combine(Path.GetTempPath(), "fanctl-test-" + System.Diagnostics.Process.GetCurrentProcess().Id);
            toml = File.ReadAllText(args[0]);
            Nct6687.Patience = 0.05;
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            TextWriter err = Console.Error;
            Console.SetError(TextWriter.Null);
            foreach (Action a in new Action[] { TestConfig, TestAuto, TestControl, TestFailures, TestDry, TestRules, TestPipe })
            {
                if (args.Length > 1 && Array.IndexOf(args, a.Method.Name, 1) < 0) continue; // several processes can share the work
                int f = failed;
                try { a(); }
                catch (Exception e) { failed++; Console.WriteLine(e); }
                Console.WriteLine((f == failed ? "ok      " : "FEHLER  ") + a.Method.Name);
            }
            Console.SetError(err);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Console.WriteLine(count + " Prüfungen, " + failed + " Fehler");
            return failed == 0 ? 0 : 1;
        }
    }
}
