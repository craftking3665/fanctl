//! Control daemon.
//!
//! Per tick:
//!   1. Read sensors, smooth temperatures with an EMA (the CPU package jumps a lot).
//!   2. Evaluate every curve of every fan with hysteresis; the maximum wins.
//!   3. Overrides: manual < boost < critical (critical always wins).
//!   4. Rate limiting: fast up, slow down (no howling/pumping).
//!   5. Write only when the PWM value changes; re-check every `reassert_s`
//!      (e.g. after suspend, when the BIOS takes control back).
//!
//! Failsafe: sensor error → affected fan 100 %. Exit/panic → Drop hands all fans
//! back to BIOS/driver. SIGKILL → `fanctl restore` (ExecStopPost) reads
//! /run/fanctl.state and restores the original state.

use crate::config::{Config, FanCfg, FanSrc, ProfileCfg, SensorCfg, SensorSrc};
use crate::hwmon::{self, Attr};
use crate::nvml::{Device, Nvml};
use crate::auto::{self, Auto, Cond, Rule};
use crate::{ipc, sig};
use std::collections::HashMap;
use std::fmt::Write as _;
use std::fs;
use std::io::ErrorKind;
use std::os::unix::net::UnixDatagram;
use std::time::{Duration, Instant};

pub const STATE_FILE: &str = "/run/fanctl.state";

extern "C" {
    fn geteuid() -> u32;
}
pub fn is_root() -> bool {
    unsafe { geteuid() == 0 }
}

/// Loads NVML only once a source needs it.
struct NvSlot(Option<Result<&'static Nvml, String>>);
impl NvSlot {
    fn get(&mut self) -> Result<&'static Nvml, String> {
        self.0.get_or_insert_with(Nvml::load).clone()
    }
}

// ───────────────────────────── Sensors ──────────────────────────────

enum SensorIo {
    Hwmon(Attr),
    Nvml(&'static Nvml, Device),
}

impl SensorIo {
    #[inline]
    fn read(&self) -> Result<f64, String> {
        match self {
            SensorIo::Hwmon(a) => a.read().map(|v| v as f64 / 1000.0).map_err(|e| e.to_string()),
            SensorIo::Nvml(n, d) => n.temp(*d).map(f64::from),
        }
    }
}

struct Sensor {
    cfg: SensorCfg,
    io: Option<SensorIo>, // None = not found at startup → ignore its curves
    value: Option<f64>,   // smoothed
    raw: Option<f64>,
    failing: bool,
    due: Instant, // next read time (poll_ms)
}

fn open_sensor(c: &SensorCfg, nv: &mut NvSlot) -> Result<SensorIo, String> {
    match &c.src {
        SensorSrc::Hwmon { chip, label, input } => {
            let dir = hwmon::find_chip(chip)?;
            let p = hwmon::find_temp(&dir, label.as_deref(), *input)?;
            Ok(SensorIo::Hwmon(Attr::open(&p, false).map_err(|e| format!("{}: {e}", p.display()))?))
        }
        SensorSrc::Nvml { gpu } => {
            let n = nv.get()?;
            Ok(SensorIo::Nvml(n, n.device(*gpu)?))
        }
    }
}

// ───────────────────────────── Outputs ──────────────────────────────

enum Output {
    Hwmon {
        path: String,
        pwm: Attr,
        enable: Option<Attr>,
        tach: Option<Attr>,
        orig_enable: Option<i64>,
        orig_pwm: i64,
        last: Option<i64>,
    },
    Nvml {
        nv: &'static Nvml,
        dev: Device,
        gpu: u32,
        fans: Vec<u32>,
        min: u32,
        max: u32,
        last: Option<u32>,
        /// cached actual speed (an NVML query costs ~2.5 ms CPU)
        fb: std::cell::Cell<Option<(Instant, i64)>>,
    },
    /// Dry run only: fan not found, the curve is still computed.
    Virtual,
}

type Saved = HashMap<String, (Option<i64>, i64)>;

fn open_output(c: &FanCfg, nv: &mut NvSlot, dry: bool, saved: &Saved) -> Result<Output, String> {
    let io = |p: &std::path::Path, e: std::io::Error| format!("{}: {e}", p.display());
    match &c.src {
        FanSrc::Hwmon { chip, pwm, tach } => {
            let dir = hwmon::find_chip(chip)?;
            let pp = dir.join(format!("pwm{pwm}"));
            let pwm_a = Attr::open(&pp, !dry).map_err(|e| io(&pp, e))?;
            let ep = dir.join(format!("pwm{pwm}_enable"));
            let enable = if ep.exists() { Some(Attr::open(&ep, !dry).map_err(|e| io(&ep, e))?) } else { None };
            let tach_a = Attr::open(dir.join(format!("fan{tach}_input")), false).ok();
            let path = pp.to_string_lossy().into_owned();
            // After a crash in the same boot: take the real original values from the state file.
            let (orig_enable, orig_pwm) = match saved.get(&path) {
                Some(s) => *s,
                None => (
                    match &enable {
                        Some(e) => Some(e.read().map_err(|er| io(&ep, er))?),
                        None => None,
                    },
                    pwm_a.read().map_err(|e| io(&pp, e))?,
                ),
            };
            if !dry {
                if let Some(e) = &enable {
                    e.write(1).map_err(|er| format!("{}: cannot set manual mode: {er}", ep.display()))?;
                }
            }
            Ok(Output::Hwmon { path, pwm: pwm_a, enable, tach: tach_a, orig_enable, orig_pwm, last: None })
        }
        FanSrc::Nvml { gpu, fan } => {
            let n = nv.get()?;
            let dev = n.device(*gpu)?;
            let count = n.num_fans(dev)?;
            let fans: Vec<u32> = match fan {
                Some(f) if *f < count => vec![*f],
                Some(f) => return Err(format!("GPU {gpu} only has {count} fans (fan = {f})")),
                None => (0..count).collect(),
            };
            if fans.is_empty() {
                return Err(format!("GPU {gpu} reports no controllable fans"));
            }
            let (min, max) = n.min_max(dev).unwrap_or((0, 100));
            Ok(Output::Nvml { nv: n, dev, gpu: *gpu, fans, min, max, last: None, fb: std::cell::Cell::new(None) })
        }
    }
}

impl Output {
    #[inline]
    fn apply(&mut self, pct: f64, dry: bool, force: bool) -> Result<(), String> {
        match self {
            Output::Hwmon { pwm, enable, last, .. } => {
                let v = (pct.clamp(0.0, 100.0) * 2.55).round() as i64;
                if dry {
                    *last = Some(v);
                    return Ok(());
                }
                // Every access to the NCT6687D goes through the slow EC (~1.7 ms CPU).
                // So: re-check read-only, write only on an audible change.
                let mut rewrite = false;
                if force {
                    if let Some(e) = enable {
                        if e.read().ok() != Some(1) {
                            eprintln!("{}: BIOS took over – setting manual mode again", e.path.display());
                            e.write(1).map_err(|er| er.to_string())?;
                            rewrite = true;
                        }
                    }
                    // driver cache is fresh now → this read is free
                    if let (Ok(cur), Some(l)) = (pwm.read(), *last) {
                        if (cur - l).abs() > 8 {
                            rewrite = true;
                        }
                    }
                }
                let changed = match *last {
                    None => true,
                    Some(l) => (v - l).abs() >= 3 || (v != l && (v == 0 || v == 255)),
                };
                if rewrite || changed {
                    pwm.write(v).map_err(|e| format!("{}: {e}", pwm.path.display()))?;
                    *last = Some(v);
                }
            }
            Output::Nvml { nv, dev, fans, min, max, last, .. } => {
                let v = (pct.round() as u32).clamp(*min, *max);
                if dry {
                    *last = Some(v);
                    return Ok(());
                }
                let changed = match *last {
                    None => true,
                    Some(l) => v.abs_diff(l) >= 2 || (v != l && (v == *min || v == *max)),
                };
                if force || changed {
                    for f in fans.iter() {
                        nv.set_fan(*dev, *f, v)?;
                    }
                    *last = Some(v);
                }
            }
            Output::Virtual => {}
        }
        Ok(())
    }

