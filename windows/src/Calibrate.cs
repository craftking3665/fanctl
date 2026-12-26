// `fanctl calibrate`: measures every PWM channel of the mainboard chip.
//   • which tachometer (fanN) belongs to which pwmN (header mapping)
//   • max RPM, RPM per PWM step
//   • at which duty the fan stops and at which it starts again
// From that it suggests matching `min`/`start` values for the config.
// Port of src/calibrate.rs of craftking3665/fanctl (MIT).
//
// Safety: CPU > 85 °C → all channels 100 % and the measurement of this fan ends; abort
// (Ctrl+C, closing the window) or error → the BIOS automatic is back. Unlike the original,
// CPU fan and pump (pwm1, pwm2) are never measured below 20 %, so they cannot stop.

using System;
using System.Collections.Generic;
using System.Threading;

namespace Fanctl
{
    static class Calibrate
    {
        const double Hot = 85;

        sealed class Res
        {
            public int N, Tach, MaxRpm;
            public int? Stop, Start;
            public List<KeyValuePair<int, int>> Table = new List<KeyValuePair<int, int>>();
        }

        static void Sleep(double secs)
        {
            if (Program.Stop.WaitOne((int)(secs * 1000))) throw new FanctlException("abgebrochen");
        }

        static int Raw(int pct) { return (int)Math.Round(pct * 2.55); }

        public static void Run(Config cfg, string only)
        {
            if (!Admin.Is) throw new FanctlException("calibrate braucht Administratorrechte");
            if (Client.Exists(cfg.Socket)) throw new FanctlException("der Dienst läuft noch – zuerst beenden: Stop-Service fanctl");
            State.Restore();

            FanCfg first = cfg.Fans.Find(delegate(FanCfg f) { return !f.Nvml; });
            Nct6687 chip = Hwmon.FindFanChip(first == null ? "nct6687" : first.Chip);
            List<int> chans = new List<int>();
            for (int n = 1; n <= chip.FanCount; n++) chans.Add(n);
            if (only != null)
            {
                int n;
                if (!int.TryParse(only.StartsWith("pwm", StringComparison.Ordinal) ? only.Substring(3) : only, out n)) throw new FanctlException("Kanal als Zahl angeben, z. B. 'calibrate 3'");
                chans.RemoveAll(delegate(int x) { return x != n; });
            }
            if (chans.Count == 0) throw new FanctlException("diesen Kanal gibt es nicht");

            // CPU temperature, for safety. The original also runs without one; here it is required.
            SensorCfg cs = cfg.Sensors.Find(delegate(SensorCfg s) { return !s.Nvml && s.Name == "cpu"; });
            if (cs == null) throw new FanctlException("ohne den Sensor 'cpu' wird nicht kalibriert");
            Chip tc = Hwmon.Find(cs.Chip);
            int ti = Hwmon.FindTemp(tc, cs.Label, cs.Input);
            Func<double> temp = delegate { return tc.ReadTemp(ti); };
            Func<bool> hot = delegate { return temp() > Hot; };
            temp();

            Dictionary<int, int> orig = new Dictionary<int, int>();
            string state = "";
            foreach (int n in chans) { orig[n] = chip.Target(n); state += "hwmon\t" + chip.Name + "\t" + n + "\t" + orig[n] + "\n"; }
            Files.WriteAtomic(State.File, state); // a killed calibration is undone by `restore` or the service

            List<Res> results = new List<Res>();
            try
            {
                Console.WriteLine("Kalibriere " + chans.Count + " Kanal/Kanäle an " + chip.Name + " – dauert etwa " + (chans.Count * 3 / 2 + 1) + " min. Strg+C bricht sicher ab.");
                Console.WriteLine("Alle Kanäle auf 60 % …");
                foreach (int n in chans) chip.Set(n, Raw(60));
                Sleep(8);
                foreach (int n in chans) results.Add(Measure(chip, n, chans, temp, hot));
            }
            finally
            {
                bool ok = true;
                foreach (int n in chans)
                    try { chip.Release(n, orig[n]); }
                    catch (FanctlException e) { ok = false; Console.WriteLine(e.Message); }
                if (ok) State.Delete();
                Console.WriteLine(ok ? "\nBIOS-Automatik ist wieder aktiv." : "\n⚠ Bitte den PC neu starten, damit das BIOS die Lüfter wieder übernimmt.");
            }
            Report(chip.Name, results);
        }

        static int[] Rpms(Nct6687 chip)
        {
            int[] r = new int[chip.FanCount + 1];
            for (int n = 1; n < r.Length; n++) r[n] = chip.Rpm(n);
            return r;
        }

