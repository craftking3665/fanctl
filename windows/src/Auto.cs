// Automation: picks the profile by time of day or running program.
// Port of src/auto.rs of craftking3665/fanctl (MIT).
//
// Rules live in C:\ProgramData\fanctl\automation.toml and are managed through the
// widget or `fanctl rule …`. The first matching rule wins; if none matches, the profile
// last picked by hand applies.
//
// Windows: program names come from a process snapshot (no handle to any other process is
// opened, so anti-cheat software has nothing to object to). A Steam game is recognised by
// the app id that Steam itself keeps in the registry.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Fanctl
{
    public sealed class Rule
    {
        public string Program; // null = time rule
        public int From, To;   // minutes since midnight
        public int Days;       // bit 0 = Monday … bit 6 = Sunday
        public string Profile;
        public double Seen = double.NaN;

        public static Rule NewProgram(string pattern, string profile)
        {
            string p = pattern.Trim().ToLowerInvariant();
            bool bad = p.Length == 0 || p.Length > 64;
            foreach (char c in p) if (char.IsWhiteSpace(c) || c == '"' || c == '\\') bad = true;
            // On Linux '*.exe' means "a Windows game under Wine"; here it would match everything.
            if (p.Trim('*').Length == 0 || p.Trim('*') == ".exe") bad = true;
            if (bad) throw new FanctlException("ungültiger Programmname '" + pattern + "'");
            return new Rule { Program = p, Profile = profile };
        }

        public static Rule NewTime(string from, string to, string days, string profile)
        {
            return new Rule { From = Auto.ParseHm(from), To = Auto.ParseHm(to), Days = Auto.ParseDays(days), Profile = profile };
        }

        public string Describe()
        {
            if (Program == "@steam") return "ein Steam-Spiel läuft";
            if (Program != null) return "'" + Program + "' läuft";
            string d = Auto.DaysText(Days).Replace("mon", "mo").Replace("tue", "di").Replace("wed", "mi").Replace("thu", "do").Replace("fri", "fr").Replace("sat", "sa").Replace("sun", "so");
            return Auto.Hm(From) + "–" + Auto.Hm(To) + (d.Length == 0 ? "" : " (" + d + ")");
        }
    }

    public sealed class Auto
    {
        public const double EvalEvery = 5;
        /// A program rule stays active this long after the program exits (loading screens,
        /// launcher restarts), which prevents flip-flopping.
        public const double Linger = 20;
        public const int AllDays = 0x7f;

        static readonly string[] DayEn = { "mon", "tue", "wed", "thu", "fri", "sat", "sun" };
        static readonly string[][] DayAlias =
        {
            new[] { "mon", "mo", "monday", "montag" },
            new[] { "tue", "tu", "di", "tuesday", "dienstag" },
            new[] { "wed", "we", "mi", "wednesday", "mittwoch" },
            new[] { "thu", "th", "do", "thursday", "donnerstag" },
            new[] { "fri", "fr", "friday", "freitag" },
            new[] { "sat", "sa", "saturday", "samstag" },
            new[] { "sun", "su", "so", "sunday", "sonntag" },
        };

        static int DayIdx(string s)
        {
            s = s.Trim();
            int i = Array.FindIndex(DayAlias, delegate(string[] a) { return Array.IndexOf(a, s) >= 0; });
            if (i < 0) throw new FanctlException("unbekannter Tag '" + s + "' (mo … so)");
            return i;
        }

        /// "", "all", "mon-fri", "sat-sun", "mon,wed,fri" (German too: mo-fr, sa-so)
        public static int ParseDays(string s)
        {
            s = (s ?? "").Trim().ToLowerInvariant();
            if (s == "" || s == "all" || s == "alle" || s == "daily" || s == "every day" || s == "täglich") return AllDays;
            int m = 0;
            foreach (string part in s.Split(','))
            {
                int dash = part.IndexOf('-');
                if (dash < 0) { m |= 1 << DayIdx(part); continue; }
                int d = DayIdx(part.Substring(0, dash)), b = DayIdx(part.Substring(dash + 1));
                for (; ; d = (d + 1) % 7) { m |= 1 << d; if (d == b) break; }
            }
            return m;
        }

        public static string DaysText(int m)
        {
            if (m == AllDays) return "";
            if (m == 0x1f) return "mon-fri";
            if (m == 0x60) return "sat-sun";
            List<string> l = new List<string>();
            for (int d = 0; d < 7; d++) if ((m & (1 << d)) != 0) l.Add(DayEn[d]);
            return string.Join(",", l);
        }

        public static int ParseHm(string s)
        {
            string[] p = s.Trim().Split(':');
            int h, m = 0;
            if (p.Length > 2 || !Digits(p[0], out h) || (p.Length == 2 && !Digits(p[1], out m)) || h > 23 || m > 59)
                throw new FanctlException("ungültige Uhrzeit '" + s + "' (HH:MM)");
            return h * 60 + m;
        }
        static bool Digits(string s, out int v)
        {
            return int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out v);
        }
        public static string Hm(int v) { return (v / 60).ToString("00") + ":" + (v % 60).ToString("00"); }

        /// Simple wildcard match (`*`), both sides already lower-case.
        public static bool Glob(string pat, string s)
        {
            int p = 0, i = 0, star = -1, mark = 0;
            while (i < s.Length)
            {
                if (p < pat.Length && pat[p] != '*' && pat[p] == s[i]) { p++; i++; }
                else if (p < pat.Length && pat[p] == '*') { star = p; p++; mark = i; }
                else if (star >= 0) { p = star + 1; mark++; i = mark; }
                else return false;
            }
            while (p < pat.Length && pat[p] == '*') p++;
            return p == pat.Length;
        }

        /// `cs2` matches cs2.exe as well, so rules can be written the same way as on Linux.
        public static bool Matches(string pat, string exe)
        {
            return Glob(pat, exe) || (exe.EndsWith(".exe", StringComparison.Ordinal) && Glob(pat, exe.Substring(0, exe.Length - 4)));
        }

        // ───────────── Processes ─────────────

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ProcessEntry
        {
            public int Size, Usage, Pid;
            public IntPtr HeapId;
            public int ModuleId, Threads, Parent, Prio, Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe;
        }
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr h, ref ProcessEntry e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr h, ref ProcessEntry e);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        public static HashSet<string> Processes()
        {
            HashSet<string> names = new HashSet<string>();
            IntPtr h = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
            if (h == new IntPtr(-1)) return names;
            try
            {
                ProcessEntry e = new ProcessEntry();
                e.Size = Marshal.SizeOf(typeof(ProcessEntry));
                for (bool ok = Process32FirstW(h, ref e); ok; ok = Process32NextW(h, ref e)) names.Add(e.Exe.ToLowerInvariant());
            }
            finally { CloseHandle(h); }
            return names;
        }

        /// Steam writes the id of the running game to HKCU of the user it runs for. The service
        /// runs as SYSTEM, so look at every signed-in user.
        static bool SteamGame(HashSet<string> procs)
        {
            if (!procs.Contains("steam.exe")) return false; // stale value after a crash
            foreach (string sid in Registry.Users.GetSubKeyNames())
            {
                if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.EndsWith("_Classes", StringComparison.Ordinal)) continue;
                try
                {
                    using (RegistryKey k = Registry.Users.OpenSubKey(sid + @"\Software\Valve\Steam"))
                    {
                        object v = k == null ? null : k.GetValue("RunningAppID");
                        if (v is int && (int)v != 0) return true;
                    }
                }
                catch (Exception e)
                {
                    if (!(e is System.Security.SecurityException || e is UnauthorizedAccessException || e is IOException)) throw;
                }
            }
            return false;
        }

        // ───────────── Automation ─────────────

        public bool Enabled = true;
        public List<Rule> Rules = new List<Rule>();
        public int Active = -1;
        public string Reason = "";
        public double Next;
        readonly string path;

        /// For tests
        public Func<HashSet<string>> ProcSource = Processes;
        public Func<DateTime> Clock = delegate { return DateTime.Now; };

        public Auto(string stateDir)
        {
            path = Path.Combine(stateDir, "automation.toml");
            if (File.Exists(path))
            {
                try { Parse(File.ReadAllText(path, Encoding.UTF8)); }
                catch (Exception e)
                {
                    if (!(e is FanctlException || e is IOException || e is UnauthorizedAccessException)) throw;
                    Log.Line("Warnung: " + path + ": " + e.Message + " – Automatik aus");
                    Enabled = false;
                    Rules.Clear();
                }
            }
            else
            {
                // Starter rules: games → Gaming, night → Quiet
                Rules.Add(Rule.NewProgram("@steam", "gaming"));
                Rules.Add(Rule.NewTime("23:00", "07:00", "", "quiet"));
                Save();
            }
        }

        void Parse(string src)
        {
            foreach (Table t in Toml.Parse(src))
            {
                if (t.Name.Length == 0)
                {
                    Value v = t.Get("enabled");
                    if (v != null && v.Kind == Kind.Bool) Enabled = v.Bool;
                }
                else if (t.Name.StartsWith("rule.", StringComparison.Ordinal))
                {
                    string prof = t.Text("profile"), prog = t.Text("program"), from = t.Text("from"), to = t.Text("to");
                    if (prof == null) throw new FanctlException("[" + t.Name + "]: profile fehlt");
                    prof = Config.LegacyId(prof);
                    if (prog != null) { Rules.Add(Rule.NewProgram(prog, prof)); continue; }
                    if (from == null || to == null) throw new FanctlException("[" + t.Name + "]: program oder from/to fehlt");
                    Rules.Add(Rule.NewTime(from, to, t.Text("days"), prof));
                }
            }
        }

        public void Save()
        {
            StringBuilder s = new StringBuilder();
            s.Append("# fanctl-Automatik – wird vom Lüfter-Fenster und von 'fanctl rule …' verwaltet.\n");
            s.Append("# Die erste passende Regel gewinnt; passt keine, gilt das von Hand gewählte Profil.\n");
            s.Append("enabled = " + (Enabled ? "true" : "false") + "\n");
            for (int i = 0; i < Rules.Count; i++)
            {
                Rule r = Rules[i];
                s.Append("\n[rule." + (i + 1) + "]\n");
                if (r.Program != null) s.Append("program = \"" + r.Program + "\"\n");
                else
                {
                    s.Append("from = \"" + Hm(r.From) + "\"\nto = \"" + Hm(r.To) + "\"\n");
                    string d = DaysText(r.Days);
                    if (d.Length > 0) s.Append("days = \"" + d + "\"\n");
                }
                s.Append("profile = \"" + r.Profile + "\"\n");
            }
            try { Files.WriteAtomic(path, s.ToString()); }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                Log.Line("Warnung: Automatik nicht gespeichert (" + path + "): " + e.Message);
            }
        }

        static string Find(string pat, HashSet<string> procs)
        {
            if (pat == "@steam") return SteamGame(procs) ? "Steam-Spiel" : null;
            foreach (string p in procs) if (Matches(pat, p)) return p;
            return null;
        }

        /// Evaluate the rules; sets Active/Reason.
        public void Eval(double now, Predicate<string> known)
        {
            Next = now + EvalEvery;
            Active = -1;
            Reason = "";
            if (!Enabled) return;
            HashSet<string> procs = Rules.Exists(delegate(Rule r) { return r.Program != null; }) ? ProcSource() : null;
            DateTime t = Clock();
            int mins = t.Hour * 60 + t.Minute, wday = ((int)t.DayOfWeek + 6) % 7;
            for (int i = 0; i < Rules.Count; i++)
            {
                Rule r = Rules[i];
                if (!known(r.Profile)) continue;
                string hit = null;
                if (r.Program != null)
                {
                    string name = Find(r.Program, procs);
                    if (name != null) { r.Seen = now; hit = name + " läuft"; }
                    else if (now - r.Seen < Linger) hit = (r.Program == "@steam" ? "Steam-Spiel" : r.Program) + " gerade beendet";
                }
                else
                {
                    bool inside = r.From == r.To || (r.From < r.To ? mins >= r.From && mins < r.To : mins >= r.From || mins < r.To);
                    if (inside && (r.Days & (1 << wday)) != 0) hit = Hm(r.From) + "–" + Hm(r.To);
                }
                if (hit != null) { Active = i; Reason = hit; return; }
            }
        }
    }
}