    /// Actual value for display: RPM (mainboard) or reported % (GPU).
    fn feedback(&self) -> Option<(i64, &'static str)> {
        match self {
            Output::Hwmon { tach: Some(t), .. } => t.read().ok().map(|r| (r, "RPM")),
            Output::Nvml { nv, dev, fans, fb, .. } => {
                let now = Instant::now();
                if let Some((t, v)) = fb.get() {
                    if now.duration_since(t) < Duration::from_secs(5) {
                        return Some((v, "%"));
                    }
                }
                let v = nv.fan_speed(*dev, fans[0]).ok()? as i64;
                fb.set(Some((now, v)));
                Some((v, "%"))
            }
            _ => None,
        }
    }

    fn restore(&mut self) -> Result<(), String> {
        match self {
            Output::Hwmon { pwm, enable, orig_enable, orig_pwm, .. } => {
                let _ = pwm.write(*orig_pwm);
                if let (Some(e), Some(o)) = (enable, orig_enable) {
                    if let Err(er) = e.write(*o) {
                        let _ = pwm.write(255);
                        return Err(format!("pwm_enable={o}: {er} → fan left at 100 %"));
                    }
                }
            }
            Output::Nvml { nv, dev, fans, .. } => {
                for f in fans.iter() {
                    nv.set_default(*dev, *f)?;
                }
            }
            Output::Virtual => {}
        }
        Ok(())
    }
}

// ───────────────────────────── Controller ──────────────────────────────

#[derive(Clone, Copy, PartialEq)]
enum Why {
    Curve(usize),
    Min,
    Manual,
    Boost,
    Critical(usize),
    SensorFail(usize),
}

struct Curve {
    sensor: usize,
    pts: Vec<(f64, f64)>,
    eff: Option<f64>, // temperature after hysteresis
}

#[inline]
fn eval(pts: &[(f64, f64)], t: f64) -> f64 {
    if t <= pts[0].0 {
        return pts[0].1;
    }
    for w in pts.windows(2) {
        let (a, b) = (w[0], w[1]);
        if t <= b.0 {
            return a.1 + (b.1 - a.1) * (t - a.0) / (b.0 - a.0);
        }
    }
    pts[pts.len() - 1].1
}

struct Fan {
    base: FanCfg, // base settings (calibrated)
    cfg: FanCfg,  // active = base settings + profile
    out: Output,
    curves: Vec<Curve>,
    pct: f64,
    target: f64,
    why: Why,
    ovr: Option<(f64, Option<Instant>)>,
    err: bool,
    first: bool,
}

pub struct Ctl {
    sensors: Vec<Sensor>,
    fans: Vec<Fan>,
    dry: bool,
    boost: Option<Option<Instant>>,
    critical: Option<usize>,
    last: Instant,
    last_reassert: Instant,
    reassert: Duration,
    reassert_n: u32,
    restored: bool,
    profiles: Vec<ProfileCfg>,
    profile: usize, // active
    manual: usize,  // picked by hand (applies when no automation rule matches)
    state_dir: String,
    auto: Auto,
}

fn make_curves(f: &FanCfg, sensors: &[Sensor]) -> Vec<Curve> {
    f.curves
        .iter()
        .filter_map(|(s, pts)| {
            let i = sensors.iter().position(|x| &x.cfg.name == s)?;
            sensors[i].io.as_ref()?;
            Some(Curve { sensor: i, pts: pts.clone(), eff: None })
        })
        .collect()
}

/// Minimal JSON string escaping
fn js(s: &str) -> String {
    let mut o = String::with_capacity(s.len() + 2);
    o.push('"');
    for c in s.chars() {
        match c {
            '"' => o.push_str("\\\""),
            '\\' => o.push_str("\\\\"),
            '\n' => o.push_str("\\n"),
            c if (c as u32) < 0x20 => {
                let _ = write!(o, "\\u{:04x}", c as u32);
            }
            c => o.push(c),
        }
    }
    o.push('"');
    o
}

fn read_saved() -> Saved {
    let mut m = HashMap::new();
    if let Ok(s) = fs::read_to_string(STATE_FILE) {
        for l in s.lines() {
            if let ["hwmon", path, en, pwm] = l.split('\t').collect::<Vec<_>>().as_slice() {
                if let Ok(p) = pwm.parse() {
                    m.insert(path.to_string(), (en.parse().ok(), p));
                }
            }
        }
    }
    m
}

impl Ctl {
    pub fn build(cfg: &Config, dry: bool) -> Result<Ctl, String> {
        let mut nv = NvSlot(None);
        let mut sensors = Vec::new();
        for s in &cfg.sensors {
            let io = match open_sensor(s, &mut nv) {
                Ok(io) => Some(io),
                Err(e) => {
                    eprintln!("Warning: sensor '{}' not available ({e}) – its curves are ignored", s.name);
                    None
                }
            };
            sensors.push(Sensor { cfg: s.clone(), io, value: None, raw: None, failing: false, due: Instant::now() });
        }

        let saved = if dry { Saved::new() } else { read_saved() };
        let mut fans = Vec::new();
        for f in &cfg.fans {
            let out = match open_output(f, &mut nv, dry, &saved) {
                Ok(o) => o,
                Err(e) if dry => {
                    eprintln!("Note: fan '{}' not found ({e}) – simulated in the dry run", f.name);
                    Output::Virtual
                }
                Err(e) => {
                    eprintln!("Warning: fan '{}' is NOT controlled (stays with the BIOS): {e}", f.name);
                    continue;
                }
            };
            let curves = make_curves(f, &sensors);
            let mut fc = f.clone();
            if let Output::Nvml { min, .. } = &out {
                // take the card's hardware minimum (RTX 2060: 41 %); no kick-start needed.
                fc.min = fc.min.max(f64::from(*min));
                fc.max = fc.max.max(fc.min);
                fc.start = fc.min;
            }
            if curves.is_empty() {
                eprintln!("Warning: fan '{}' has no usable sensors – runs fixed at max = {} %", f.name, f.max);
            }
            fans.push(Fan {
                base: fc.clone(),
                cfg: fc,
                out,
                curves,
                pct: 0.0,
                target: 0.0,
                why: Why::Min,
                ovr: None,
                err: false,
                first: true,
            });
        }
        if fans.is_empty() {
            return Err("not a single fan is controllable – see the warnings above / 'fanctl detect'".into());
        }

        let now = Instant::now();
        let mut ctl = Ctl {
            profiles: cfg.profiles.clone(),
            profile: 0,
            manual: 0,
            state_dir: cfg.state_dir.clone(),
            auto: Auto::load(&cfg.state_dir),
            sensors,
            fans,
            dry,
            boost: None,
            critical: None,
            last: now,
            last_reassert: now,
            reassert: cfg.reassert,
            reassert_n: 0,
            restored: false,
        };
        if !dry {
            ctl.write_state();
        }
        // restore the last chosen profile
        if let Some(id) = hwmon::read_str(std::path::Path::new(&ctl.profile_file())) {
            match ctl.profiles.iter().position(|p| p.id == crate::config::legacy_id(&id)) {
                Some(i) => {
                    ctl.manual = i;
                    ctl.set_profile(i, false);
                }
                None => eprintln!("Saved profile '{id}' no longer exists – using the default"),
            }
        }
        Ok(ctl)
    }