        static Res Measure(Nct6687 chip, int n, List<int> all, Func<double> temp, Func<bool> hot)
        {
            Console.WriteLine("\n── pwm" + n + " ──");
            Res res = new Res { N = n };
            int[] low = Rpms(chip);
            chip.Set(n, Raw(100));
            Sleep(6);
            int[] high = Rpms(chip);
            int t = 1;
            for (int i = 2; i < high.Length; i++) if (high[i] - low[i] > high[t] - low[t]) t = i;
            if (high[t] - low[t] <= 150)
            {
                Console.WriteLine("  kein Lüfter reagiert – Anschluss leer (oder 3-Pin-Lüfter im PWM-Modus)");
                chip.Set(n, Raw(60));
                return res;
            }
            res.Tach = t;
            res.MaxRpm = high[t];
            Console.WriteLine("  gehört zu fan" + t + ": " + high[t] + " RPM bei 100 %");
            res.Table.Add(new KeyValuePair<int, int>(100, high[t]));
            foreach (int pct in new[] { 80, 60, 50, 40, 30, 25, 20, 15, 10, 5, 0 })
            {
                if (n <= 2 && pct < Nct6687.HardFloorPct) { Console.WriteLine("  CPU-Lüfter/Pumpe: unter " + Nct6687.HardFloorPct + " % wird nicht gemessen"); break; }
                if (hot())
                {
                    Console.WriteLine("  CPU über " + Hot + " °C – Messung beendet, alles auf 100 %");
                    foreach (int x in all) chip.Set(x, 255);
                    Sleep(10);
                    break;
                }
                chip.Set(n, Raw(pct));
                Sleep(pct >= 50 ? 4 : 5);
                int r = chip.Rpm(t);
                Console.WriteLine("  {0,3} % → {1,5} RPM   (CPU {2:0} °C)", pct, r, temp());
                res.Table.Add(new KeyValuePair<int, int>(pct, r));
                if (r == 0) { res.Stop = pct; break; }
            }
            if (res.Stop.HasValue)
                for (int pct = res.Stop.Value + 5; pct <= 70 && !hot(); pct += 5)
                {
                    chip.Set(n, Raw(pct));
                    Sleep(5);
                    int r = chip.Rpm(t);
                    if (r > 0) { Console.WriteLine("  läuft wieder an ab " + pct + " % (" + r + " RPM)"); res.Start = pct; break; }
                }
            chip.Set(n, Raw(60));
            Sleep(3);
            return res;
        }

        static void Report(string chip, List<Res> results)
        {
            Console.WriteLine("\n════════ Ergebnis ════════");
            foreach (Res r in results)
            {
                if (r.Tach == 0) { Console.WriteLine("pwm" + r.N + ": nichts angeschlossen"); continue; }
                KeyValuePair<int, int> low = r.Table[0];
                foreach (KeyValuePair<int, int> x in r.Table) if (x.Value > 0 && x.Key < low.Key) low = x;
                Console.WriteLine("pwm" + r.N + " ↔ fan" + r.Tach + ": max. " + r.MaxRpm + " RPM, kleinste stabile Stufe " + low.Key + " % = " + low.Value + " RPM, bleibt stehen "
                    + (r.Stop.HasValue ? "bei " + r.Stop + " %" : "nie") + ", läuft an " + (r.Start.HasValue ? "ab " + r.Start + " %" : "–"));
                if (low.Key <= 30 && low.Value > r.MaxRpm * 0.85) Console.WriteLine("   ⚠ Drehzahl kaum steuerbar → Anschluss im BIOS zwischen PWM und DC umstellen (3-Pin = DC)");
            }
            Console.WriteLine("\nVorschlag für " + Paths.Config + " (Kurven aus der Vorlage übernehmen):");
            foreach (Res r in results)
            {
                if (r.Tach == 0) continue;
                int min;
                if (r.Stop.HasValue) min = r.Start.HasValue ? Math.Max(r.Stop.Value + 10, r.Start.Value) : r.Stop.Value + 15;
                else
                {
                    // Never stops: below the fan's floor the speed no longer changes.
                    // min = lowest step that is still noticeably slower than the previous one.
                    min = r.Table[r.Table.Count - 1].Key;
                    for (int i = 1; i < r.Table.Count; i++)
                        if (r.Table[i - 1].Value - r.Table[i].Value <= r.Table[i - 1].Value * 0.03) { min = r.Table[i - 1].Key; break; }
                    min = Math.Max(min, 10);
                }
                min = Math.Min(min, 60);
                Console.WriteLine("\n# pwm" + r.N + " – max. " + r.MaxRpm + " RPM\n[fan.pwm" + r.N + "]\nchip = \"" + chip + "\"\npwm = " + r.N + "\ntach = " + r.Tach + "\nmin = " + min + "\nstart = " + Math.Max(r.Start ?? min, min));
            }
        }
    }
}
