//! Config in TOML format (subset: sections, strings, numbers, bools, arrays –
//! also multi-line). A small parser of its own, so fanctl needs no crates.

use std::fs;
use std::time::Duration;

#[derive(Debug, Clone, PartialEq)]
pub enum Value {
    Str(String),
    Num(f64),
    Bool(bool),
    Arr(Vec<Value>),
}

#[derive(Debug)]
pub struct Table {
    pub name: String,
    pub entries: Vec<(String, Value, usize)>,
}

// ───────────────────────────── Parser ─────────────────────────────

fn strip_comment(line: &str) -> &str {
    let mut in_str = false;
    let mut esc = false;
    for (i, c) in line.char_indices() {
        match c {
            _ if esc => esc = false,
            '\\' if in_str => esc = true,
            '"' => in_str = !in_str,
            '#' if !in_str => return &line[..i],
            _ => {}
        }
    }
    line
}

fn depth(s: &str) -> i32 {
    let (mut d, mut in_str, mut esc) = (0, false, false);
    for c in s.chars() {
        match c {
            _ if esc => esc = false,
            '\\' if in_str => esc = true,
            '"' => in_str = !in_str,
            '[' if !in_str => d += 1,
            ']' if !in_str => d -= 1,
            _ => {}
        }
    }
    d
}

struct P<'a> {
    s: &'a [u8],
    i: usize,
}

impl P<'_> {
    fn ws(&mut self) {
        while self.i < self.s.len() && self.s[self.i].is_ascii_whitespace() {
            self.i += 1;
        }
    }

    fn value(&mut self) -> Result<Value, String> {
        self.ws();
        match self.s.get(self.i) {
            None => Err("value missing".into()),
            Some(b'"') => {
                self.i += 1;
                let mut out = Vec::new();
                loop {
                    match self.s.get(self.i) {
                        None => return Err("unterminated string".into()),
                        Some(b'"') => {
                            self.i += 1;
                            break;
                        }
                        Some(b'\\') => {
                            let c = *self.s.get(self.i + 1).ok_or("unterminated string")?;
                            out.push(match c {
                                b'n' => b'\n',
                                b't' => b'\t',
                                c => c,
                            });
                            self.i += 2;
                        }
                        Some(&c) => {
                            out.push(c);
                            self.i += 1;
                        }
                    }
                }
                String::from_utf8(out).map(Value::Str).map_err(|_| "invalid UTF-8".into())
            }
            Some(b'[') => {
                self.i += 1;
                let mut v = Vec::new();
                loop {
                    self.ws();
                    match self.s.get(self.i) {
                        Some(b']') => {
                            self.i += 1;
                            break;
                        }
                        None => return Err("']' missing".into()),
                        _ => {}
                    }
                    v.push(self.value()?);
                    self.ws();
                    match self.s.get(self.i) {
                        Some(b',') => self.i += 1,
                        Some(b']') => {
                            self.i += 1;
                            break;
                        }
                        _ => return Err("',' or ']' expected".into()),
                    }
                }
                Ok(Value::Arr(v))
            }
            Some(_) => {
                let st = self.i;
                while self.i < self.s.len() && !matches!(self.s[self.i], b',' | b']' | b' ' | b'\t' | b'\n' | b'\r') {
                    self.i += 1;
                }
                let tok = std::str::from_utf8(&self.s[st..self.i]).unwrap_or("");
                match tok {
                    "true" => Ok(Value::Bool(true)),
                    "false" => Ok(Value::Bool(false)),
                    _ => tok
                        .replace('_', "")
                        .parse::<f64>()
                        .map(Value::Num)
                        .map_err(|_| format!("invalid value '{tok}' (put text in \"...\")")),
                }
            }
        }
    }
}