    fn profile_file(&self) -> String {
        format!("{}/profile", self.state_dir)
    }

    fn set_profile(&mut self, i: usize, persist: bool) {
        self.profile = i;
        let p = &self.profiles[i];
        for f in &mut self.fans {
            f.cfg = match p.patches.iter().find(|x| x.0 == f.base.name) {
                Some((_, patch)) => f.base.patched(patch),
                None => f.base.clone(),
            };
            f.curves = make_curves(&f.cfg, &self.sensors);
        }
        eprintln!("Profile: {} ({})", p.label, p.id);
        if persist && !self.dry {
            let _ = fs::create_dir_all(&self.state_dir);
            if let Err(e) = fs::write(self.profile_file(), format!("{}\n", p.id)) {
                eprintln!("Warning: profile not saved: {e}");
            }
        }
    }

    /// Machine-readable state for the panel widget.
    pub fn json(&self, with_feedback: bool) -> String {
        let now = Instant::now();
        let mut s = String::from("{");
        let mode = if self.critical.is_some() {
            "critical"
        } else if self.boost.is_some() {
            "boost"
        } else if self.fans.iter().any(|f| f.ovr.is_some()) {
            "manual"
        } else {
            "auto"
        };
        let boost_left = match self.boost {
            Some(Some(u)) => u.saturating_duration_since(now).as_secs() as i64,
            Some(None) => -1,
            None => 0,
        };
        let _ = write!(
            s,
            "\"profile\":{},\"mode\":\"{mode}\",\"boost_left\":{boost_left},\"dry\":{},\"profiles\":[",
            js(&self.profiles[self.profile].id),
            self.dry
        );
        for (i, p) in self.profiles.iter().enumerate() {
            let _ = write!(
                s,
                "{}{{\"id\":{},\"label\":{},\"desc\":{},\"icon\":{}}}",
                if i > 0 { "," } else { "" },
                js(&p.id),
                js(&p.label),
                js(&p.desc),
                js(&p.icon)
            );
        }
        s.push_str("],\"sensors\":[");
        for (i, x) in self.sensors.iter().filter(|x| x.io.is_some()).enumerate() {
            let t = x.value.map(|v| format!("{v:.1}")).unwrap_or_else(|| "null".into());
            let _ = write!(
                s,
                "{}{{\"name\":{},\"temp\":{t},\"crit\":{}}}",
                if i > 0 { "," } else { "" },
                js(&x.cfg.name),
                x.cfg.critical
            );
        }
        s.push_str("],\"fans\":[");
        for (i, f) in self.fans.iter().enumerate() {
            let (fb, unit) = match if with_feedback { f.out.feedback() } else { None } {
                Some((v, u)) => (v.to_string(), u),
                None => ("null".into(), ""),
            };
            let _ = write!(
                s,
                "{}{{\"name\":{},\"pct\":{:.0},\"target\":{:.0},\"feedback\":{fb},\"unit\":{},\"manual\":{}}}",
                if i > 0 { "," } else { "" },
                js(&f.cfg.name),
                f.pct,
                f.target,
                js(unit),
                f.ovr.is_some()
            );
        }
        let _ = write!(
            s,
            "],\"automation\":{},\"manual_profile\":{},\"auto_rule\":{},\"auto_reason\":{},\"rules\":[",
            self.auto.enabled,
            js(&self.profiles[self.manual].id),
            self.auto.active.map(|i| i as i64).unwrap_or(-1),
            js(&self.auto.reason)
        );
        for (i, r) in self.auto.rules.iter().enumerate() {
            let (kind, pat, from, to, days) = match &r.cond {
                Cond::Program(p) => ("program", p.as_str(), String::new(), String::new(), String::new()),
                Cond::Time { from, to, days } => ("time", "", auto::hm(*from), auto::hm(*to), auto::days_text(*days)),
            };
            let _ = write!(
                s,
                "{}{{\"kind\":\"{kind}\",\"pattern\":{},\"from\":\"{from}\",\"to\":\"{to}\",\"days\":\"{days}\",\"profile\":{},\"text\":{}}}",
                if i > 0 { "," } else { "" },
                js(pat),
                js(&r.profile),
                js(&r.describe())
            );
        }
        s.push_str("]}\n");
        s
    }

