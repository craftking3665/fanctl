//! Automatik: wählt das Profil nach Uhrzeit oder laufendem Programm.
//!
//! Regeln stehen in /var/lib/fanctl/automation.toml und werden über das Widget bzw.
//! `fanctl rule …` gepflegt (kein sudo nötig). Die erste passende Regel gewinnt;
//! passt keine, gilt das zuletzt von Hand gewählte Profil.
//!
//! Kosten: alle 5 s ein `readdir(/proc)`. Den Namen eines Prozesses liest fanctl nur
//! bei den ersten zwei Sichtungen (fork+exec), danach kommt er aus dem Cache.

use crate::config;
use std::collections::HashMap;
use std::ffi::{c_char, c_int, c_long};
use std::fmt::Write as _;
use std::fs::{self, File};
use std::io::Read;
use std::time::{Duration, Instant};

pub const EVAL_EVERY: Duration = Duration::from_secs(5);
/// Programm-Regel bleibt nach Programmende noch so lange aktiv (Ladebildschirme,
/// Launcher-Neustarts) – verhindert hektisches Hin- und Herschalten.
pub const LINGER: Duration = Duration::from_secs(20);

// ───────────── Ortszeit über libc (std kennt keine Zeitzonen) ─────────────

#[repr(C)]
struct Tm {
    sec: c_int,
    min: c_int,
    hour: c_int,
    mday: c_int,
    mon: c_int,
    year: c_int,
    wday: c_int,
    yday: c_int,
    isdst: c_int,
    gmtoff: c_long,
    zone: *const c_char,
}
extern "C" {
    fn time(t: *mut i64) -> i64;
    fn localtime_r(t: *const i64, out: *mut Tm) -> *mut Tm;
    fn tzset();
}

/// (Minuten seit Mitternacht, Wochentag 0 = Montag … 6 = Sonntag)
pub fn local_now() -> (u16, u8) {
    unsafe {
        let t = time(std::ptr::null_mut());
        let mut tm: Tm = std::mem::zeroed();
        if localtime_r(&t, &mut tm).is_null() {
            return (0, 0);
        }
        ((tm.hour * 60 + tm.min) as u16, ((tm.wday + 6) % 7) as u8)
    }
}

// ───────────── Tage & Zeiten ─────────────

const DAY_EN: [&str; 7] = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];
const DAY_ALIAS: [&[&str]; 7] = [
    &["mon", "mo", "monday", "montag"],
    &["tue", "tu", "di", "tuesday", "dienstag"],
    &["wed", "we", "mi", "wednesday", "mittwoch"],
    &["thu", "th", "do", "thursday", "donnerstag"],
    &["fri", "fr", "friday", "freitag"],
    &["sat", "sa", "saturday", "samstag"],
    &["sun", "su", "so", "sunday", "sonntag"],
];
pub const ALL_DAYS: u8 = 0x7f;

fn day_idx(s: &str) -> Result<u8, String> {
    let s = s.trim();
    DAY_ALIAS
        .iter()
        .position(|a| a.contains(&s))
        .map(|i| i as u8)
        .ok_or_else(|| format!("unknown day '{s}' (mon … sun)"))
}

/// "", "all", "mon-fri", "sat-sun", "mon,wed,fri" (auch deutsch: mo-fr, sa-so)
pub fn parse_days(s: &str) -> Result<u8, String> {
    let s = s.trim().to_lowercase();
    if matches!(s.as_str(), "" | "all" | "daily" | "every day" | "täglich") {
        return Ok(ALL_DAYS);
    }
    let mut m = 0u8;
    for part in s.split(',') {
        match part.split_once('-') {
            Some((a, b)) => {
                let (a, b) = (day_idx(a)?, day_idx(b)?);
                let mut d = a;
                loop {
                    m |= 1 << d;
                    if d == b {
                        break;
                    }
                    d = (d + 1) % 7;
                }
            }
            None => m |= 1 << day_idx(part)?,
        }
    }
    Ok(m)
}

pub fn days_text(m: u8) -> String {
    match m {
        ALL_DAYS => String::new(),
        0x1f => "mon-fri".into(),
        0x60 => "sat-sun".into(),
        _ => (0..7).filter(|d| m & (1 << d) != 0).map(|d| DAY_EN[d]).collect::<Vec<_>>().join(","),
    }
}

