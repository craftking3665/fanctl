// Config in TOML format (subset: sections, strings, numbers, bools, arrays, also
// multi-line). Port of src/config.rs of craftking3665/fanctl (MIT). The file format is
// unchanged, so a Linux fanctl.toml works here too.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Fanctl
{
    /// Expected errors (bad input, missing hardware): shown as one line, without a stack trace.
    public sealed class FanctlException : Exception
    {
        public FanctlException(string msg) : base(msg) { }
    }

    public enum Kind { Str, Num, Bool, Arr }

    public sealed class Value
    {
        public Kind Kind;
        public string Str;
        public double Num;
        public bool Bool;
        public List<Value> Arr;
    }

    public sealed class Entry
    {
        public string Key;
        public Value Val;
        public int Line;
    }

    public struct Pt
    {
        public double T, P;
        public Pt(double t, double p) { T = t; P = p; }
    }

    public sealed class Table
    {
        public string Name = "";
        public List<Entry> Entries = new List<Entry>();

        public Value Get(string k)
        {
            foreach (Entry e in Entries) if (e.Key == k) return e.Val;
            return null;
        }
        public FanctlException Err(string k, string m) { return new FanctlException("[" + Name + "] " + k + ": " + m); }

        public double? Num(string k)
        {
            Value v = Get(k);
            if (v == null) return null;
            if (v.Kind != Kind.Num) throw Err(k, "Zahl erwartet");
            return v.Num;
        }
        public double NumOr(string k, double d) { double? v = Num(k); return v.HasValue ? v.Value : d; }
        public double Pct(string k, double d)
        {
            double v = NumOr(k, d);
            if (!(v >= 0 && v <= 100)) throw Err(k, "muss zwischen 0 und 100 liegen");
            return v;
        }
        public int? Idx(string k)
        {
            double? v = Num(k);
            if (!v.HasValue) return null;
            if (!(v.Value >= 0 && v.Value < int.MaxValue) || v.Value != Math.Floor(v.Value)) throw Err(k, "ganze Zahl ab 0 erwartet");
            return (int)v.Value;
        }
        public string Text(string k)
        {
            Value v = Get(k);
            if (v == null) return null;
            if (v.Kind != Kind.Str) throw Err(k, "Text in \"...\" erwartet");
            return v.Str;
        }
        public void Allow(string[] keys, string prefix)
        {
            foreach (Entry e in Entries)
                if (Array.IndexOf(keys, e.Key) < 0 && !(prefix != null && e.Key.StartsWith(prefix, StringComparison.Ordinal)))
                    throw new FanctlException("Zeile " + e.Line + ": unbekannter Schlüssel '" + e.Key + "' in [" + Name + "]");
        }
    }

    public static class Toml
    {
        static string StripComment(string line)
        {
            bool inStr = false, esc = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (esc) esc = false;
                else if (c == '\\' && inStr) esc = true;
                else if (c == '"') inStr = !inStr;
                else if (c == '#' && !inStr) return line.Substring(0, i);
            }
            return line;
        }

        static int Depth(string s)
        {
            int d = 0;
            bool inStr = false, esc = false;
            foreach (char c in s)
            {
                if (esc) esc = false;
                else if (c == '\\' && inStr) esc = true;
                else if (c == '"') inStr = !inStr;
                else if (c == '[' && !inStr) d++;
                else if (c == ']' && !inStr) d--;
            }
            return d;
        }

        sealed class P
        {
            public string S;
            public int I;

            public void Ws() { while (I < S.Length && (S[I] == ' ' || S[I] == '\t' || S[I] == '\n' || S[I] == '\r')) I++; }

            public Value Read(int nesting)
            {
                if (nesting > 16) throw new FanctlException("zu tief verschachtelt");
                Ws();
                if (I >= S.Length) throw new FanctlException("Wert fehlt");
                char c = S[I];
                if (c == '"')
                {
                    I++;
                    StringBuilder o = new StringBuilder();
                    while (true)
                    {
                        if (I >= S.Length) throw new FanctlException("Text nicht abgeschlossen");
                        char x = S[I];
                        if (x == '"') { I++; break; }
                        if (x == '\\')
                        {
                            if (I + 1 >= S.Length) throw new FanctlException("Text nicht abgeschlossen");
                            char y = S[I + 1];
                            o.Append(y == 'n' ? '\n' : y == 't' ? '\t' : y);
                            I += 2;
                        }
                        else { o.Append(x); I++; }
                    }
                    return new Value { Kind = Kind.Str, Str = o.ToString() };
                }
                if (c == '[')
                {
                    I++;
                    List<Value> v = new List<Value>();
                    while (true)
                    {
                        Ws();
                        if (I >= S.Length) throw new FanctlException("']' fehlt");
                        if (S[I] == ']') { I++; break; }
                        v.Add(Read(nesting + 1));
                        Ws();
                        if (I < S.Length && S[I] == ',') { I++; continue; }
                        if (I < S.Length && S[I] == ']') { I++; break; }
                        throw new FanctlException("',' oder ']' erwartet");
                    }
                    return new Value { Kind = Kind.Arr, Arr = v };
                }
                int st = I;
                while (I < S.Length && ",] \t\n\r".IndexOf(S[I]) < 0) I++;
                string tok = S.Substring(st, I - st);
                if (tok == "true") return new Value { Kind = Kind.Bool, Bool = true };
                if (tok == "false") return new Value { Kind = Kind.Bool, Bool = false };
                double n;
                if (double.TryParse(tok.Replace("_", ""), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                        CultureInfo.InvariantCulture, out n) && !double.IsNaN(n) && !double.IsInfinity(n))
                    return new Value { Kind = Kind.Num, Num = n };
                throw new FanctlException("ungültiger Wert '" + tok + "' (Text gehört in \"...\")");
            }
        }

        public static List<Table> Parse(string src)
        {
            List<Table> tables = new List<Table>();
            tables.Add(new Table());
            string pending = "";
            int pendingLine = 0;
            string[] lines = src.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                int ln = i + 1;
                string line = StripComment(lines[i]);
                if (pending.Length == 0)
                {
                    string t = line.Trim();
                    if (t.Length == 0) continue;
                    if (t[0] == '[' && t.IndexOf('=') < 0)
                    {
                        string name = t.EndsWith("]", StringComparison.Ordinal) && t.Length > 2 ? t.Substring(1, t.Length - 2).Trim() : "";
                        if (name.Length == 0) throw new FanctlException("Zeile " + ln + ": ungültiger Abschnitt '" + t + "'");
                        foreach (Table x in tables)
                            if (x.Name == name) throw new FanctlException("Zeile " + ln + ": Abschnitt [" + name + "] doppelt");
                        tables.Add(new Table { Name = name });
                        continue;
                    }
                    pendingLine = ln;
                }
                pending += line + "\n";
                if (Depth(pending) > 0) continue;
                string stmt = pending;
                pending = "";
                int eq = stmt.IndexOf('=');
                if (eq < 0) throw new FanctlException("Zeile " + pendingLine + ": 'schlüssel = wert' erwartet");
                string key = stmt.Substring(0, eq).Trim().Trim('"');
                if (key.Length == 0) throw new FanctlException("Zeile " + pendingLine + ": Schlüssel fehlt");
                P p = new P { S = stmt.Substring(eq + 1) };
                Value val;
                try { val = p.Read(0); }
                catch (FanctlException e) { throw new FanctlException("Zeile " + pendingLine + ": " + e.Message); }
                p.Ws();
                if (p.I < p.S.Length) throw new FanctlException("Zeile " + pendingLine + ": unerwartete Zeichen nach dem Wert");
                Table tbl = tables[tables.Count - 1];
                if (tbl.Get(key) != null) throw new FanctlException("Zeile " + pendingLine + ": '" + key + "' doppelt");
                tbl.Entries.Add(new Entry { Key = key, Val = val, Line = pendingLine });
            }
            if (pending.Length > 0) throw new FanctlException("Zeile " + pendingLine + ": Liste nicht abgeschlossen");
            return tables;
        }
    }

    // ───────────────────────────── Typed config ─────────────────────────────

    public sealed class Curve
    {
        public string Sensor;
        public Pt[] Pts;
    }

    public sealed class SensorCfg
    {
        public string Name;
        public bool Nvml;
        public string Chip, Label;
        public int? Input;
        public int Gpu;
        public double Smoothing, Critical, Offset; // smoothing: EMA factor per second (1 = none)
        public double Poll;                        // seconds
    }

    public sealed class FanPatch
    {
        public string Fan;
        public double? Min, Max, UpRate, DownRate, Hysteresis;
        public List<Curve> Curves = new List<Curve>();
    }

    public sealed class ProfileCfg
    {
        public string Id, Label, Desc = "", Icon;
        public List<FanPatch> Patches = new List<FanPatch>();
    }

    public sealed class FanCfg
    {
        public string Name;
        public bool Nvml;
        public string Chip;
        public int Pwm, Tach, Gpu;
        public int? GpuFan;
        public double Min, Max, Start, UpRate, DownRate, Hysteresis;
        public List<Curve> Curves = new List<Curve>();

        public FanCfg Clone()
        {
            FanCfg f = (FanCfg)MemberwiseClone();
            f.Curves = new List<Curve>(Curves);
            return f;
        }

        /// Apply a profile. `min` can never drop below the calibrated base value,
        /// otherwise the fan would stall.
        public FanCfg Patched(FanPatch p)
        {
            FanCfg f = Clone();
            if (p.Min.HasValue) f.Min = Math.Max(p.Min.Value, Min);
            if (p.Max.HasValue) f.Max = Math.Max(p.Max.Value, f.Min);
            f.Max = Math.Max(f.Max, f.Min);
            if (p.UpRate.HasValue) f.UpRate = Math.Max(p.UpRate.Value, 0.1);
            if (p.DownRate.HasValue) f.DownRate = Math.Max(p.DownRate.Value, 0.1);
            if (p.Hysteresis.HasValue) f.Hysteresis = Math.Max(p.Hysteresis.Value, 0);
            foreach (Curve c in p.Curves)
            {
                int i = f.Curves.FindIndex(delegate(Curve x) { return x.Sensor == c.Sensor; });
                if (i >= 0) f.Curves[i] = c; else f.Curves.Add(c);
            }
            return f;
        }
    }

    public sealed class Config
    {
        public double Interval = 1.0, Reassert = 10.0; // seconds
        public string Socket = Paths.DefaultPipe;
        public string SocketGroup;
        public List<SensorCfg> Sensors = new List<SensorCfg>();
        public List<FanCfg> Fans = new List<FanCfg>();
        /// Profile 0 = base settings from the [fan.*] sections
        public List<ProfileCfg> Profiles = new List<ProfileCfg>();

        /// Profile ids of earlier versions
        public static string LegacyId(string id) { return id == "leise" ? "quiet" : id == "leistung" ? "fullload" : id; }

        static Pt[] Points(Table t, string key, Value v)
        {
            FanctlException bad = t.Err(key, "erwartet [[Temperatur, Prozent], ...]");
            if (v.Kind != Kind.Arr) throw bad;
            Pt[] pts = new Pt[v.Arr.Count];
            for (int i = 0; i < pts.Length; i++)
            {
                Value it = v.Arr[i];
                if (it.Kind != Kind.Arr || it.Arr.Count != 2 || it.Arr[0].Kind != Kind.Num || it.Arr[1].Kind != Kind.Num) throw bad;
                pts[i] = new Pt(it.Arr[0].Num, it.Arr[1].Num);
            }
            if (pts.Length == 0) throw t.Err(key, "Kurve ist leer");
            for (int i = 0; i < pts.Length; i++)
            {
                if (i > 0 && pts[i].T <= pts[i - 1].T) throw t.Err(key, "Temperaturen müssen ansteigen");
                if (!(pts[i].P >= 0 && pts[i].P <= 100)) throw t.Err(key, "Prozentwerte müssen zwischen 0 und 100 liegen");
            }
            return pts;
        }

        public static Config Load(string path)
        {
            string src;
            try { src = File.ReadAllText(path, Encoding.UTF8); }
            catch (Exception e) { throw new FanctlException(path + ": " + e.Message); }
            try { return FromStr(src); }
            catch (FanctlException e) { throw new FanctlException(path + ": " + e.Message); }
        }

        static bool IsNvml(Table t)
        {
            string s = t.Text("source") ?? "hwmon";
            if (s == "hwmon") return false;
            if (s == "nvml" || s == "nvidia") return true;
            throw t.Err("source", "unbekannt: '" + s + "' (hwmon|nvml)");
        }

        public static Config FromStr(string src)
        {
            Config cfg = new Config();
            ProfileCfg std = new ProfileCfg { Id = "standard", Label = "Ausgewogen", Icon = "speedometer-symbolic" };
            cfg.Profiles.Add(std);
            foreach (Table t in Toml.Parse(src))
            {
                if (t.Name.Length == 0)
                {
                    if (t.Entries.Count > 0)
                        throw new FanctlException("Zeile " + t.Entries[0].Line + ": '" + t.Entries[0].Key + "' steht in keinem Abschnitt");
                }
                else if (t.Name == "daemon")
                {
                    t.Allow(new[] { "interval_ms", "reassert_s", "socket", "socket_group", "profile_label", "profile_description", "profile_icon" }, null);
                    std.Label = t.Text("profile_label") ?? std.Label;
                    std.Desc = t.Text("profile_description") ?? std.Desc;
                    std.Icon = t.Text("profile_icon") ?? std.Icon;
                    double ms = t.NumOr("interval_ms", 1000);
                    if (!(ms >= 100 && ms <= 10000)) throw t.Err("interval_ms", "100–10000 erlaubt");
                    cfg.Interval = ms / 1000;
                    cfg.Reassert = Math.Max(t.NumOr("reassert_s", 10), 1);
                    cfg.Socket = t.Text("socket") ?? cfg.Socket;
                    cfg.SocketGroup = t.Text("socket_group");
                }
                else if (t.Name.StartsWith("sensor.", StringComparison.Ordinal)) cfg.Sensors.Add(ReadSensor(t));
                else if (t.Name.StartsWith("fan.", StringComparison.Ordinal)) cfg.Fans.Add(ReadFan(t));
                else if (t.Name.StartsWith("profile.", StringComparison.Ordinal)) cfg.Profiles.Add(ReadProfile(t));
                else throw new FanctlException("unbekannter Abschnitt [" + t.Name + "] (erlaubt: daemon, sensor.NAME, fan.NAME, profile.NAME)");
            }

            Predicate<string> known = delegate(string s) { return cfg.Sensors.Exists(delegate(SensorCfg x) { return x.Name == s; }); };
            foreach (FanCfg f in cfg.Fans)
                foreach (Curve c in f.Curves)
                    if (!known(c.Sensor)) throw new FanctlException("[fan." + f.Name + "]: Sensor '" + c.Sensor + "' ist nicht definiert");
            foreach (ProfileCfg p in cfg.Profiles)
                foreach (FanPatch x in p.Patches)
                {
                    if (!cfg.Fans.Exists(delegate(FanCfg f) { return f.Name == x.Fan; }))
                        throw new FanctlException("[profile." + p.Id + "]: Lüfter '" + x.Fan + "' ist nicht definiert");
                    foreach (Curve c in x.Curves)
                        if (!known(c.Sensor)) throw new FanctlException("[profile." + p.Id + "]: Sensor '" + c.Sensor + "' ist nicht definiert");
                }
            if (cfg.Fans.Count == 0) throw new FanctlException("keine Lüfter ([fan.NAME]) eingetragen");
            return cfg;
        }

        static SensorCfg ReadSensor(Table t)
        {
            t.Allow(new[] { "source", "chip", "label", "input", "gpu", "smoothing", "critical", "offset", "poll_ms" }, null);
            SensorCfg s = new SensorCfg { Name = t.Name.Substring(7), Nvml = IsNvml(t) };
            if (s.Nvml) s.Gpu = t.Idx("gpu") ?? 0;
            else
            {
                s.Chip = t.Text("chip");
                if (s.Chip == null) throw t.Err("chip", "fehlt");
                s.Label = t.Text("label");
                s.Input = t.Idx("input");
                if (s.Label == null && !s.Input.HasValue) throw t.Err("label", "'label' oder 'input' angeben");
            }
            s.Smoothing = t.NumOr("smoothing", 1);
            if (!(s.Smoothing > 0 && s.Smoothing <= 1)) throw t.Err("smoothing", "muss größer als 0 und höchstens 1 sein");
            s.Critical = t.NumOr("critical", 90);
            s.Offset = t.NumOr("offset", 0);
            s.Poll = Math.Min(Math.Max(t.NumOr("poll_ms", 0), 0), 30000) / 1000;
            return s;
        }

        static FanCfg ReadFan(Table t)
        {
            t.Allow(new[] { "source", "chip", "pwm", "tach", "gpu", "fan", "min", "max", "start", "up_rate", "down_rate", "hysteresis" }, "curve.");
            FanCfg f = new FanCfg { Name = t.Name.Substring(4), Nvml = IsNvml(t) };
            if (f.Nvml) { f.Gpu = t.Idx("gpu") ?? 0; f.GpuFan = t.Idx("fan"); }
            else
            {
                f.Chip = t.Text("chip");
                if (f.Chip == null) throw t.Err("chip", "fehlt");
                int? pwm = t.Idx("pwm");
                if (!pwm.HasValue) throw t.Err("pwm", "fehlt");
                f.Pwm = pwm.Value;
                f.Tach = t.Idx("tach") ?? f.Pwm;
            }
            f.Min = t.Pct("min", 20);
            f.Max = t.Pct("max", 100);
            if (f.Min > f.Max) throw t.Err("min", "größer als max");
            foreach (Entry e in t.Entries)
                if (e.Key.StartsWith("curve.", StringComparison.Ordinal))
                    f.Curves.Add(new Curve { Sensor = e.Key.Substring(6), Pts = Points(t, e.Key, e.Val) });
            if (f.Curves.Count == 0) throw new FanctlException("[" + t.Name + "]: braucht mindestens eine Kurve 'curve.SENSOR = [...]'");
            f.Start = t.Pct("start", Math.Max(f.Min, 35));
            f.UpRate = Math.Max(t.NumOr("up_rate", 20), 0.1);
            f.DownRate = Math.Max(t.NumOr("down_rate", 3), 0.1);
            f.Hysteresis = Math.Max(t.NumOr("hysteresis", 2), 0);
            return f;
        }

        static ProfileCfg ReadProfile(Table t)
        {
            string id = t.Name.Substring(8);
            bool ok = id.Length > 0 && id != "standard";
            foreach (char c in id) if (!(c < 128 && (char.IsLetterOrDigit(c) || c == '_' || c == '-'))) ok = false;
            if (!ok) throw new FanctlException("[" + t.Name + "]: ungültiger Profilname (a-z, 0-9, _ -; 'standard' ist vergeben)");
            ProfileCfg p = new ProfileCfg { Id = id, Label = t.Text("label") ?? id, Desc = t.Text("description") ?? "", Icon = t.Text("icon") ?? "fan-symbolic" };
            foreach (Entry e in t.Entries)
            {
                if (e.Key == "label" || e.Key == "description" || e.Key == "icon") continue;
                int dot = e.Key.IndexOf('.');
                if (dot < 0) throw new FanctlException("Zeile " + e.Line + ": '" + e.Key + "' – erwartet LÜFTER.schlüssel, z. B. cpu.curve.cpu");
                string fan = e.Key.Substring(0, dot), key = e.Key.Substring(dot + 1);
                FanPatch x = p.Patches.Find(delegate(FanPatch y) { return y.Fan == fan; });
                if (x == null) { x = new FanPatch { Fan = fan }; p.Patches.Add(x); }
                if (key.StartsWith("curve.", StringComparison.Ordinal))
                {
                    x.Curves.Add(new Curve { Sensor = key.Substring(6), Pts = Points(t, e.Key, e.Val) });
                    continue;
                }
                if (Array.IndexOf(new[] { "min", "max", "up_rate", "down_rate", "hysteresis" }, key) < 0)
                    throw new FanctlException("Zeile " + e.Line + ": unbekannter Schlüssel '" + key + "' in '" + e.Key + "'");
                double n = t.Num(e.Key).Value;
                if (key == "min") x.Min = Math.Min(Math.Max(n, 0), 100);
                else if (key == "max") x.Max = Math.Min(Math.Max(n, 0), 100);
                else if (key == "up_rate") x.UpRate = n;
                else if (key == "down_rate") x.DownRate = n;
                else x.Hysteresis = n;
            }
            return p;
        }
    }
}