    fn write_state(&self) {
        let mut s = String::new();
        for f in &self.fans {
            match &f.out {
                Output::Hwmon { path, orig_enable, orig_pwm, .. } => {
                    let en = orig_enable.map(|e| e.to_string()).unwrap_or_else(|| "-".into());
                    let _ = writeln!(s, "hwmon\t{path}\t{en}\t{orig_pwm}");
                }
                Output::Nvml { gpu, fans, .. } => {
                    for fan in fans {
                        let _ = writeln!(s, "nvml\t{gpu}\t{fan}");
                    }
                }
                Output::Virtual => {}
            }
        }
        if let Err(e) = fs::write(STATE_FILE, s) {
            eprintln!("Warning: {STATE_FILE}: {e}");
        }
    }

    /// Evaluate the automation rules and switch profile if needed.
    fn run_auto(&mut self, now: Instant) {
        let profiles = &self.profiles;
        let before = self.auto.active;
        self.auto.eval(now, |id| profiles.iter().any(|p| p.id == id));
        let want = match self.auto.active {
            Some(r) => {
                let id = &self.auto.rules[r].profile;
                self.profiles.iter().position(|p| &p.id == id).unwrap_or(self.manual)
            }
            None => self.manual,
        };
        if want != self.profile {
            match self.auto.active {
                Some(_) => eprintln!("Automation: {} – {}", self.auto.reason, self.profiles[want].label),
                None if before.is_some() => eprintln!("Automation: no rule matches any more – back to {}", self.profiles[want].label),
                None => {}
            }
            self.set_profile(want, false);
        }
    }