pub fn parse_hm(s: &str) -> Result<u16, String> {
    let (h, m) = s.trim().split_once(':').unwrap_or((s.trim(), "0"));
    let bad = || format!("invalid time '{s}' (HH:MM)");
    let h: u16 = h.parse().map_err(|_| bad())?;
    let m: u16 = m.parse().map_err(|_| bad())?;
    if h > 23 || m > 59 {
        return Err(bad());
    }
    Ok(h * 60 + m)
}

pub fn hm(v: u16) -> String {
    format!("{:02}:{:02}", v / 60, v % 60)
}

// ───────────── Regeln ─────────────

#[derive(Clone, Debug, PartialEq)]
pub enum Cond {
    /// Prozessname, `*` als Platzhalter, `@steam` = irgendein Steam-Spiel
    Program(String),
    Time { from: u16, to: u16, days: u8 },
}

#[derive(Clone, Debug)]
pub struct Rule {
    pub cond: Cond,
    pub profile: String,
    seen: Option<Instant>,
}

impl Rule {
    pub fn program(pattern: &str, profile: &str) -> Result<Rule, String> {
        let p = pattern.trim().to_lowercase();
        if p.is_empty() || p.len() > 64 || p.chars().any(|c| c.is_whitespace() || c == '"' || c == '\\') || p == "*" {
            return Err(format!("invalid program name '{pattern}'"));
        }
        Ok(Rule { cond: Cond::Program(p), profile: profile.into(), seen: None })
    }
    pub fn time(from: &str, to: &str, days: &str, profile: &str) -> Result<Rule, String> {
        let (from, to) = (parse_hm(from)?, parse_hm(to)?);
        let days = parse_days(days)?;
        if days == 0 {
            return Err("no days selected".into());
        }
        Ok(Rule { cond: Cond::Time { from, to, days }, profile: profile.into(), seen: None })
    }
    pub fn describe(&self) -> String {
        match &self.cond {
            Cond::Program(p) if p == "@steam" => "any Steam game running".into(),
            Cond::Program(p) => format!("'{p}' running"),
            Cond::Time { from, to, days } => {
                let d = days_text(*days);
                format!("{}–{}{}", hm(*from), hm(*to), if d.is_empty() { String::new() } else { format!(" ({d})") })
            }
        }
    }
}

/// Einfacher Platzhalter-Vergleich (`*`), beide Seiten bereits klein geschrieben.
fn glob(pat: &[u8], s: &[u8]) -> bool {
    let (mut p, mut i, mut star, mut mark) = (0, 0, usize::MAX, 0);
    while i < s.len() {
        if p < pat.len() && pat[p] != b'*' && pat[p] == s[i] {
            p += 1;
            i += 1;
        } else if p < pat.len() && pat[p] == b'*' {
            star = p;
            p += 1;
            mark = i;
        } else if star != usize::MAX {
            p = star + 1;
            mark += 1;
            i = mark;
        } else {
            return false;
        }
    }
    while p < pat.len() && pat[p] == b'*' {
        p += 1;
    }
    p == pat.len()
}

// ───────────── Prozesse ─────────────

struct Proc {
    comm: Box<str>,
    exe: Option<Box<str>>, // Basisname aus argv[0], falls comm abgeschnitten sein kann
    steam: bool,
    gen: u32,
    reads: u8,
}

fn read_small(path: &str, buf: &mut [u8]) -> Option<usize> {
    File::open(path).ok()?.read(buf).ok()
}

fn read_proc(pid: u32, gen: u32, reads: u8) -> Option<Proc> {
    let mut b = [0u8; 80];
    let n = read_small(&format!("/proc/{pid}/comm"), &mut b)?;
    let comm = String::from_utf8_lossy(&b[..n]).trim_end().to_lowercase();
    let (mut exe, mut steam) = (None, false);
    if comm.len() >= 15 || comm == "reaper" {
        let mut c = [0u8; 1024];
        if let Some(n) = read_small(&format!("/proc/{pid}/cmdline"), &mut c) {
            let c = &c[..n];
            let argv0 = c.split(|&x| x == 0).next().unwrap_or_default();
            let base = argv0.rsplit(|&x| x == b'/' || x == b'\\').next().unwrap_or_default();
            if !base.is_empty() {
                exe = Some(String::from_utf8_lossy(base).to_lowercase().into_boxed_str());
            }
            // Steam startet Spiele als: reaper SteamLaunch AppId=… -- …
            steam = comm == "reaper" && c.windows(11).any(|w| w == b"SteamLaunch");
        }
    }
    Some(Proc { comm: comm.into_boxed_str(), exe, steam, gen, reads })
}

