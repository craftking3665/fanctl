//! `fanctl calibrate`: misst jeden PWM-Kanal des Mainboard-Chips aus.
//!   • welcher Drehzahlsensor (fanN) gehört zu welchem pwmN (Header-Zuordnung)
//!   • Max-RPM, Drehzahl je PWM-Stufe
//!   • ab wann der Lüfter stehen bleibt und ab wann er wieder anläuft
//! Daraus werden passende `min`/`start`-Werte für die Config vorgeschlagen.
//! Sicherheit: CPU > 85 °C → alle Kanäle 100 % und Stopp-Messung abbrechen;
//! Abbruch (Strg+C) oder Fehler → Ursprungszustand wird wiederhergestellt.

use crate::config::{Config, FanSrc, SensorSrc};
use crate::hwmon::{self, Attr};
use crate::{daemon, ipc, sig};
use std::time::{Duration, Instant};

const HOT: f64 = 85.0;

struct Chan {
    n: u32,
    pwm: Attr,
    enable: Option<Attr>,
    orig: (Option<i64>, i64),
}

struct Guard(Vec<Chan>);

impl Guard {
    fn set(&self, i: usize, pct: u32) {
        let _ = self.0[i].pwm.write((pct as f64 * 2.55).round() as i64);
    }
    fn all(&self, pct: u32) {
        for i in 0..self.0.len() {
            self.set(i, pct);
        }
    }
}

impl Drop for Guard {
    fn drop(&mut self) {
        for c in &self.0 {
            let _ = c.pwm.write(c.orig.1);
            if let (Some(e), Some(o)) = (&c.enable, c.orig.0) {
                if e.write(o).is_err() {
                    let _ = c.pwm.write(255);
                }
            }
        }
        println!("\nUrsprünglicher Lüfterzustand wiederhergestellt.");
    }
}