    pub fn tick(&mut self) {
        let now = Instant::now();
        if now >= self.auto.next {
            self.run_auto(now);
        }
        let dt = now.duration_since(self.last).as_secs_f64().clamp(0.05, 10.0);
        self.last = now;
        let force = now.duration_since(self.last_reassert) >= self.reassert;
        if force {
            self.last_reassert = now;
            self.reassert_n = self.reassert_n.wrapping_add(1);
        }
        let force_nv = force && self.reassert_n % 6 == 0;

        // 1. Sensors
        let mut crit = None;
        for (i, s) in self.sensors.iter_mut().enumerate() {
            let Some(io) = &s.io else { continue };
            if now < s.due {
                // Not due: keep the last value, keep checking only the critical limit.
                if s.raw.is_some_and(|t| t >= s.cfg.critical) && crit.is_none() {
                    crit = Some(i);
                }
                continue;
            }
            let sdt = match s.value {
                Some(_) => (now - (s.due - s.cfg.poll)).as_secs_f64().clamp(0.05, 30.0),
                None => dt,
            };
            s.due = now + s.cfg.poll - Duration::from_millis(50);
            match io.read() {
                Ok(t) => {
                    let t = t + s.cfg.offset;
                    if s.failing {
                        eprintln!("Sensor '{}' delivers values again", s.cfg.name);
                        s.failing = false;
                    }
                    // EMA, independent of tick length: alpha per second
                    let a = 1.0 - (1.0 - s.cfg.smoothing).powf(sdt);
                    s.value = Some(match s.value {
                        Some(v) => v + a * (t - v),
                        None => t,
                    });
                    s.raw = Some(t);
                    if t >= s.cfg.critical && crit.is_none() {
                        crit = Some(i);
                    }
                }
                Err(e) => {
                    if !s.failing {
                        eprintln!("Sensor '{}' read error: {e} → dependent fans to 100 %", s.cfg.name);
                        s.failing = true;
                    }
                    s.value = None;
                    s.raw = None;
                }
            }
        }
        if crit != self.critical {
            match crit {
                Some(i) => {
                    let s = &self.sensors[i];
                    eprintln!(
                        "CRITICAL: {} = {:.1} °C ≥ {:.0} °C → all fans 100 %",
                        s.cfg.name,
                        s.raw.unwrap_or(0.0),
                        s.cfg.critical
                    );
                }
                None => eprintln!("Temperatures back below the critical limit"),
            }
            self.critical = crit;
        }
        if let Some(Some(until)) = self.boost {
            if now >= until {
                self.boost = None;
                eprintln!("Boost ended");
            }
        }

        // 2.–5. Fans
        let sensors = &self.sensors;
        let (boost, dry) = (self.boost.is_some(), self.dry);
        for f in self.fans.iter_mut() {
            let mut target = 0.0;
            let mut why = Why::Min;
            if f.curves.is_empty() {
                target = f.cfg.max;
            }
            for c in f.curves.iter_mut() {
                match sensors[c.sensor].value {
                    None => {
                        target = 100.0;
                        why = Why::SensorFail(c.sensor);
                        break;
                    }
                    Some(t) => {
                        // Up immediately, down only after dropping by `hysteresis`.
                        let e = match c.eff {
                            Some(e) => e.clamp(t, t + f.cfg.hysteresis),
                            None => t,
                        };
                        c.eff = Some(e);
                        let p = eval(&c.pts, e);
                        if p > target {
                            target = p;
                            why = Why::Curve(c.sensor);
                        }
                    }
                }
            }
            if let Some((_, Some(until))) = f.ovr {
                if now >= until {
                    f.ovr = None;
                }
            }
            let mut jump = f.first;
            if !matches!(why, Why::SensorFail(_)) {
                if let Some((p, _)) = f.ovr {
                    target = p;
                    why = Why::Manual;
                    jump = true;
                }
                if boost {
                    target = 100.0;
                    why = Why::Boost;
                    jump = true;
                }
            }
            if let Some(i) = crit {
                target = 100.0;
                why = Why::Critical(i);
            }
            let emergency = matches!(why, Why::Critical(_) | Why::SensorFail(_) | Why::Boost);
            jump |= emergency;
            // Hot zone: an i9-10900F heats up by ~4 °C/s under full load –
            // from a curve value of 80 % on, no ramp but straight up (in every profile).
            if matches!(why, Why::Curve(_)) && target >= 80.0 {
                jump = true;
            }
            let cap = if emergency { 100.0 } else { f.cfg.max };
            if target < f.cfg.min {
                target = f.cfg.min;
                if matches!(why, Why::Curve(_)) {
                    why = Why::Min;
                }
            }
            target = target.min(cap);

            let cur = f.pct;
            let mut new = if target > cur {
                if jump { target } else { (cur + f.cfg.up_rate * dt).min(target) }
            } else {
                (cur - f.cfg.down_rate * dt).max(target)
            };
            if !f.first && cur < 1.0 && new > 0.0 {
                new = new.max(f.cfg.start); // kick-start from standstill
            }
            f.pct = new;
            f.target = target;
            f.why = why;
            f.first = false;

            let f_force = if matches!(f.out, Output::Nvml { .. }) { force_nv } else { force };
            match f.out.apply(new, dry, f_force) {
                Ok(()) if f.err => {
                    eprintln!("Fan '{}' controllable again", f.cfg.name);
                    f.err = false;
                }
                Ok(()) => {}
                Err(e) => {
                    if !f.err {
                        eprintln!("Fan '{}': {e}", f.cfg.name);
                    }
                    f.err = true;
                    f.out.last_reset();
                }
            }
        }
    }

    fn fan_idx(&self, name: &str) -> Result<Vec<usize>, String> {
        if name == "all" {
            return Ok((0..self.fans.len()).collect());
        }
        self.fans
            .iter()
            .position(|f| f.cfg.name == name)
            .map(|i| vec![i])
            .ok_or_else(|| {
                let names: Vec<&str> = self.fans.iter().map(|f| f.cfg.name.as_str()).collect();
                format!("unknown fan '{name}' (available: {}, all)", names.join(", "))
            })
    }