pub fn parse(src: &str) -> Result<Vec<Table>, String> {
    let mut tables = vec![Table { name: String::new(), entries: vec![] }];
    let mut pending = String::new();
    let mut pending_line = 0;
    for (i, raw) in src.lines().enumerate() {
        let ln = i + 1;
        let line = strip_comment(raw);
        if pending.is_empty() {
            let t = line.trim();
            if t.is_empty() {
                continue;
            }
            if t.starts_with('[') && !t.contains('=') {
                let name = t
                    .strip_prefix('[')
                    .and_then(|s| s.strip_suffix(']'))
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                    .ok_or_else(|| format!("line {ln}: invalid section '{t}'"))?;
                if tables.iter().any(|x| x.name == name) {
                    return Err(format!("line {ln}: duplicate section [{name}]"));
                }
                tables.push(Table { name: name.to_string(), entries: vec![] });
                continue;
            }
            pending_line = ln;
        }
        pending.push_str(line);
        pending.push('\n');
        if depth(&pending) > 0 {
            continue;
        }
        let stmt = std::mem::take(&mut pending);
        let (k, v) = stmt
            .split_once('=')
            .ok_or_else(|| format!("line {pending_line}: 'key = value' expected"))?;
        let key = k.trim().trim_matches('"').to_string();
        if key.is_empty() {
            return Err(format!("line {pending_line}: key missing"));
        }
        let mut p = P { s: v.as_bytes(), i: 0 };
        let val = p.value().map_err(|e| format!("line {pending_line}: {e}"))?;
        p.ws();
        if p.i < p.s.len() {
            return Err(format!("line {pending_line}: unexpected characters after the value"));
        }
        let tbl = tables.last_mut().expect("always at least one table");
        if tbl.entries.iter().any(|e| e.0 == key) {
            return Err(format!("line {pending_line}: duplicate '{key}'"));
        }
        tbl.entries.push((key, val, pending_line));
    }
    if !pending.is_empty() {
        return Err(format!("line {pending_line}: unterminated array"));
    }
    Ok(tables)
}

/// Profile ids of earlier versions → current ids (keeps saved state and rules working).
pub fn legacy_id(id: &str) -> &str {
    match id {
        "leise" => "quiet",
        "leistung" => "fullload",
        o => o,
    }
}

// ───────────────────────────── Typed config ──────────────────────────────────

#[derive(Debug, Clone)]
pub struct Config {
    pub interval: Duration,
    pub reassert: Duration,
    pub socket: String,
    pub socket_group: Option<String>,
    pub sensors: Vec<SensorCfg>,
    pub fans: Vec<FanCfg>,
    /// Profile 0 = base settings from the [fan.*] sections
    pub profiles: Vec<ProfileCfg>,
    pub state_dir: String,
}

/// A profile overrides individual fan values/curves.
#[derive(Debug, Clone)]
pub struct ProfileCfg {
    pub id: String,
    pub label: String,
    pub desc: String,
    pub icon: String,
    pub patches: Vec<(String, FanPatch)>,
}

#[derive(Debug, Clone, Default)]
pub struct FanPatch {
    pub min: Option<f64>,
    pub max: Option<f64>,
    pub up_rate: Option<f64>,
    pub down_rate: Option<f64>,
    pub hysteresis: Option<f64>,
    /// replaces/adds the curve for this sensor
    pub curves: Vec<(String, Vec<(f64, f64)>)>,
}

impl FanCfg {
    /// Apply a profile. `min` can never drop below the calibrated base value
    /// (otherwise the fan would stall).
    pub fn patched(&self, p: &FanPatch) -> FanCfg {
        let mut f = self.clone();
        if let Some(v) = p.min {
            f.min = v.max(self.min);
        }
        if let Some(v) = p.max {
            f.max = v.max(f.min);
        }
        f.max = f.max.max(f.min);
        if let Some(v) = p.up_rate {
            f.up_rate = v.max(0.1);
        }
        if let Some(v) = p.down_rate {
            f.down_rate = v.max(0.1);
        }
        if let Some(v) = p.hysteresis {
            f.hysteresis = v.max(0.0);
        }
        for (s, pts) in &p.curves {
            match f.curves.iter_mut().find(|c| &c.0 == s) {
                Some(c) => c.1 = pts.clone(),
                None => f.curves.push((s.clone(), pts.clone())),
            }
        }
        f
    }
}

#[derive(Debug, Clone)]
pub enum SensorSrc {
    Hwmon { chip: String, label: Option<String>, input: Option<u32> },
    Nvml { gpu: u32 },
}

#[derive(Debug, Clone)]
pub struct SensorCfg {
    pub name: String,
    pub src: SensorSrc,
    /// EMA factor per second (1 = no smoothing)
    pub smoothing: f64,
    pub critical: f64,
    pub offset: f64,
    /// read interval of this sensor (≥ control interval)
    pub poll: Duration,
}

