//! sysfs/hwmon access. Files stay open and are re-read with `pread(fd, buf, 0)` –
//! no open/close per tick, no heap allocation in the control path.

use crate::nvml::Nvml;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Write};
use std::os::unix::fs::FileExt;
use std::path::{Path, PathBuf};

pub const HWMON: &str = "/sys/class/hwmon";

pub struct Attr {
    f: File,
    pub path: PathBuf,
}

impl Attr {
    pub fn open(path: impl AsRef<Path>, write: bool) -> io::Result<Attr> {
        let path = path.as_ref().to_path_buf();
        let f = OpenOptions::new().read(true).write(write).open(&path)?;
        Ok(Attr { f, path })
    }

    #[inline]
    pub fn read(&self) -> io::Result<i64> {
        let mut b = [0u8; 32];
        let n = self.f.read_at(&mut b, 0)?;
        std::str::from_utf8(&b[..n])
            .ok()
            .and_then(|s| s.trim().parse().ok())
            .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "not a number"))
    }

    #[inline]
    pub fn write(&self, v: i64) -> io::Result<()> {
        let mut b = [0u8; 24];
        let mut c = io::Cursor::new(&mut b[..]);
        writeln!(c, "{v}")?;
        let n = c.position() as usize;
        self.f.write_at(&b[..n], 0)?;
        Ok(())
    }
}

pub fn read_str(p: &Path) -> Option<String> {
    fs::read_to_string(p).ok().map(|s| s.trim().to_string())
}

fn hwmon_num(p: &Path) -> u32 {
    p.file_name()
        .and_then(|n| n.to_str())
        .and_then(|n| n.strip_prefix("hwmon"))
        .and_then(|n| n.parse().ok())
        .unwrap_or(u32::MAX)
}

/// All hwmon chips as (path, name), sorted by number.
pub fn chips() -> Vec<(PathBuf, String)> {
    let mut v: Vec<(PathBuf, String)> = fs::read_dir(HWMON)
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|e| {
            let p = e.path();
            let n = read_str(&p.join("name"))?;
            Some((p, n))
        })
        .collect();
    v.sort_by_key(|(p, _)| hwmon_num(p));
    v
}

/// hwmonN is reassigned on every boot – so always resolve by name.
pub fn find_chip(name: &str) -> Result<PathBuf, String> {
    let all = chips();
    all.iter()
        .find(|(_, n)| n == name)
        .or_else(|| all.iter().find(|(_, n)| n.starts_with(name)))
        .map(|(p, _)| p.clone())
        .ok_or_else(|| {
            let names: Vec<&str> = all.iter().map(|(_, n)| n.as_str()).collect();
            format!(
                "hwmon chip '{name}' not found (available: {}){}",
                names.join(", "),
                if name.starts_with("nct") {
                    " – is the nct6687 driver loaded? See the README."
                } else {
                    ""
                }
            )
        })
}

/// Numbers N of all entries `{prefix}N{suffix}` in a directory.
pub fn indices(dir: &Path, prefix: &str, suffix: &str) -> Vec<u32> {
    let mut v: Vec<u32> = fs::read_dir(dir)
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|e| {
            let name = e.file_name();
            let n = name.to_str()?;
            let mid = n.strip_prefix(prefix)?.strip_suffix(suffix)?;
            if mid.is_empty() || !mid.bytes().all(|b| b.is_ascii_digit()) {
                return None;
            }
            mid.parse().ok()
        })
        .collect();
    v.sort_unstable();
    v
}

pub fn find_temp(dir: &Path, label: Option<&str>, input: Option<u32>) -> Result<PathBuf, String> {
    if let Some(n) = input {
        let p = dir.join(format!("temp{n}_input"));
        return if p.exists() {
            Ok(p)
        } else {
            Err(format!("{} does not exist", p.display()))
        };
    }
    let label = label.unwrap_or_default();
    let mut avail = Vec::new();
    for n in indices(dir, "temp", "_input") {
        let l = read_str(&dir.join(format!("temp{n}_label"))).unwrap_or_else(|| format!("temp{n}"));
        if l == label {
            return Ok(dir.join(format!("temp{n}_input")));
        }
        avail.push(l);
    }
    Err(format!(
        "sensor '{label}' not found in {} (available: {})",
        dir.display(),
        avail.join(", ")
    ))
}

fn val(p: &Path) -> String {
    read_str(p).unwrap_or_else(|| "?".into())
}

/// `fanctl detect`: show everything that can be measured or controlled.
pub fn detect() -> Result<(), String> {
    let mut any_pwm = false;
    for (p, name) in chips() {
        let dev = fs::read_link(p.join("device"))
            .ok()
            .and_then(|d| d.file_name().map(|s| s.to_string_lossy().into_owned()))
            .unwrap_or_default();
        println!(
            "■ {name}  ({}{})",
            p.file_name().unwrap_or_default().to_string_lossy(),
            if dev.is_empty() { String::new() } else { format!(", {dev}") }
        );
        for n in indices(&p, "temp", "_input") {
            let l = read_str(&p.join(format!("temp{n}_label"))).unwrap_or_else(|| format!("temp{n}"));
            let t = read_str(&p.join(format!("temp{n}_input")))
                .and_then(|v| v.parse::<f64>().ok())
                .map(|v| format!("{:.1} °C", v / 1000.0))
                .unwrap_or_else(|| "?".into());
            println!("    temp{n:<3} {l:<22} {t}");
        }
        for n in indices(&p, "fan", "_input") {
            let l = read_str(&p.join(format!("fan{n}_label"))).unwrap_or_else(|| format!("fan{n}"));
            println!("    fan{n:<4} {l:<22} {} RPM", val(&p.join(format!("fan{n}_input"))));
        }
        for n in indices(&p, "pwm", "") {
            any_pwm = true;
            let pv = read_str(&p.join(format!("pwm{n}"))).and_then(|v| v.parse::<f64>().ok());
            let pct = pv.map(|v| format!("{:.0} %", v / 2.55)).unwrap_or_else(|| "?".into());
            println!(
                "    pwm{n:<4} {:<22} {pct} (enable={})",
                format!("value {}", pv.map(|v| v.to_string()).unwrap_or("?".into())),
                val(&p.join(format!("pwm{n}_enable")))
            );
        }
    }

    match Nvml::load() {
        Ok(nv) => {
            for i in 0..nv.count().unwrap_or(0) {
                let Ok(d) = nv.device(i) else { continue };
                println!("■ NVIDIA GPU {i}: {}  (source = \"nvml\", gpu = {i})", nv.name(d).unwrap_or_default());
                if let Ok(t) = nv.temp(d) {
                    println!("    Temperature            {t} °C");
                }
                let nf = nv.num_fans(d).unwrap_or(0);
                for f in 0..nf {
                    println!(
                        "    Fan {f}                  {} %",
                        nv.fan_speed(d, f).map(|v| v.to_string()).unwrap_or("?".into())
                    );
                }
                if let Ok((lo, hi)) = nv.min_max(d) {
                    println!("    allowed range          {lo}–{hi} %");
                }
            }
        }
        Err(e) => println!("■ NVML not available: {e}"),
    }

    if !any_pwm {
        println!(
            "\n⚠ No mainboard PWM found. Many MSI boards use a Nuvoton NCT6687D, which needs\n  \
             an out-of-tree driver (https://github.com/Fred78290/nct6687d), e.g. on Arch:\n    \
             paru -S nct6687d-dkms-git && sudo modprobe nct6687\n  \
             Then run 'fanctl detect' again."
        );
    }
    Ok(())
}