    /// Handles a socket command. Returns: (reply, re-run the control loop now?)
    pub fn command(&mut self, msg: &str) -> (String, bool) {
        let parts: Vec<&str> = msg.split_whitespace().collect();
        let secs = |s: &str| -> Result<Option<Instant>, String> {
            let n: f64 = s.parse().map_err(|_| format!("'{s}' is not a number of seconds"))?;
            Ok((n > 0.0).then(|| Instant::now() + Duration::from_secs_f64(n)))
        };
        let r: Result<String, String> = (|| match parts.as_slice() {
            [] | ["status"] => Ok(self.status()),
            ["ping"] => Ok("pong\n".into()),
            ["json"] => Ok(self.json(true)),
            ["json", "brief"] => Ok(self.json(false)),
            ["profile"] | ["profiles"] => {
                let mut o = String::new();
                for (i, p) in self.profiles.iter().enumerate() {
                    let _ = writeln!(
                        o,
                        "{} {:<12} {:<14} {}",
                        if i == self.profile { "▶" } else { " " },
                        p.id,
                        p.label,
                        p.desc
                    );
                }
                Ok(o)
            }
            ["profile", id] => {
                let i = self.profiles.iter().position(|p| p.id == *id).ok_or_else(|| {
                    let ids: Vec<&str> = self.profiles.iter().map(|p| p.id.as_str()).collect();
                    format!("unknown profile '{id}' (available: {})", ids.join(", "))
                })?;
                self.manual = i;
                if !self.dry {
                    let _ = fs::create_dir_all(&self.state_dir);
                    let _ = fs::write(self.profile_file(), format!("{}\n", self.profiles[i].id));
                }
                // A click must always take effect: if a rule is active, pause the automation.
                let paused = self.auto.enabled && self.auto.active.is_some();
                if paused {
                    self.auto.enabled = false;
                    self.auto.save();
                }
                self.run_auto(Instant::now());
                Ok(format!(
                    "Profile: {}{}\n",
                    self.profiles[i].label,
                    if paused { " (automation paused – 'fanctl automation on')" } else { "" }
                ))
            }
            ["automation"] => Ok(format!(
                "Automation: {}{}\n",
                if self.auto.enabled { "on" } else { "off" },
                match self.auto.active {
                    Some(r) => format!(" – rule {} active ({})", r + 1, self.auto.reason),
                    None => String::new(),
                }
            )),
            ["automation", v @ ("on" | "off")] => {
                self.auto.enabled = *v == "on";
                self.auto.save();
                self.run_auto(Instant::now());
                Ok(format!("Automation {}\n", if self.auto.enabled { "on" } else { "off" }))
            }
            ["rules"] | ["rule"] => {
                let mut o = String::new();
                for (i, r) in self.auto.rules.iter().enumerate() {
                    let label = self.profiles.iter().find(|p| p.id == r.profile).map(|p| p.label.as_str()).unwrap_or("??");
                    let _ = writeln!(
                        o,
                        "{} {:>2}. {:<32} → {label}",
                        if self.auto.active == Some(i) { "▶" } else { " " },
                        i + 1,
                        r.describe()
                    );
                }
                if o.is_empty() {
                    o.push_str("No rules. Example: fanctl rule add time 22:00 07:00 quiet\n");
                }
                Ok(o)
            }
            ["rule", "add", rest @ ..] => {
                let known = |id: &str| -> Result<(), String> {
                    if self.profiles.iter().any(|p| p.id == id) {
                        Ok(())
                    } else {
                        Err(format!("unknown profile '{id}'"))
                    }
                };
                let r = match rest {
                    ["program", pat, prof] => {
                        known(prof)?;
                        Rule::program(pat, prof)?
                    }
                    ["time", from, to, prof] => {
                        known(prof)?;
                        Rule::time(from, to, "", prof)?
                    }
                    ["time", from, to, prof, days] => {
                        known(prof)?;
                        Rule::time(from, to, days, prof)?
                    }
                    _ => {
                        return Err("rule add program NAME PROFILE | rule add time HH:MM HH:MM PROFILE [DAYS]".into())
                    }
                };
                if self.auto.rules.len() >= 32 {
                    return Err("at most 32 rules".into());
                }
                let d = r.describe();
                self.auto.rules.push(r);
                self.auto.save();
                self.run_auto(Instant::now());
                Ok(format!("Rule {} added: {d}\n", self.auto.rules.len()))
            }
            ["rule", op @ ("del" | "up" | "down"), n] => {
                let i: usize = n.parse().ok().filter(|i| (1..=self.auto.rules.len()).contains(i)).ok_or("invalid rule number")?;
                let i = i - 1;
                match *op {
                    "del" => {
                        self.auto.rules.remove(i);
                    }
                    "up" if i > 0 => self.auto.rules.swap(i, i - 1),
                    "down" if i + 1 < self.auto.rules.len() => self.auto.rules.swap(i, i + 1),
                    _ => {}
                }
                self.auto.save();
                self.run_auto(Instant::now());
                Ok("ok\n".into())
            }
            ["boost"] => {
                self.boost = Some(secs("30")?);
                eprintln!("Boost for 30 s");
                Ok("Boost: all fans 100 % for 30 s\n".into())
            }
            ["boost", "off"] | ["auto"] | ["auto", "all"] => {
                self.boost = None;
                for f in &mut self.fans {
                    f.ovr = None;
                }
                Ok("All fans back on curves\n".into())
            }
            ["boost", s] => {
                self.boost = Some(secs(s)?);
                eprintln!("Boost ({s} s)");
                Ok(match self.boost {
                    Some(Some(_)) => format!("Boost: all fans 100 % for {s} s\n"),
                    _ => "Boost: all fans 100 % until 'fanctl auto'\n".into(),
                })
            }
            ["auto", name] => {
                for i in self.fan_idx(name)? {
                    self.fans[i].ovr = None;
                }
                Ok(format!("{name}: back on curves\n"))
            }
            ["set", name, pct] | ["set", name, pct, _] => {
                let p: f64 = pct.trim_end_matches('%').parse().map_err(|_| format!("'{pct}' is not a percentage"))?;
                if !(0.0..=100.0).contains(&p) {
                    return Err("percent must be 0–100".into());
                }
                let until = match parts.get(3) {
                    Some(s) => secs(s)?,
                    None => None,
                };
                let mut out = String::new();
                for i in self.fan_idx(name)? {
                    let f = &mut self.fans[i];
                    let eff = p.clamp(f.cfg.min, 100.0);
                    f.ovr = Some((eff, until));
                    let _ = writeln!(
                        out,
                        "{}: {eff:.0} %{}{}",
                        f.cfg.name,
                        if eff > p { " (this fan's minimum)" } else { "" },
                        until.map(|_| format!(" for {} s", parts[3])).unwrap_or_default()
                    );
                }
                Ok(out)
            }
            _ => Err(format!("unknown command '{msg}' (status|boost [s|off]|set FAN % [s]|auto [FAN]|profile [NAME])")),
        })();
        match r {
            Ok(s) => {
                let immediate = !matches!(parts.as_slice(), [] | ["status"] | ["ping"] | ["json", ..] | ["profile"] | ["profiles"] | ["rules"] | ["rule"] | ["automation"]);
                (s, immediate)
            }
            Err(e) => (format!("Error: {e}\n"), false),
        }
    }