#[derive(Debug, Clone)]
pub enum FanSrc {
    Hwmon { chip: String, pwm: u32, tach: u32 },
    Nvml { gpu: u32, fan: Option<u32> },
}

#[derive(Debug, Clone)]
pub struct FanCfg {
    pub name: String,
    pub src: FanSrc,
    pub min: f64,
    pub max: f64,
    pub start: f64,
    pub up_rate: f64,
    pub down_rate: f64,
    pub hysteresis: f64,
    pub curves: Vec<(String, Vec<(f64, f64)>)>,
}

impl Table {
    fn get(&self, k: &str) -> Option<&Value> {
        self.entries.iter().find(|e| e.0 == k).map(|e| &e.1)
    }
    fn err(&self, k: &str, m: &str) -> String {
        format!("[{}] {k}: {m}", self.name)
    }
    fn num(&self, k: &str) -> Result<Option<f64>, String> {
        match self.get(k) {
            None => Ok(None),
            Some(Value::Num(n)) => Ok(Some(*n)),
            Some(_) => Err(self.err(k, "number expected")),
        }
    }
    fn num_or(&self, k: &str, d: f64) -> Result<f64, String> {
        Ok(self.num(k)?.unwrap_or(d))
    }
    fn pct(&self, k: &str, d: f64) -> Result<f64, String> {
        let v = self.num_or(k, d)?;
        if (0.0..=100.0).contains(&v) {
            Ok(v)
        } else {
            Err(self.err(k, "must be between 0 and 100"))
        }
    }
    fn idx(&self, k: &str) -> Result<Option<u32>, String> {
        match self.num(k)? {
            None => Ok(None),
            Some(n) if n >= 0.0 && n.fract() == 0.0 && n < u32::MAX as f64 => Ok(Some(n as u32)),
            Some(_) => Err(self.err(k, "integer ≥ 0 expected")),
        }
    }
    fn text(&self, k: &str) -> Result<Option<String>, String> {
        match self.get(k) {
            None => Ok(None),
            Some(Value::Str(s)) => Ok(Some(s.clone())),
            Some(_) => Err(self.err(k, "text in \"...\" expected")),
        }
    }
    fn allow(&self, keys: &[&str], prefix: Option<&str>) -> Result<(), String> {
        for (k, _, ln) in &self.entries {
            if !keys.contains(&k.as_str()) && !prefix.is_some_and(|p| k.starts_with(p)) {
                return Err(format!("line {ln}: unknown key '{k}' in [{}]", self.name));
            }
        }
        Ok(())
    }
}

fn points(t: &Table, key: &str, v: &Value) -> Result<Vec<(f64, f64)>, String> {
    let bad = || t.err(key, "expected [[temp, percent], ...]");
    let Value::Arr(items) = v else { return Err(bad()) };
    let mut pts = Vec::with_capacity(items.len());
    for it in items {
        match it {
            Value::Arr(p) => match p.as_slice() {
                [Value::Num(a), Value::Num(b)] => pts.push((*a, *b)),
                _ => return Err(bad()),
            },
            _ => return Err(bad()),
        }
    }
    if pts.is_empty() {
        return Err(t.err(key, "curve is empty"));
    }
    for w in pts.windows(2) {
        if w[1].0 <= w[0].0 {
            return Err(t.err(key, "temperatures must be ascending"));
        }
    }
    if pts.iter().any(|p| !(0.0..=100.0).contains(&p.1)) {
        return Err(t.err(key, "percentages must be between 0 and 100"));
    }
    Ok(pts)
}

pub fn load(path: &str) -> Result<Config, String> {
    let src = fs::read_to_string(path).map_err(|e| format!("{path}: {e}"))?;
    from_str(&src).map_err(|e| format!("{path}: {e}"))
}