// ───────────── Automatik ─────────────

pub struct Auto {
    pub enabled: bool,
    pub rules: Vec<Rule>,
    pub active: Option<usize>,
    pub reason: String,
    pub next: Instant,
    path: String,
    procs: HashMap<u32, Proc>,
    gen: u32,
}

impl Auto {
    pub fn load(state_dir: &str) -> Auto {
        unsafe { tzset() };
        let path = format!("{state_dir}/automation.toml");
        let mut a = Auto {
            enabled: true,
            rules: vec![],
            active: None,
            reason: String::new(),
            next: Instant::now(),
            path,
            procs: HashMap::new(),
            gen: 0,
        };
        match fs::read_to_string(&a.path) {
            Ok(src) => {
                if let Err(e) = a.parse(&src) {
                    eprintln!("Warnung: {}: {e} – Automatik aus", a.path);
                    a.enabled = false;
                    a.rules.clear();
                }
            }
            Err(_) => {
                // Startregeln: Spiele → Gaming, nachts → Leise
                a.rules = vec![
                    Rule::program("@steam", "gaming").expect("gültig"),
                    Rule::time("23:00", "07:00", "", "leise").expect("gültig"),
                ];
                a.save();
            }
        }
        a
    }

    fn parse(&mut self, src: &str) -> Result<(), String> {
        for t in config::parse(src)? {
            let get = |k: &str| -> Option<String> {
                t.entries.iter().find(|e| e.0 == k).and_then(|e| match &e.1 {
                    config::Value::Str(s) => Some(s.clone()),
                    _ => None,
                })
            };
            if t.name.is_empty() {
                if let Some((_, config::Value::Bool(b), _)) = t.entries.iter().find(|e| e.0 == "enabled") {
                    self.enabled = *b;
                }
            } else if t.name.starts_with("rule.") {
                let profile = get("profile").ok_or_else(|| format!("[{}]: profile missing", t.name))?;
                let r = match get("program") {
                    Some(p) => Rule::program(&p, &profile)?,
                    None => Rule::time(
                        &get("from").ok_or_else(|| format!("[{}]: from/program missing", t.name))?,
                        &get("to").ok_or_else(|| format!("[{}]: to missing", t.name))?,
                        &get("days").unwrap_or_default(),
                        &profile,
                    )?,
                };
                self.rules.push(r);
            }
        }
        Ok(())
    }

    pub fn save(&self) {
        let mut s = String::from(
            "# fanctl automation – managed by the panel widget and 'fanctl rule …'.\n\
             # The first matching rule wins; without a match the manually chosen profile applies.\n",
        );
        let _ = writeln!(s, "enabled = {}", self.enabled);
        for (i, r) in self.rules.iter().enumerate() {
            let _ = writeln!(s, "\n[rule.{}]", i + 1);
            match &r.cond {
                Cond::Program(p) => {
                    let _ = writeln!(s, "program = \"{p}\"");
                }
                Cond::Time { from, to, days } => {
                    let _ = writeln!(s, "from = \"{}\"\nto = \"{}\"", hm(*from), hm(*to));
                    let d = days_text(*days);
                    if !d.is_empty() {
                        let _ = writeln!(s, "days = \"{d}\"");
                    }
                }
            }
            let _ = writeln!(s, "profile = \"{}\"", r.profile);
        }
        if let Some(dir) = std::path::Path::new(&self.path).parent() {
            let _ = fs::create_dir_all(dir);
        }
        if let Err(e) = fs::write(&self.path, s) {
            eprintln!("Warnung: Automatik nicht gespeichert ({}): {e}", self.path);
        }
    }