    pub fn status(&self) -> String {
        let now = Instant::now();
        let mut s = String::new();
        let mode = if let Some(i) = self.critical {
            format!("CRITICAL ({})", self.sensors[i].cfg.name)
        } else {
            match self.boost {
                Some(Some(u)) => format!("BOOST ({} s left)", u.saturating_duration_since(now).as_secs()),
                Some(None) => "BOOST (until 'fanctl auto')".into(),
                None => "auto".into(),
            }
        };
        let _ = writeln!(
            s,
            "fanctl {} – profile: {}{} – mode: {mode}{}",
            env!("CARGO_PKG_VERSION"),
            self.profiles[self.profile].label,
            match self.auto.active {
                Some(_) => format!(" (automation: {})", self.auto.reason),
                None => String::new(),
            },
            if self.dry { "  [DRY-RUN]" } else { "" }
        );
        let _ = writeln!(s, "\n{:<12} {:>9} {:>9} {:>7}", "SENSOR", "SMOOTHED", "CURRENT", "CRIT.");
        for x in &self.sensors {
            let f = |v: Option<f64>| match (&x.io, v) {
                (None, _) => "n/a".to_string(),
                (_, Some(v)) => format!("{v:.1} °C"),
                (_, None) => "ERROR".to_string(),
            };
            let _ = writeln!(s, "{:<12} {:>9} {:>9} {:>5.0} °C", x.cfg.name, f(x.value), f(x.raw), x.cfg.critical);
        }
        let _ = writeln!(s, "\n{:<12} {:>5} {:>5} {:>10}  {}", "FAN", "NOW", "TARGET", "FEEDBACK", "REASON");
        for f in &self.fans {
            let fb = match (&f.out, f.out.feedback()) {
                (Output::Virtual, _) => "simulated".to_string(),
                (_, Some((v, u))) => format!("{v} {u}"),
                (_, None) => "–".to_string(),
            };
            let why = match f.why {
                Why::Curve(i) => format!("curve {}", self.sensors[i].cfg.name),
                Why::Min => "minimum".into(),
                Why::Manual => match f.ovr {
                    Some((_, Some(u))) => format!("manual ({} s left)", u.saturating_duration_since(now).as_secs()),
                    _ => "manual".into(),
                },
                Why::Boost => "Boost".into(),
                Why::Critical(i) => format!("CRITICAL: {}", self.sensors[i].cfg.name),
                Why::SensorFail(i) => format!("sensor error: {}", self.sensors[i].cfg.name),
            };
            let _ = writeln!(
                s,
                "{:<12} {:>4.0}% {:>4.0}% {:>10}  {why}{}",
                f.cfg.name,
                f.pct,
                f.target,
                fb,
                if f.err { "  ⚠ write error" } else { "" }
            );
        }
        s
    }

    fn line(&self) -> String {
        let mut s = String::new();
        for x in &self.sensors {
            if let Some(v) = x.value {
                let _ = write!(s, "{} {:.1}°  ", x.cfg.name, v);
            }
        }
        s.push('|');
        for f in &self.fans {
            let _ = write!(s, "  {} {:.0}%", f.cfg.name, f.pct);
        }
        s
    }

