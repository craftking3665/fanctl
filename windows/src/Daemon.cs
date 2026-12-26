// Control daemon. Port of src/daemon.rs of craftking3665/fanctl (MIT).
//
// Per tick:
//   1. Read sensors, smooth temperatures with an EMA (the CPU package jumps a lot).
//   2. Evaluate every curve of every fan with hysteresis; the maximum wins.
//   3. Overrides: manual < boost < critical (critical always wins).
//   4. Rate limiting: fast up, slow down (no howling/pumping).
//   5. Write only when the duty changes; re-check every `reassert_s`
//      (e.g. after sleep, when the BIOS takes control back).
//
// Failsafe: sensor error → affected fans 100 %, after 10 s without a value they go back to
// the BIOS/driver automatic until the sensor is back (the original stays at 100 %).
// Exit/crash → all fans go back to BIOS/driver. Killed → the service is restarted by
// Windows and restores from C:\ProgramData\fanctl\fanctl.state before doing anything else.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Fanctl
{
    // ───────────────────────────── Outputs ─────────────────────────────

    public abstract class Output
    {
        /// Take over / keep the fan at pct
        public abstract void Apply(double pct, bool force);
        /// Hand the fan back to BIOS or graphics driver
        public abstract void Release();
        /// Actual value for display: RPM (mainboard) or reported % (GPU)
        public virtual int? Feedback(out string unit) { unit = ""; return null; }
        /// Duty in % that is active right now, to continue from there without a jump
        public virtual double Current() { return 0; }
        public virtual string StateLine() { return ""; }
        /// After an error: write again on the next tick
        public virtual void Reset() { }
    }

    /// Dry run: compute only.
    sealed class DryOut : Output
    {
        readonly Output real; // may be null: fan not found, curve is still computed
        public DryOut(Output o) { real = o; }
        public override void Apply(double pct, bool force) { }
        public override void Release() { }
        public override int? Feedback(out string unit) { unit = ""; return real == null ? null : real.Feedback(out unit); }
        public bool Simulated { get { return real == null; } }
    }

    sealed class BoardOut : Output
    {
        readonly Nct6687 chip;
        readonly int pwm, tach, origTarget;
        int? last;

        public BoardOut(FanCfg c, IDictionary<string, int> saved)
        {
            chip = Hwmon.FindFanChip(c.Chip);
            pwm = c.Pwm;
            tach = c.Tach;
            if (pwm < 1 || pwm > chip.FanCount) throw new FanctlException("pwm" + pwm + " gibt es nicht");
            // After a crash: the real original value is in the state file.
            if (!saved.TryGetValue(chip.Name + " " + pwm, out origTarget)) origTarget = chip.Target(pwm);
        }

        public override void Apply(double pct, bool force)
        {
            int v = (int)Math.Round(Math.Min(Math.Max(pct, 0), 100) * 2.55, MidpointRounding.AwayFromZero);
            // Every access goes through the slow EC. So: re-check read-only, write only on an audible change.
            bool rewrite = false;
            if (force && last.HasValue)
            {
                if (!chip.Manual(pwm))
                {
                    Log.Line("pwm" + pwm + ": BIOS hat übernommen – fanctl steuert wieder");
                    rewrite = true;
                }
                else if (Math.Abs(chip.Duty(pwm) - last.Value) > 8) rewrite = true;
            }
            bool changed = !last.HasValue || Math.Abs(v - last.Value) >= 3 || (v != last.Value && (v == 0 || v == 255));
            if (rewrite || changed)
            {
                chip.Set(pwm, v);
                last = v;
            }
        }

        public override void Release() { chip.Release(pwm, origTarget); last = null; }
        public override void Reset() { last = null; }
        public override double Current() { return chip.Duty(pwm) / 2.55; }
        public override string StateLine() { return "hwmon\t" + chip.Name + "\t" + pwm + "\t" + origTarget + "\n"; }
        public override int? Feedback(out string unit)
        {
            unit = "RPM";
            try { return chip.Rpm(tach); }
            catch (FanctlException) { return null; }
        }
    }

    sealed class GpuOut : Output
    {
        readonly Nvml nv = Nvml.Get();
        readonly int gpu;
        readonly List<int> fans = new List<int>();
        public readonly int Min, Max;
        int? last;
        double fbTime = -100; // cached actual speed (an NVML query costs ~2.5 ms CPU)
        int? fb;

        public GpuOut(FanCfg c)
        {
            gpu = c.Gpu;
            int n = nv.Fans(gpu);
            if (n == 0) throw new FanctlException("NVIDIA-Karte " + gpu + " meldet keine steuerbaren Lüfter");
            if (c.GpuFan.HasValue)
            {
                if (c.GpuFan.Value >= n) throw new FanctlException("NVIDIA-Karte " + gpu + " hat nur " + n + " Lüfter (fan = " + c.GpuFan.Value + ")");
                fans.Add(c.GpuFan.Value);
            }
            else for (int i = 0; i < n; i++) fans.Add(i);
            nv.MinMax(gpu, out Min, out Max);
        }

        public override void Apply(double pct, bool force)
        {
            int v = Math.Min(Math.Max((int)Math.Round(pct, MidpointRounding.AwayFromZero), Min), Max);
            bool changed = !last.HasValue || Math.Abs(v - last.Value) >= 2 || (v != last.Value && (v == Min || v == Max));
            if (!force && !changed) return;
            foreach (int f in fans) nv.Set(gpu, f, v);
            last = v;
        }
        public override void Release()
        {
            last = null;
            FanctlException err = null;
            foreach (int f in fans)
                try { nv.SetDefault(gpu, f); }
                catch (FanctlException e) { err = e; }
            if (err != null) throw err;
        }
        public override void Reset() { last = null; }
        public override double Current() { return nv.Speed(gpu, fans[0]); }
        public override string StateLine()
        {
            string s = "";
            foreach (int f in fans) s += "nvml\t" + gpu + "\t" + f + "\n";
            return s;
        }
        public override int? Feedback(out string unit)
        {
            unit = "%";
            if (Clock.Now - fbTime < 5) return fb;
            fbTime = Clock.Now;
            try { fb = nv.Speed(gpu, fans[0]); }
            catch (FanctlException) { fb = null; }
            return fb;
        }
    }

    // ───────────────────────────── Controller ─────────────────────────────

    enum Why { Curve, Min, Manual, Boost, Critical, SensorFail }

    sealed class Sensor
    {
        public SensorCfg Cfg;
        public Func<double> Read;      // null = not found at startup → its curves are ignored
        public double? Value, Raw;     // Value is smoothed
        public bool Failing;
        public double Due;             // next read time
    }

    sealed class ActiveCurve
    {
        public int Sensor;
        public Pt[] Pts;
        public double? Eff; // temperature after hysteresis
    }

    sealed class Fan
    {
        public FanCfg Base, Cfg; // calibrated settings / the same plus the active profile
        public Output Out;
        public List<ActiveCurve> Curves;
        public double Pct, Target;
        public Why Why = Why.Min;
        public int WhySensor;
        public double? Override;
        public double OverrideUntil; // +∞ = until 'auto'
        public bool Err, First = true;
        public bool Released;        // handed to BIOS/driver because of a lasting fault
        public double FaultSince = double.NaN, OkSince = double.NaN;
    }

    public sealed class Ctl : IDisposable
    {
        /// A sensor failure lasting this long hands the affected fans back to BIOS/driver; the
        /// sensor must be fine for just as long before fanctl takes them again.
        public const double Handover = 10;

        readonly List<Sensor> sensors = new List<Sensor>();
        readonly List<Fan> fans = new List<Fan>();
        readonly bool dry;
        readonly string stateDir;
        readonly List<ProfileCfg> profiles;
        readonly double reassert;
        public readonly Auto Auto;
        double? boost; // end time, +∞ = until 'auto'
        int critical = -1;
        double last, lastReassert;
        uint reassertN;
        bool restored;
        int profile, manual; // active / picked by hand (applies when no rule matches)

        /// For tests
        public Func<double> Time = delegate { return Clock.Now; };

        public int SensorCount { get { return sensors.FindAll(delegate(Sensor s) { return s.Read != null; }).Count; } }
        public int FanCount { get { return fans.Count; } }
        public double FanPct(int i) { return fans[i].Pct; }
        public bool FanReleased(int i) { return fans[i].Released; }

        public Ctl(Config cfg, bool dryRun, string dir) : this(cfg, dryRun, dir, null) { }

        public Ctl(Config cfg, bool dryRun, string dir, Func<double> time)
        {
            if (time != null) Time = time;
            dry = dryRun;
            stateDir = dir;
            profiles = cfg.Profiles;
            reassert = cfg.Reassert;
            last = lastReassert = Time();

            foreach (SensorCfg s in cfg.Sensors)
            {
                Sensor x = new Sensor { Cfg = s, Due = last };
                try { x.Read = Open(s); }
                catch (FanctlException e) { Log.Line("Warnung: Sensor '" + s.Name + "' nicht verfügbar (" + e.Message + ") – seine Kurven werden ignoriert"); }
                sensors.Add(x);
            }

            IDictionary<string, int> saved = dry ? new Dictionary<string, int>() : State.Saved();
            foreach (FanCfg c in cfg.Fans)
            {
                FanCfg f = c.Clone();
                Output o;
                try
                {
                    // The first curve is the fan's main sensor. Without it fanctl would be blind to what
                    // this fan has to cool, so it stays with BIOS/driver.
                    Sensor main = sensors.Find(delegate(Sensor x) { return x.Cfg.Name == c.Curves[0].Sensor; });
                    if (main.Read == null) throw new FanctlException("Sensor '" + main.Cfg.Name + "' fehlt");
                    if (f.Nvml)
                    {
                        // take the card's hardware minimum (RTX 2060: 41 %); no kick-start needed
                        GpuOut g = new GpuOut(f);
                        f.Min = Math.Max(f.Min, g.Min);
                        f.Max = Math.Max(f.Max, f.Min);
                        f.Start = f.Min;
                        o = g;
                    }
                    else
                    {
                        if (f.Pwm <= 2 && f.Min < Nct6687.HardFloorPct)
                        {
                            Log.Line("Hinweis: '" + f.Name + "' ist CPU-Lüfter oder Pumpe – Minimum auf " + Nct6687.HardFloorPct + " % angehoben");
                            f.Min = Nct6687.HardFloorPct;
                            f.Max = Math.Max(f.Max, f.Min);
                            f.Start = Math.Max(f.Start, f.Min);
                        }
                        o = new BoardOut(f, saved);
                    }
                    if (dry) o = new DryOut(o);
                }
                catch (FanctlException e)
                {
                    if (!dry)
                    {
                        Log.Line("Warnung: Lüfter '" + f.Name + "' wird NICHT gesteuert (bleibt bei der BIOS-/Treiber-Automatik): " + e.Message);
                        continue;
                    }
                    Log.Line("Hinweis: Lüfter '" + f.Name + "' nicht verfügbar (" + e.Message + ") – im Probelauf nur berechnet");
                    o = new DryOut(null);
                }
                fans.Add(new Fan { Base = f, Cfg = f, Out = o, Curves = MakeCurves(f) });
            }
            if (fans.Count == 0) throw new FanctlException("kein einziger Lüfter ist steuerbar – siehe Warnungen oben / 'fanctl detect'");

            Auto = new Auto(stateDir);
            if (!dry) State.Write(fans.ConvertAll(delegate(Fan f) { return f.Out; }));

            // restore the last chosen profile
            string id = null;
            try { if (File.Exists(ProfileFile)) id = File.ReadAllText(ProfileFile).Trim(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (!string.IsNullOrEmpty(id))
            {
                int i = ProfileIdx(Config.LegacyId(id));
                if (i >= 0) { manual = i; SetProfile(i); }
                else Log.Line("Gespeichertes Profil '" + id + "' gibt es nicht mehr – Standard wird benutzt");
            }
        }

        static Func<double> Open(SensorCfg c)
        {
            if (c.Nvml)
            {
                Nvml nv = Nvml.Get();
                if (c.Gpu >= nv.Count) throw new FanctlException("NVIDIA-Karte " + c.Gpu + " nicht gefunden");
                return delegate { return nv.Temp(c.Gpu); };
            }
            Chip chip = Hwmon.Find(c.Chip);
            int n = Hwmon.FindTemp(chip, c.Label, c.Input);
            return delegate { return chip.ReadTemp(n); };
        }

        List<ActiveCurve> MakeCurves(FanCfg f)
        {
            List<ActiveCurve> l = new List<ActiveCurve>();
            foreach (Curve c in f.Curves)
            {
                int i = sensors.FindIndex(delegate(Sensor s) { return s.Cfg.Name == c.Sensor; });
                if (i >= 0 && sensors[i].Read != null) l.Add(new ActiveCurve { Sensor = i, Pts = c.Pts });
            }
            return l;
        }

        string ProfileFile { get { return Path.Combine(stateDir, "profile"); } }
        int ProfileIdx(string id) { return profiles.FindIndex(delegate(ProfileCfg p) { return p.Id == id; }); }

        void SetProfile(int i)
        {
            profile = i;
            foreach (Fan f in fans)
            {
                FanPatch x = profiles[i].Patches.Find(delegate(FanPatch p) { return p.Fan == f.Base.Name; });
                f.Cfg = x == null ? f.Base : f.Base.Patched(x);
                f.Curves = MakeCurves(f.Cfg);
            }
            Log.Line("Profil: " + profiles[i].Label + " (" + profiles[i].Id + ")");
        }

        public static double Eval(Pt[] p, double t)
        {
            if (t <= p[0].T) return p[0].P;
            for (int i = 1; i < p.Length; i++)
                if (t <= p[i].T) return p[i - 1].P + (p[i].P - p[i - 1].P) * (t - p[i - 1].T) / (p[i].T - p[i - 1].T);
            return p[p.Length - 1].P;
        }

        /// Evaluate the automation rules and switch profile if needed.
        void RunAuto(double now)
        {
            int before = Auto.Active;
            Auto.Eval(now, delegate(string id) { return ProfileIdx(id) >= 0; });
            int want = Auto.Active >= 0 ? ProfileIdx(Auto.Rules[Auto.Active].Profile) : manual;
            if (want == profile) return;
            if (Auto.Active >= 0) Log.Line("Automatik: " + Auto.Reason + " – " + profiles[want].Label);
            else if (before >= 0) Log.Line("Automatik: keine Regel passt mehr – zurück zu " + profiles[want].Label);
            SetProfile(want);
        }

        /// Before sleep, hibernation or a fast-startup shutdown: BIOS/driver are in charge until Resumed().
        public void Suspend()
        {
            if (dry || Paused) return;
            Paused = true;
            foreach (Fan f in fans)
                try { f.Out.Release(); }
                catch (FanctlException e) { Log.Line(f.Cfg.Name + ": " + e.Message); }
            Log.Line("Energiesparen: Lüfter an BIOS/Treiber übergeben");
        }
        public bool Paused { get; private set; }

        /// After sleep: fresh sensor values, then take the fans again without a ramp.
        public void Resumed()
        {
            if (Paused) Log.Line("Aufgewacht: fanctl steuert wieder");
            Paused = false;
            double now = Time();
            foreach (Sensor s in sensors) { s.Value = s.Raw = null; s.Due = now; }
            foreach (Fan f in fans) { f.First = true; f.Out.Reset(); }
        }

        void ReadSensors(double now, double dt, out int crit)
        {
            crit = -1;
            for (int i = 0; i < sensors.Count; i++)
            {
                Sensor s = sensors[i];
                if (s.Read == null) continue;
                if (now < s.Due)
                {
                    // Not due: keep the last value, keep checking only the critical limit.
                    if (s.Raw.HasValue && s.Raw.Value >= s.Cfg.Critical && crit < 0) crit = i;
                    continue;
                }
                double sdt = s.Value.HasValue ? Clamp(now - (s.Due - s.Cfg.Poll), 0.05, 30) : dt;
                s.Due = now + s.Cfg.Poll - 0.05;
                try
                {
                    double t = s.Read() + s.Cfg.Offset;
                    if (s.Failing) { Log.Line("Sensor '" + s.Cfg.Name + "' liefert wieder Werte"); s.Failing = false; }
                    // EMA, independent of tick length: alpha per second
                    double a = 1 - Math.Pow(1 - s.Cfg.Smoothing, sdt);
                    s.Value = s.Value.HasValue ? s.Value.Value + a * (t - s.Value.Value) : t;
                    s.Raw = t;
                    if (t >= s.Cfg.Critical && crit < 0) crit = i;
                }
                catch (FanctlException e)
                {
                    if (!s.Failing)
                    {
                        Log.Line("Sensor '" + s.Cfg.Name + "' Lesefehler: " + e.Message + " → abhängige Lüfter auf 100 %");
                        s.Failing = true;
                    }
                    s.Value = s.Raw = null;
                }
            }
        }

        static double Clamp(double v, double lo, double hi) { return Math.Min(Math.Max(v, lo), hi); }

        public void Tick()
        {
            if (Paused) return;
            double now = Time();
            if (now >= Auto.Next) RunAuto(now);
            double dt = Clamp(now - last, 0.05, 10);
            last = now;
            bool force = now - lastReassert >= reassert;
            if (force) { lastReassert = now; reassertN++; }
            bool forceNv = force && reassertN % 6 == 0;

            int crit;
            ReadSensors(now, dt, out crit);
            if (crit != critical)
            {
                if (crit >= 0)
                    Log.Line(string.Format("KRITISCH: {0} = {1:0.0} °C ≥ {2:0} °C → alle Lüfter 100 %", sensors[crit].Cfg.Name, sensors[crit].Raw, sensors[crit].Cfg.Critical));
                else Log.Line("Temperaturen wieder unter der kritischen Grenze");
                critical = crit;
            }
            if (boost.HasValue && now >= boost.Value) { boost = null; Log.Line("Boost beendet"); }

            foreach (Fan f in fans) Control(f, now, dt, f.Base.Nvml ? forceNv : force);
        }

        void Control(Fan f, double now, double dt, bool force)
        {
            double target = 0;
            Why why = Why.Min;
            int ws = 0;
            if (f.Curves.Count == 0) target = f.Cfg.Max;
            foreach (ActiveCurve c in f.Curves)
            {
                double? v = sensors[c.Sensor].Value;
                if (!v.HasValue) { target = 100; why = Why.SensorFail; ws = c.Sensor; break; }
                // Up immediately, down only after dropping by `hysteresis`.
                double e = c.Eff.HasValue ? Clamp(c.Eff.Value, v.Value, v.Value + f.Cfg.Hysteresis) : v.Value;
                c.Eff = e;
                double p = Eval(c.Pts, e);
                if (p > target) { target = p; why = Why.Curve; ws = c.Sensor; }
            }
            if (f.Override.HasValue && now >= f.OverrideUntil) f.Override = null;
            bool jump = f.First;
            if (why != Why.SensorFail)
            {
                if (f.Override.HasValue) { target = f.Override.Value; why = Why.Manual; jump = true; }
                if (boost.HasValue) { target = 100; why = Why.Boost; jump = true; }
            }
            bool sensorFail = why == Why.SensorFail;
            if (critical >= 0) { target = 100; why = Why.Critical; ws = critical; }
            bool emergency = why == Why.Critical || why == Why.SensorFail || why == Why.Boost;
            jump |= emergency;
            // Hot zone: an i9-10900F heats up by ~4 °C/s under full load, so from a curve value
            // of 80 % on there is no ramp but straight up (in every profile).
            if (why == Why.Curve && target >= 80) jump = true;
            double cap = emergency ? 100 : f.Cfg.Max;
            if (target < f.Cfg.Min) { target = f.Cfg.Min; if (why == Why.Curve) why = Why.Min; }
            target = Math.Min(target, cap);

            double cur = f.Pct;
            double next = target > cur ? (jump ? target : Math.Min(cur + f.Cfg.UpRate * dt, target)) : Math.Max(cur - f.Cfg.DownRate * dt, target);
            if (!f.First && cur < 1 && next > 0) next = Math.Max(next, f.Cfg.Start); // kick-start from standstill
            f.Pct = next;
            f.Target = target;
            f.Why = why;
            f.WhySensor = ws;
            f.First = false;

            try
            {
                if (!CheckHandover(f, now, sensorFail)) f.Out.Apply(f.Pct, force);
                if (f.Err) { Log.Line("Lüfter '" + f.Cfg.Name + "' wieder steuerbar"); f.Err = false; }
            }
            catch (FanctlException e)
            {
                if (!f.Err) Log.Line("Lüfter '" + f.Cfg.Name + "': " + e.Message);
                f.Err = true;
                f.Out.Reset();
            }
        }

        /// Returns true while BIOS/driver are in charge of this fan.
        bool CheckHandover(Fan f, double now, bool fault)
        {
            if (fault)
            {
                f.OkSince = double.NaN;
                if (double.IsNaN(f.FaultSince)) f.FaultSince = now;
                if (!f.Released && now - f.FaultSince >= Handover)
                {
                    f.Out.Release();
                    f.Released = true;
                    Log.Line("Lüfter '" + f.Cfg.Name + "': Sensor fehlt weiter → an die BIOS-/Treiber-Automatik übergeben");
                }
            }
            else
            {
                f.FaultSince = double.NaN;
                if (f.Released)
                {
                    if (double.IsNaN(f.OkSince)) f.OkSince = now;
                    if (now - f.OkSince >= Handover)
                    {
                        f.Released = false;
                        f.OkSince = double.NaN;
                        f.Pct = Clamp(f.Out.Current(), f.Cfg.Min, 100);
                        Log.Line("Lüfter '" + f.Cfg.Name + "': fanctl steuert wieder");
                    }
                }
            }
            return f.Released;
        }

        // ───────────────────────────── Commands ─────────────────────────────

        List<Fan> Pick(string name)
        {
            if (name == "all") return fans;
            Fan f = fans.Find(delegate(Fan x) { return x.Cfg.Name == name; });
            if (f == null) throw new FanctlException("unbekannter Lüfter '" + name + "' (vorhanden: " + string.Join(", ", fans.ConvertAll(delegate(Fan x) { return x.Cfg.Name; })) + ", all)");
            return new List<Fan> { f };
        }

        static double Secs(string s, double now)
        {
            double n;
            if (!double.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out n) || n > 1e7) throw new FanctlException("'" + s + "' ist keine Sekundenzahl");
            return n > 0 ? now + n : double.PositiveInfinity;
        }

        void Known(string id) { if (ProfileIdx(id) < 0) throw new FanctlException("unbekanntes Profil '" + id + "' (vorhanden: " + string.Join(", ", profiles.ConvertAll(delegate(ProfileCfg p) { return p.Id; })) + ")"); }

        /// Handles a command from the pipe. `changed`: re-run the control loop now?
        public string Command(string msg, out bool changed)
        {
            string[] p = msg.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            changed = false;
            try
            {
                string r = Query(p);
                if (r != null) return r;
                r = Change(p);
                changed = true;
                return r;
            }
            catch (FanctlException e) { return "Error: " + e.Message + "\n"; }
        }

        string Query(string[] p)
        {
            string c = p.Length == 0 ? "status" : p[0];
            if (c == "json" && p.Length == 2 && p[1] == "brief") return Json(false);
            if (p.Length > 1) return null;
            StringBuilder o = new StringBuilder();
            switch (c)
            {
                case "status": return Status();
                case "ping": return "pong\n";
                case "json": return Json(true);
                case "profile":
                case "profiles":
                    for (int i = 0; i < profiles.Count; i++)
                        o.AppendFormat("{0} {1,-12} {2,-14} {3}\n", i == profile ? "▶" : " ", profiles[i].Id, profiles[i].Label, profiles[i].Desc);
                    return o.ToString();
                case "automation":
                    return "Automatik: " + (Auto.Enabled ? "an" : "aus") + (Auto.Active >= 0 ? " – Regel " + (Auto.Active + 1) + " aktiv (" + Auto.Reason + ")" : "") + "\n";
                case "rules":
                case "rule":
                    for (int i = 0; i < Auto.Rules.Count; i++)
                    {
                        int k = ProfileIdx(Auto.Rules[i].Profile);
                        o.AppendFormat("{0} {1,2}. {2,-32} → {3}\n", i == Auto.Active ? "▶" : " ", i + 1, Auto.Rules[i].Describe(), k < 0 ? "??" : profiles[k].Label);
                    }
                    return o.Length > 0 ? o.ToString() : "Keine Regeln. Beispiel: fanctl rule add time 22:00 07:00 quiet\n";
            }
            return null;
        }

        string Change(string[] p)
        {
            double now = Time();
            if (p[0] == "profile" && p.Length == 2)
            {
                Known(p[1]);
                manual = ProfileIdx(p[1]);
                if (!dry)
                    try { Files.WriteAtomic(ProfileFile, p[1] + "\n"); }
                    catch (IOException e) { Log.Line("Warnung: Profil nicht gespeichert: " + e.Message); }
                // A click must always take effect: if a rule is active, pause the automation.
                bool paused = Auto.Enabled && Auto.Active >= 0;
                if (paused) { Auto.Enabled = false; Auto.Save(); }
                RunAuto(now);
                return "Profil: " + profiles[manual].Label + (paused ? " (Automatik pausiert – 'fanctl automation on')" : "") + "\n";
            }
            if (p[0] == "automation" && p.Length == 2 && (p[1] == "on" || p[1] == "off"))
            {
                Auto.Enabled = p[1] == "on";
                Auto.Save();
                RunAuto(now);
                return "Automatik " + (Auto.Enabled ? "an" : "aus") + "\n";
            }
            if (p[0] == "rule" && p.Length >= 3) return ChangeRule(p, now);
            if (p[0] == "boost" && p.Length <= 2 && !(p.Length == 2 && p[1] == "off"))
            {
                string s = p.Length == 2 ? p[1] : "30";
                boost = Secs(s, now);
                bool open = double.IsInfinity(boost.Value);
                Log.Line(open ? "Boost bis zum Abschalten" : "Boost für " + s + " s");
                return open ? "Boost: alle Lüfter 100 % bis 'fanctl auto'\n" : "Boost: alle Lüfter 100 % für " + s + " s\n";
            }
            if (p[0] == "boost" || (p[0] == "auto" && (p.Length == 1 || (p.Length == 2 && p[1] == "all"))))
            {
                boost = null;
                foreach (Fan f in fans) f.Override = null;
                return "Alle Lüfter wieder nach Kurve\n";
            }
            if (p[0] == "auto" && p.Length == 2)
            {
                foreach (Fan f in Pick(p[1])) f.Override = null;
                return p[1] + ": wieder nach Kurve\n";
            }
            if (p[0] == "set" && (p.Length == 3 || p.Length == 4))
            {
                double v;
                if (!double.TryParse(p[2].TrimEnd('%'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out v)) throw new FanctlException("'" + p[2] + "' ist keine Prozentzahl");
                if (v > 100) throw new FanctlException("Prozent muss zwischen 0 und 100 liegen");
                double until = p.Length == 4 ? Secs(p[3], now) : double.PositiveInfinity;
                string o = "";
                foreach (Fan f in Pick(p[1]))
                {
                    double eff = Clamp(v, f.Cfg.Min, 100);
                    f.Override = eff;
                    f.OverrideUntil = until;
                    o += f.Cfg.Name + ": " + eff.ToString("0") + " %" + (eff > v ? " (Minimum dieses Lüfters)" : "") + (double.IsInfinity(until) ? "" : " für " + p[3] + " s") + "\n";
                }
                return o;
            }
            throw new FanctlException("unbekannter Befehl '" + string.Join(" ", p) + "' (status|boost [s|off]|set LÜFTER % [s]|auto [LÜFTER]|profile [NAME])");
        }

        string ChangeRule(string[] p, double now)
        {
            string r;
            if (p[1] == "add")
            {
                Rule x;
                if (p[2] == "program" && p.Length == 5) { Known(p[4]); x = Rule.NewProgram(p[3], p[4]); }
                else if (p[2] == "time" && (p.Length == 6 || p.Length == 7)) { Known(p[5]); x = Rule.NewTime(p[3], p[4], p.Length == 7 ? p[6] : "", p[5]); }
                else throw new FanctlException("rule add program NAME PROFIL | rule add time HH:MM HH:MM PROFIL [TAGE]");
                if (Auto.Rules.Count >= 32) throw new FanctlException("höchstens 32 Regeln");
                Auto.Rules.Add(x);
                r = "Regel " + Auto.Rules.Count + " angelegt: " + x.Describe() + "\n";
            }
            else
            {
                int n;
                if (p.Length != 3 || Array.IndexOf(new[] { "del", "up", "down" }, p[1]) < 0) throw new FanctlException("rule del|up|down NUMMER");
                if (!int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out n) || n < 1 || n > Auto.Rules.Count) throw new FanctlException("ungültige Regelnummer");
                int i = n - 1, j = p[1] == "up" ? i - 1 : i + 1;
                Rule x = Auto.Rules[i];
                if (p[1] == "del") Auto.Rules.RemoveAt(i);
                else if (j >= 0 && j < Auto.Rules.Count) { Auto.Rules[i] = Auto.Rules[j]; Auto.Rules[j] = x; }
                r = "ok\n";
            }
            Auto.Save();
            RunAuto(now);
            return r;
        }

        // ───────────────────────────── Output ─────────────────────────────

        static string F(double v, string fmt) { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        static string Js(string s)
        {
            StringBuilder o = new StringBuilder("\"");
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') o.Append('\\').Append(c);
                else if (c < 0x20) o.Append("\\u" + ((int)c).ToString("x4"));
                else o.Append(c);
            }
            return o.Append('"').ToString();
        }

        static string Join<T>(IEnumerable<T> l, Func<T, string> f)
        {
            List<string> o = new List<string>();
            foreach (T x in l) o.Add(f(x));
            return "[" + string.Join(",", o) + "]";
        }

        /// Machine-readable state for the widget. Same keys as the original, plus "released".
        public string Json(bool withFeedback)
        {
            double now = Time();
            string mode = critical >= 0 ? "critical" : boost.HasValue ? "boost" : fans.Exists(delegate(Fan f) { return f.Override.HasValue; }) ? "manual" : "auto";
            double left = !boost.HasValue ? 0 : double.IsInfinity(boost.Value) ? -1 : Math.Floor(Math.Max(boost.Value - now, 0));
            return "{\"profile\":" + Js(profiles[profile].Id) + ",\"mode\":\"" + mode + "\",\"boost_left\":" + F(left, "0") + ",\"dry\":" + (dry ? "true" : "false")
                + ",\"profiles\":" + Join(profiles, delegate(ProfileCfg p)
                {
                    return "{\"id\":" + Js(p.Id) + ",\"label\":" + Js(p.Label) + ",\"desc\":" + Js(p.Desc) + ",\"icon\":" + Js(p.Icon) + "}";
                })
                + ",\"sensors\":" + Join(sensors.FindAll(delegate(Sensor s) { return s.Read != null; }), delegate(Sensor s)
                {
                    return "{\"name\":" + Js(s.Cfg.Name) + ",\"temp\":" + (s.Value.HasValue ? F(s.Value.Value, "0.0") : "null") + ",\"crit\":" + F(s.Cfg.Critical, "0.##") + "}";
                })
                + ",\"fans\":" + Join(fans, delegate(Fan f)
                {
                    string unit = "";
                    int? fb = withFeedback ? f.Out.Feedback(out unit) : null;
                    return "{\"name\":" + Js(f.Cfg.Name) + ",\"pct\":" + F(f.Pct, "0") + ",\"target\":" + F(f.Target, "0") + ",\"feedback\":" + (fb.HasValue ? F(fb.Value, "0") : "null")
                        + ",\"unit\":" + Js(fb.HasValue ? unit : "") + ",\"manual\":" + (f.Override.HasValue ? "true" : "false") + ",\"released\":" + (f.Released ? "true" : "false") + "}";
                })
                + ",\"automation\":" + (Auto.Enabled ? "true" : "false") + ",\"manual_profile\":" + Js(profiles[manual].Id) + ",\"auto_rule\":" + Auto.Active + ",\"auto_reason\":" + Js(Auto.Reason)
                + ",\"rules\":" + Join(Auto.Rules, delegate(Rule r)
                {
                    bool prog = r.Program != null;
                    return "{\"kind\":\"" + (prog ? "program" : "time") + "\",\"pattern\":" + Js(r.Program ?? "") + ",\"from\":\"" + (prog ? "" : Auto.Hm(r.From)) + "\",\"to\":\"" + (prog ? "" : Auto.Hm(r.To))
                        + "\",\"days\":\"" + (prog ? "" : Auto.DaysText(r.Days)) + "\",\"profile\":" + Js(r.Profile) + ",\"text\":" + Js(r.Describe()) + "}";
                }) + "}\n";
        }

        static string Rest(double until, double now) { return F(Math.Floor(Math.Max(until - now, 0)), "0"); }

        public string Status()
        {
            double now = Time();
            StringBuilder s = new StringBuilder();
            string mode = critical >= 0 ? "KRITISCH (" + sensors[critical].Cfg.Name + ")"
                : !boost.HasValue ? "auto"
                : double.IsInfinity(boost.Value) ? "BOOST (bis 'fanctl auto')" : "BOOST (noch " + Rest(boost.Value, now) + " s)";
            s.Append("fanctl " + Program.Version + " – Profil: " + profiles[profile].Label + (Auto.Active >= 0 ? " (Automatik: " + Auto.Reason + ")" : "") + " – Modus: " + mode + (dry ? "  [PROBELAUF]" : "") + "\n");
            s.AppendFormat("\n{0,-12} {1,9} {2,9} {3,8}\n", "SENSOR", "GEGLÄTTET", "AKTUELL", "KRIT.");
            foreach (Sensor x in sensors)
            {
                Sensor y = x;
                Func<double?, string> f = delegate(double? v) { return y.Read == null ? "fehlt" : v.HasValue ? v.Value.ToString("0.0") + " °C" : "FEHLER"; };
                s.AppendFormat("{0,-12} {1,9} {2,9} {3,5:0} °C\n", x.Cfg.Name, f(x.Value), f(x.Raw), x.Cfg.Critical);
            }
            s.AppendFormat("\n{0,-12} {1,5} {2,5} {3,10}  {4}\n", "LÜFTER", "JETZT", "ZIEL", "GEMESSEN", "GRUND");
            foreach (Fan f in fans)
            {
                string unit;
                DryOut d = f.Out as DryOut;
                int? v = f.Out.Feedback(out unit);
                string fb = d != null && d.Simulated ? "simuliert" : v.HasValue ? v.Value + " " + unit : "–";
                string why = "";
                switch (f.Why)
                {
                    case Why.Curve: why = "Kurve " + sensors[f.WhySensor].Cfg.Name; break;
                    case Why.Min: why = "Minimum"; break;
                    case Why.Manual: why = double.IsInfinity(f.OverrideUntil) ? "von Hand" : "von Hand (noch " + Rest(f.OverrideUntil, now) + " s)"; break;
                    case Why.Boost: why = "Boost"; break;
                    case Why.Critical: why = "KRITISCH: " + sensors[f.WhySensor].Cfg.Name; break;
                    case Why.SensorFail: why = "Sensorfehler: " + sensors[f.WhySensor].Cfg.Name; break;
                }
                if (f.Released) why = "BIOS-/Treiber-Automatik (" + why + ")";
                s.AppendFormat("{0,-12} {1,4:0}% {2,4:0}% {3,10}  {4}{5}\n", f.Cfg.Name, f.Pct, f.Target, fb, why, f.Err ? "  ⚠ Schreibfehler" : "");
            }
            return s.ToString();
        }

        public string Line()
        {
            string s = "";
            foreach (Sensor x in sensors) if (x.Value.HasValue) s += x.Cfg.Name + " " + x.Value.Value.ToString("0.0") + "°  ";
            s += "|";
            foreach (Fan f in fans) s += "  " + f.Cfg.Name + " " + f.Pct.ToString("0") + "%";
            return s;
        }

        /// Hand all fans back to BIOS/driver.
        public void Dispose()
        {
            if (dry || restored) return;
            restored = true;
            bool ok = true;
            foreach (Fan f in fans)
                try { f.Out.Release(); }
                catch (FanctlException e) { ok = false; Log.Line(f.Cfg.Name + ": Rückgabe fehlgeschlagen: " + e.Message); }
            if (ok) { State.Delete(); Log.Line("Lüfter an BIOS/Treiber zurückgegeben"); }
        }
    }

    // ───────────────────────────── State file ─────────────────────────────

    /// C:\ProgramData\fanctl\fanctl.state: which fans fanctl holds and what was set before.
    /// It is deleted once everything has been handed back, so if it exists, a previous run
    /// ended without cleaning up.
    static class State
    {
        public static string File = Paths.State;

        static List<string[]> Read()
        {
            List<string[]> l = new List<string[]>();
            if (System.IO.File.Exists(File))
                foreach (string s in System.IO.File.ReadAllLines(File)) l.Add(s.Split('\t'));
            return l;
        }

        public static Dictionary<string, int> Saved()
        {
            Dictionary<string, int> m = new Dictionary<string, int>();
            foreach (string[] p in Read())
            {
                int v;
                if (p.Length == 4 && p[0] == "hwmon" && int.TryParse(p[3], out v)) m[p[1] + " " + p[2]] = v;
            }
            return m;
        }

        /// Must be on disk before the first write to a fan.
        public static void Write(List<Output> outs)
        {
            string s = "";
            foreach (Output o in outs) s += o.StateLine();
            try { Files.WriteAtomic(File, s); }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                throw new FanctlException(File + ": " + e.Message);
            }
        }

        public static void Delete()
        {
            try { System.IO.File.Delete(File); }
            catch (IOException e) { Log.Line(File + ": " + e.Message); }
            catch (UnauthorizedAccessException e) { Log.Line(File + ": " + e.Message); }
        }

        /// `fanctl restore`: hand back what a killed run left behind. Returns the number of fans, -1 = nothing to do.
        public static int Restore()
        {
            List<string[]> lines = Read();
            if (lines.Count == 0) return -1;
            int n = 0;
            string errs = "";
            foreach (string[] p in lines)
            {
                try
                {
                    int a, b;
                    if (p.Length == 4 && p[0] == "hwmon" && int.TryParse(p[2], out a) && int.TryParse(p[3], out b)) { Hwmon.FindFanChip(p[1]).Release(a, b); n++; }
                    else if (p.Length == 3 && p[0] == "nvml" && int.TryParse(p[1], out a) && int.TryParse(p[2], out b)) { Nvml.Get().SetDefault(a, b); n++; }
                }
                catch (FanctlException e) { errs += "\n  " + e.Message; }
            }
            if (errs.Length > 0) throw new FanctlException("Rückgabe unvollständig:" + errs);
            Delete();
            return n;
        }
    }
}