    fn scan(&mut self) {
        let Ok(rd) = fs::read_dir("/proc") else { return };
        self.gen = self.gen.wrapping_add(1);
        let g = self.gen;
        for e in rd.flatten() {
            let Some(pid) = e.file_name().to_str().and_then(|s| s.parse::<u32>().ok()) else { continue };
            match self.procs.get_mut(&pid) {
                // Zweimal gelesen (vor/nach exec) → Name steht fest
                Some(p) if p.reads >= 2 => p.gen = g,
                other => {
                    let reads = other.map(|p| p.reads + 1).unwrap_or(1);
                    if let Some(p) = read_proc(pid, g, reads) {
                        self.procs.insert(pid, p);
                    }
                }
            }
        }
        self.procs.retain(|_, p| p.gen == g);
    }

    fn find(&self, pat: &str) -> Option<String> {
        if pat == "@steam" {
            return self.procs.values().any(|p| p.steam).then(|| "Steam game".into());
        }
        let pb = pat.as_bytes();
        self.procs.values().find_map(|p| {
            if glob(pb, p.comm.as_bytes()) {
                Some(p.comm.to_string())
            } else {
                p.exe.as_deref().filter(|e| glob(pb, e.as_bytes())).map(str::to_string)
            }
        })
    }

    /// Regeln auswerten; setzt `active`/`reason`.
    pub fn eval(&mut self, now: Instant, known: impl Fn(&str) -> bool) {
        self.next = now + EVAL_EVERY;
        self.active = None;
        self.reason.clear();
        if !self.enabled {
            return;
        }
        if self.rules.iter().any(|r| matches!(r.cond, Cond::Program(_))) {
            self.scan();
        } else if !self.procs.is_empty() {
            self.procs = HashMap::new();
        }
        let (mins, wday) = local_now();
        for i in 0..self.rules.len() {
            if !known(&self.rules[i].profile) {
                continue;
            }
            let hit = match self.rules[i].cond.clone() {
                Cond::Program(p) => match self.find(&p) {
                    Some(name) => {
                        self.rules[i].seen = Some(now);
                        Some(format!("{name} running"))
                    }
                    None => match self.rules[i].seen {
                        Some(t) if now.duration_since(t) < LINGER => Some(format!("{p} just closed")),
                        _ => None,
                    },
                },
                Cond::Time { from, to, days } => {
                    let inside = if from == to {
                        true
                    } else if from < to {
                        mins >= from && mins < to
                    } else {
                        mins >= from || mins < to
                    };
                    (inside && days & (1 << wday) != 0).then(|| format!("{}–{}", hm(from), hm(to)))
                }
            };
            if let Some(r) = hit {
                self.active = Some(i);
                self.reason = r;
                return;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn days_and_times() {
        assert_eq!(parse_days("").unwrap(), ALL_DAYS);
        assert_eq!(parse_days("mon-fri").unwrap(), 0x1f);
        assert_eq!(parse_days("mo-fr").unwrap(), 0x1f);
        assert_eq!(parse_days("sa-so").unwrap(), 0x60);
        assert_eq!(parse_days("fri-mon").unwrap(), 0b111_0001);
        assert_eq!(days_text(parse_days("sat,sun").unwrap()), "sat-sun");
        assert!(parse_days("xyz").is_err());
        assert_eq!(parse_hm("7:30").unwrap(), 450);
        assert_eq!(parse_hm("23").unwrap(), 1380);
        assert!(parse_hm("24:00").is_err());
    }

    #[test]
    fn globbing() {
        assert!(glob(b"cs2", b"cs2"));
        assert!(!glob(b"cs2", b"cs2x"));
        assert!(glob(b"*.exe", b"cyberpunk2077.exe"));
        assert!(glob(b"blender*", b"blender-4.2"));
        assert!(glob(b"*craft*", b"minecraft-launcher"));
        assert!(!glob(b"*.exe", b"steamwebhelper"));
    }

    #[test]
    fn roundtrip() {
        let dir = std::env::temp_dir().join(format!("fanctl-test-{}", std::process::id()));
        let d = dir.to_string_lossy().into_owned();
        let mut a = Auto::load(&d);
        assert_eq!(a.rules.len(), 2);
        a.rules.push(Rule::time("08:00", "12:30", "mon-fri", "standard").unwrap());
        a.enabled = false;
        a.save();
        let b = Auto::load(&d);
        assert!(!b.enabled);
        assert_eq!(b.rules.len(), 3);
        assert_eq!(b.rules[2].cond, Cond::Time { from: 480, to: 750, days: 0x1f });
        let _ = fs::remove_dir_all(dir);
    }
}