    pub fn restore(&mut self) {
        if self.dry || self.restored {
            return;
        }
        self.restored = true;
        for f in &mut self.fans {
            if let Err(e) = f.out.restore() {
                eprintln!("{}: restore failed: {e}", f.cfg.name);
            }
        }
        let _ = fs::remove_file(STATE_FILE);
        eprintln!("Fan control handed back to BIOS/driver");
    }
}

impl Output {
    /// After a write error, write again on the next tick.
    fn last_reset(&mut self) {
        match self {
            Output::Hwmon { last, .. } => *last = None,
            Output::Nvml { last, .. } => *last = None,
            Output::Virtual => {}
        }
    }
}

impl Drop for Ctl {
    fn drop(&mut self) {
        self.restore();
    }
}

// ───────────────────────────── Entry points ──────────────────────────────

pub fn check(cfg: Config) -> Result<(), String> {
    let mut ctl = Ctl::build(&cfg, true)?;
    ctl.tick();
    print!("{}", ctl.status());
    println!("\nConfig OK ({} sensors, {} fans).", cfg.sensors.len(), cfg.fans.len());
    Ok(())
}

pub fn run(cfg: Config, dry: bool) -> Result<(), String> {
    if !dry && !is_root() {
        return Err("'run' needs root (sudo) – or try 'run --dry-run'".into());
    }
    sig::install();
    let sock_path = if dry {
        format!("{}/fanctl.sock", std::env::var("XDG_RUNTIME_DIR").unwrap_or_else(|_| "/tmp".into()))
    } else {
        cfg.socket.clone()
    };
    let sock = ipc::bind_server(&sock_path, if dry { None } else { cfg.socket_group.as_deref() })?;
    let mut ctl = Ctl::build(&cfg, dry)?;
    eprintln!(
        "fanctl running{}: {} sensors, {} fans, interval {} ms, socket {sock_path}",
        if dry { " (DRY RUN, writes nothing)" } else { "" },
        ctl.sensors.iter().filter(|s| s.io.is_some()).count(),
        ctl.fans.len(),
        cfg.interval.as_millis()
    );

    notify_ready();

    let mut buf = [0u8; 512];
    let mut next = Instant::now();
    while !sig::stop() {
        let now = Instant::now();
        if now >= next {
            ctl.tick();
            if dry {
                eprintln!("{}", ctl.line());
            }
            next = now + cfg.interval;
        }
        let wait = next.saturating_duration_since(Instant::now()).max(Duration::from_millis(1));
        let _ = sock.set_read_timeout(Some(wait));
        match sock.recv_from(&mut buf) {
            Ok((n, addr)) => {
                let msg = String::from_utf8_lossy(&buf[..n]);
                let (reply, immediate) = ctl.command(msg.trim());
                let _ = sock.send_to_addr(reply.as_bytes(), &addr);
                if immediate {
                    next = Instant::now();
                }
            }
            Err(e) if matches!(e.kind(), ErrorKind::WouldBlock | ErrorKind::TimedOut | ErrorKind::Interrupted) => {}
            Err(e) => {
                eprintln!("Socket: {e}");
                std::thread::sleep(wait);
            }
        }
    }
    eprintln!("Beende …");
    ctl.restore();
    let _ = fs::remove_file(&sock_path);
    Ok(())
}

/// systemd Type=notify: report "ready" only once the socket and fans are set up –
/// then `systemctl restart fanctl` only returns when `fanctl status` answers.
fn notify_ready() {
    use std::os::linux::net::SocketAddrExt;
    use std::os::unix::net::SocketAddr;
    let Ok(path) = std::env::var("NOTIFY_SOCKET") else { return };
    let addr = match path.strip_prefix('@') {
        Some(abs) => SocketAddr::from_abstract_name(abs.as_bytes()),
        None => SocketAddr::from_pathname(&path),
    };
    if let (Ok(addr), Ok(s)) = (addr, UnixDatagram::unbound()) {
        let _ = s.send_to_addr(b"READY=1", &addr);
    }
}

/// `fanctl restore`: original state from /run/fanctl.state (also after SIGKILL).
pub fn restore_from_state() -> Result<(), String> {
    let s = match fs::read_to_string(STATE_FILE) {
        Ok(s) => s,
        Err(e) if e.kind() == ErrorKind::NotFound => {
            println!("Nothing to restore.");
            return Ok(());
        }
        Err(e) => return Err(format!("{STATE_FILE}: {e}")),
    };
    let mut nv = NvSlot(None);
    let mut errs = 0;
    for line in s.lines() {
        let p: Vec<&str> = line.split('\t').collect();
        let r: Result<(), String> = match p.as_slice() {
            ["hwmon", path, en, pwm] => (|| {
                let pa = Attr::open(path, true).map_err(|e| format!("{path}: {e}"))?;
                if let Ok(v) = pwm.parse() {
                    let _ = pa.write(v);
                }
                if let Ok(e) = en.parse::<i64>() {
                    let ep = format!("{path}_enable");
                    let ea = Attr::open(&ep, true).map_err(|er| format!("{ep}: {er}"))?;
                    if let Err(er) = ea.write(e) {
                        let _ = pa.write(255);
                        return Err(format!("{ep}={e}: {er} → left at 100 %"));
                    }
                }
                Ok(())
            })(),
            ["nvml", gpu, fan] => (|| {
                let n = nv.get()?;
                let d = n.device(gpu.parse().map_err(|_| "broken line")?)?;
                n.set_default(d, fan.parse().map_err(|_| "broken line")?)
            })(),
            _ => Ok(()),
        };
        if let Err(e) = r {
            eprintln!("restore: {e}");
            errs += 1;
        }
    }
    let _ = fs::remove_file(STATE_FILE);
    if errs > 0 {
        Err(format!("{errs} error(s) while restoring"))
    } else {
        println!("Fan control handed back to BIOS/driver.");
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::eval;

    #[test]
    fn curve_interpolation() {
        let p = [(40.0, 20.0), (60.0, 40.0), (80.0, 100.0)];
        assert_eq!(eval(&p, 30.0), 20.0);
        assert_eq!(eval(&p, 50.0), 30.0);
        assert_eq!(eval(&p, 70.0), 70.0);
        assert_eq!(eval(&p, 95.0), 100.0);
    }
}