fn sleep(secs: f64) -> Result<(), String> {
    let end = Instant::now() + Duration::from_secs_f64(secs);
    while Instant::now() < end {
        if sig::stop() {
            return Err("abgebrochen".into());
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    Ok(())
}

struct Res {
    n: u32,
    tach: Option<u32>,
    max_rpm: i64,
    stop: Option<u32>,
    start: Option<u32>,
    table: Vec<(u32, i64)>,
}

pub fn run(cfg: &Config, only: Option<&str>) -> Result<(), String> {
    if !daemon::is_root() {
        return Err("calibrate braucht root (sudo)".into());
    }
    if ipc::request(&cfg.socket, "ping").is_ok() {
        return Err("der Daemon läuft noch – erst 'sudo systemctl stop fanctl'".into());
    }
    sig::install();

    let chip = cfg
        .fans
        .iter()
        .find_map(|f| match &f.src {
            FanSrc::Hwmon { chip, .. } => Some(chip.clone()),
            _ => None,
        })
        .unwrap_or_else(|| "nct6687".into());
    let dir = hwmon::find_chip(&chip)?;
    let mut nums = hwmon::indices(&dir, "pwm", "");
    if let Some(o) = only {
        let n: u32 = o.trim_start_matches("pwm").parse().map_err(|_| "Kanal als Zahl angeben, z. B. 'calibrate 3'")?;
        nums.retain(|x| *x == n);
    }
    if nums.is_empty() {
        return Err(format!("keine PWM-Kanäle in {}", dir.display()));
    }
    let tachs: Vec<(u32, Attr)> = hwmon::indices(&dir, "fan", "_input")
        .into_iter()
        .filter_map(|n| Attr::open(dir.join(format!("fan{n}_input")), false).ok().map(|a| (n, a)))
        .collect();

    // CPU-Temperatur zur Sicherheit
    let cpu = cfg
        .sensors
        .iter()
        .filter(|s| matches!(s.src, SensorSrc::Hwmon { .. }))
        .max_by_key(|s| s.name == "cpu")
        .and_then(|s| match &s.src {
            SensorSrc::Hwmon { chip, label, input } => {
                let d = hwmon::find_chip(chip).ok()?;
                Attr::open(hwmon::find_temp(&d, label.as_deref(), *input).ok()?, false).ok()
            }
            _ => None,
        });
    let temp = || cpu.as_ref().and_then(|a| a.read().ok()).map(|v| v as f64 / 1000.0);
    let hot = || temp().is_some_and(|t| t > HOT);

    let mut chans = Vec::new();
    for &n in &nums {
        let pp = dir.join(format!("pwm{n}"));
        let ep = dir.join(format!("pwm{n}_enable"));
        let pwm = Attr::open(&pp, true).map_err(|e| format!("{}: {e}", pp.display()))?;
        let enable = if ep.exists() { Some(Attr::open(&ep, true).map_err(|e| format!("{}: {e}", ep.display()))?) } else { None };
        let orig = (enable.as_ref().and_then(|e| e.read().ok()), pwm.read().unwrap_or(255));
        chans.push(Chan { n, pwm, enable, orig });
    }
    let g = Guard(chans);
    for c in &g.0 {
        if let Some(e) = &c.enable {
            e.write(1).map_err(|er| format!("pwm{}_enable: {er}", c.n))?;
        }
    }

    println!(
        "Kalibriere {} Kanal/Kanäle an {chip} – dauert ca. {} min. Strg+C bricht sicher ab.",
        g.0.len(),
        g.0.len() * 3 / 2 + 1
    );
    println!("Alle Kanäle auf 60 % …");
    g.all(60);
    sleep(8.0)?;

    let read_all = || tachs.iter().map(|(n, a)| (*n, a.read().unwrap_or(0))).collect::<Vec<_>>();
    let mut results = Vec::new();

    for i in 0..g.0.len() {
        let n = g.0[i].n;
        println!("\n── pwm{n} ──");
        let base = read_all();
        g.set(i, 100);
        sleep(6.0)?;
        let hi = read_all();
        let best = hi.iter().zip(&base).map(|((t, r), (_, b))| (*t, *r, r - b)).max_by_key(|x| x.2);
        let Some((tach, max_rpm, _)) = best.filter(|x| x.2 > 150) else {
            println!("  kein Lüfter reagiert – Header unbelegt (oder 3-Pin-Lüfter im PWM-Modus)");
            g.set(i, 60);
            results.push(Res { n, tach: None, max_rpm: 0, stop: None, start: None, table: vec![] });
            continue;
        };
        println!("  gehört zu fan{tach}: {max_rpm} RPM bei 100 %");
        let ta = &tachs.iter().find(|x| x.0 == tach).expect("aus Liste").1;
        let mut table = vec![(100, max_rpm)];
        let mut stop = None;
        for pct in [80u32, 60, 50, 40, 30, 25, 20, 15, 10, 5, 0] {
            if hot() {
                println!("  CPU über {HOT} °C – Stopp-Messung abgebrochen, alles auf 100 %");
                g.all(100);
                sleep(10.0)?;
                break;
            }
            g.set(i, pct);
            sleep(if pct >= 50 { 4.0 } else { 5.0 })?;
            let r = ta.read().unwrap_or(0);
            println!("  {pct:>3} % → {r:>5} RPM{}", temp().map(|t| format!("   (CPU {t:.0} °C)")).unwrap_or_default());
            table.push((pct, r));
            if r == 0 {
                stop = Some(pct);
                break;
            }
        }
        let mut start = None;
        if let Some(sp) = stop {
            let mut pct = sp + 5;
            while pct <= 70 && !hot() {
                g.set(i, pct);
                sleep(5.0)?;
                let r = ta.read().unwrap_or(0);
                if r > 0 {
                    println!("  läuft wieder an ab {pct} % ({r} RPM)");
                    start = Some(pct);
                    break;
                }
                pct += 5;
            }
        }
        g.set(i, 60);
        sleep(3.0)?;
        results.push(Res { n, tach: Some(tach), max_rpm, stop, start, table });
    }

    println!("\n════════ Ergebnis ════════");
    for r in &results {
        let Some(t) = r.tach else {
            println!("pwm{}: nichts angeschlossen", r.n);
            continue;
        };
        let low = r.table.iter().filter(|x| x.1 > 0).min_by_key(|x| x.0).copied().unwrap_or((100, r.max_rpm));
        let no_ctl = low.0 <= 30 && low.1 as f64 > r.max_rpm as f64 * 0.85;
        println!(
            "pwm{} ↔ fan{t}: max {} RPM, niedrigste stabile Stufe {} % = {} RPM, Stopp {}, Anlauf {}{}",
            r.n,
            r.max_rpm,
            low.0,
            low.1,
            r.stop.map(|s| format!("bei {s} %")).unwrap_or("nie".into()),
            r.start.map(|s| format!("ab {s} %")).unwrap_or("–".into()),
            if no_ctl { "\n   ⚠ Drehzahl kaum regelbar → im BIOS den Header auf PWM/DC umstellen (3-Pin = DC)" } else { "" }
        );
    }
    println!("\nVorschlag für /etc/fanctl.toml (Kurven aus der Vorlage übernehmen):");
    for r in &results {
        let Some(t) = r.tach else { continue };
        let min = match (r.stop, r.start) {
            (Some(s), Some(st)) => (s + 10).max(st),
            (Some(s), None) => s + 15,
            // Stoppt nie: unterhalb der Lüfter-Untergrenze ändert sich die Drehzahl nicht mehr.
            // min = niedrigste Stufe, die noch spürbar langsamer ist als die vorherige.
            (None, _) => r
                .table
                .windows(2)
                .find(|w| (w[0].1 - w[1].1) as f64 <= w[0].1 as f64 * 0.03)
                .map(|w| w[0].0)
                .unwrap_or_else(|| r.table.last().map(|x| x.0).unwrap_or(20))
                .max(10),
        }
        .min(60);
        let start = r.start.unwrap_or(min).max(min);
        println!("\n# pwm{} – max {} RPM\n[fan.pwm{}]\nchip = \"{chip}\"\npwm = {}\ntach = {t}\nmin = {min}\nstart = {start}", r.n, r.max_rpm, r.n, r.n);
    }
    Ok(())
}