pub fn from_str(src: &str) -> Result<Config, String> {
    let mut cfg = Config {
        interval: Duration::from_millis(1000),
        reassert: Duration::from_secs(10),
        socket: crate::DEFAULT_SOCKET.into(),
        socket_group: None,
        sensors: vec![],
        fans: vec![],
        profiles: vec![ProfileCfg {
            id: "standard".into(),
            label: "Balanced".into(),
            desc: String::new(),
            icon: "speedometer-symbolic".into(),
            patches: vec![],
        }],
        state_dir: std::env::var("STATE_DIRECTORY").unwrap_or_else(|_| "/var/lib/fanctl".into()),
    };
    for t in parse(src)? {
        if t.name.is_empty() {
            if let Some((k, _, ln)) = t.entries.first() {
                return Err(format!("line {ln}: '{k}' is outside of a section"));
            }
        } else if t.name == "daemon" {
            t.allow(
                &["interval_ms", "reassert_s", "socket", "socket_group", "profile_label", "profile_description", "profile_icon"],
                None,
            )?;
            if let Some(l) = t.text("profile_label")? {
                cfg.profiles[0].label = l;
            }
            if let Some(d) = t.text("profile_description")? {
                cfg.profiles[0].desc = d;
            }
            if let Some(i) = t.text("profile_icon")? {
                cfg.profiles[0].icon = i;
            }
            let ms = t.num_or("interval_ms", 1000.0)?;
            if !(100.0..=10_000.0).contains(&ms) {
                return Err(t.err("interval_ms", "100–10000 erlaubt"));
            }
            cfg.interval = Duration::from_millis(ms as u64);
            cfg.reassert = Duration::from_secs_f64(t.num_or("reassert_s", 10.0)?.max(1.0));
            if let Some(s) = t.text("socket")? {
                cfg.socket = s;
            }
            cfg.socket_group = t.text("socket_group")?;
        } else if let Some(name) = t.name.strip_prefix("sensor.") {
            t.allow(&["source", "chip", "label", "input", "gpu", "smoothing", "critical", "offset", "poll_ms"], None)?;
            let src = match t.text("source")?.as_deref().unwrap_or("hwmon") {
                "hwmon" => {
                    let chip = t.text("chip")?.ok_or_else(|| t.err("chip", "missing"))?;
                    let label = t.text("label")?;
                    let input = t.idx("input")?;
                    if label.is_none() && input.is_none() {
                        return Err(t.err("label", "give 'label' or 'input'"));
                    }
                    SensorSrc::Hwmon { chip, label, input }
                }
                "nvml" | "nvidia" => SensorSrc::Nvml { gpu: t.idx("gpu")?.unwrap_or(0) },
                o => return Err(t.err("source", &format!("unknown '{o}' (hwmon|nvml)"))),
            };
            let smoothing = t.num_or("smoothing", 1.0)?;
            if !(smoothing > 0.0 && smoothing <= 1.0) {
                return Err(t.err("smoothing", "must be in (0, 1]"));
            }
            cfg.sensors.push(SensorCfg {
                name: name.to_string(),
                src,
                smoothing,
                critical: t.num_or("critical", 90.0)?,
                offset: t.num_or("offset", 0.0)?,
                poll: Duration::from_millis(t.num_or("poll_ms", 0.0)?.clamp(0.0, 30_000.0) as u64),
            });
        } else if let Some(name) = t.name.strip_prefix("fan.") {
            t.allow(
                &["source", "chip", "pwm", "tach", "gpu", "fan", "min", "max", "start", "up_rate", "down_rate", "hysteresis"],
                Some("curve."),
            )?;
            let src = match t.text("source")?.as_deref().unwrap_or("hwmon") {
                "hwmon" => {
                    let chip = t.text("chip")?.ok_or_else(|| t.err("chip", "missing"))?;
                    let pwm = t.idx("pwm")?.ok_or_else(|| t.err("pwm", "missing"))?;
                    FanSrc::Hwmon { chip, pwm, tach: t.idx("tach")?.unwrap_or(pwm) }
                }
                "nvml" | "nvidia" => FanSrc::Nvml { gpu: t.idx("gpu")?.unwrap_or(0), fan: t.idx("fan")? },
                o => return Err(t.err("source", &format!("unknown '{o}' (hwmon|nvml)"))),
            };
            let min = t.pct("min", 20.0)?;
            let max = t.pct("max", 100.0)?;
            if min > max {
                return Err(t.err("min", "greater than max"));
            }
            let mut curves = Vec::new();
            for (k, v, _) in &t.entries {
                if let Some(s) = k.strip_prefix("curve.") {
                    curves.push((s.to_string(), points(&t, k, v)?));
                }
            }
            if curves.is_empty() {
                return Err(format!("[{}]: needs at least one curve 'curve.SENSOR = [...]'", t.name));
            }
            cfg.fans.push(FanCfg {
                name: name.to_string(),
                src,
                min,
                max,
                start: t.pct("start", min.max(35.0))?,
                up_rate: t.num_or("up_rate", 20.0)?.max(0.1),
                down_rate: t.num_or("down_rate", 3.0)?.max(0.1),
                hysteresis: t.num_or("hysteresis", 2.0)?.max(0.0),
                curves,
            });
        } else if let Some(id) = t.name.strip_prefix("profile.") {
            if id == "standard" || id.is_empty() || !id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-') {
                return Err(format!("[{}]: invalid profile name (a-z, 0-9, _ -; 'standard' is reserved)", t.name));
            }
            let mut patches: Vec<(String, FanPatch)> = Vec::new();
            let (mut label, mut desc, mut icon) = (id.to_string(), String::new(), "fan-symbolic".to_string());
            for (k, v, ln) in &t.entries {
                match k.as_str() {
                    "label" => label = t.text("label")?.unwrap_or_default(),
                    "description" => desc = t.text("description")?.unwrap_or_default(),
                    "icon" => icon = t.text("icon")?.unwrap_or_default(),
                    _ => {
                        let (fan, key) = k
                            .split_once('.')
                            .ok_or_else(|| format!("line {ln}: '{k}' – expected FAN.key, e.g. cpu.curve.cpu"))?;
                        let idx = match patches.iter().position(|p| p.0 == fan) {
                            Some(i) => i,
                            None => {
                                patches.push((fan.to_string(), FanPatch::default()));
                                patches.len() - 1
                            }
                        };
                        let num = || match v {
                            Value::Num(n) => Ok(*n),
                            _ => Err(t.err(k, "number expected")),
                        };
                        let p = &mut patches[idx].1;
                        match key {
                            "min" => p.min = Some(num()?.clamp(0.0, 100.0)),
                            "max" => p.max = Some(num()?.clamp(0.0, 100.0)),
                            "up_rate" => p.up_rate = Some(num()?),
                            "down_rate" => p.down_rate = Some(num()?),
                            "hysteresis" => p.hysteresis = Some(num()?),
                            _ => match key.strip_prefix("curve.") {
                                Some(sen) => p.curves.push((sen.to_string(), points(&t, k, v)?)),
                                None => return Err(format!("line {ln}: unknown key '{key}' in '{k}'")),
                            },
                        }
                    }
                }
            }
            cfg.profiles.push(ProfileCfg { id: id.to_string(), label, desc, icon, patches });
        } else {
            return Err(format!("unknown section [{}] (allowed: daemon, sensor.NAME, fan.NAME, profile.NAME)", t.name));
        }
    }

    for f in &cfg.fans {
        for (s, _) in &f.curves {
            if !cfg.sensors.iter().any(|x| &x.name == s) {
                return Err(format!("[fan.{}]: sensor '{s}' is not defined", f.name));
            }
        }
    }
    for p in &cfg.profiles {
        for (fan, patch) in &p.patches {
            if !cfg.fans.iter().any(|f| &f.name == fan) {
                return Err(format!("[profile.{}]: fan '{fan}' is not defined", p.id));
            }
            for (s, _) in &patch.curves {
                if !cfg.sensors.iter().any(|x| &x.name == s) {
                    return Err(format!("[profile.{}]: sensor '{s}' is not defined", p.id));
                }
            }
        }
    }
    if cfg.fans.is_empty() {
        return Err("no fans ([fan.NAME]) configured".into());
    }
    Ok(cfg)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_example() {
        let c = from_str(include_str!("../dist/fanctl.toml")).unwrap();
        assert!(c.sensors.len() >= 3);
        assert!(c.fans.iter().any(|f| f.name == "gpu"));
    }

    #[test]
    fn multiline_and_errors() {
        let c = from_str(
            "[sensor.a]\nchip=\"x\"\ninput=1 # k\n[fan.f]\nchip=\"y\"\npwm=2\ncurve.a=[\n [30, 20], # x\n [60,100]\n]\n",
        )
        .unwrap();
        assert_eq!(c.fans[0].curves[0].1, vec![(30.0, 20.0), (60.0, 100.0)]);
        assert!(from_str("[fan.f]\nchip=\"y\"\npwm=1\ncurve.nope=[[1,2]]").is_err());
        assert!(from_str("[fan.f]\nchip=\"y\"\npwm=1\ntypo=1").is_err());
    }
}
