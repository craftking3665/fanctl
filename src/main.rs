//! fanctl – Lüftersteuerung für MSI H510M-A PRO (Nuvoton NCT6687D) + NVIDIA-GPU.
//!
//! Ein einziger Thread, keine Abhängigkeiten. Pro Tick (Standard 1 s) werden ein
//! paar sysfs-Dateien per `pread` gelesen (Handles bleiben offen) und PWM-Werte nur
//! geschrieben, wenn sie sich ändern. Zwischen den Ticks schläft der Prozess im
//! `recv` auf dem Steuer-Socket und wacht sofort auf, wenn ein Befehl kommt.

mod auto;
mod calibrate;
mod config;
mod daemon;
mod hwmon;
mod ipc;
mod nvml;
mod sig;

use std::process::ExitCode;

pub const DEFAULT_CONFIG: &str = "/etc/fanctl.toml";
pub const DEFAULT_SOCKET: &str = "/run/fanctl.sock";

fn usage() {
    eprintln!(
        "fanctl {ver} – Lüftersteuerung

Benutzung: fanctl [-c CONFIG] BEFEHL

Daemon / Einrichtung:
  detect                 Gefundene Chips, Sensoren, Lüfter und GPU anzeigen
  check                  Config prüfen und einmal durchrechnen (schreibt nichts)
  run [--dry-run]        Regel-Daemon starten (root; --dry-run schreibt nichts)
  calibrate [KANAL]      Lüfter vermessen: Zuordnung, Max-RPM, Stopp-/Anlauf-PWM (root)
  restore                Steuerung an BIOS/Treiber zurückgeben (für ExecStopPost)

Steuerung (an laufenden Daemon):
  status                 Temperaturen, Lüfter, Modus
  boost [SEK|off]        Alle Lüfter auf 100 % (Standard 30 s, 0 = bis 'auto')
  set LÜFTER|all PROZENT [SEK]
                         Lüfter fest einstellen (optional befristet)
  auto [LÜFTER|all]      Zurück zur Kurve (beendet auch Boost)
  profile [NAME]         Profile anzeigen / umschalten (bleibt nach Neustart)
  json                   Zustand als JSON (für das Panel-Widget)

Automatik (Profil nach Uhrzeit / Programm, erste passende Regel gewinnt):
  automation [on|off]    Anzeigen / ein- / ausschalten
  rules                  Regeln anzeigen (▶ = greift gerade)
  rule add time VON BIS PROFIL [TAGE]
                         z. B. rule add time 22:00 07:00 leise mon-fri
  rule add program NAME PROFIL
                         z. B. rule add program cs2 gaming · *.exe · @steam
  rule del|up|down NR    Regel löschen / Priorität ändern

Optionen:
  -c, --config PFAD      Config-Datei (Standard {cfg})
  -n, --dry-run          Nur rechnen, nichts schreiben
",
        ver = env!("CARGO_PKG_VERSION"),
        cfg = DEFAULT_CONFIG
    );
}

fn main() -> ExitCode {
    let mut cfg_path = DEFAULT_CONFIG.to_string();
    let mut dry = false;
    let mut rest: Vec<String> = Vec::new();
    let mut it = std::env::args().skip(1);
    while let Some(a) = it.next() {
        match a.as_str() {
            "-c" | "--config" => match it.next() {
                Some(p) => cfg_path = p,
                None => {
                    usage();
                    return ExitCode::from(2);
                }
            },
            "-n" | "--dry-run" => dry = true,
            "-h" | "--help" | "help" => {
                usage();
                return ExitCode::SUCCESS;
            }
            "-V" | "--version" => {
                println!("fanctl {}", env!("CARGO_PKG_VERSION"));
                return ExitCode::SUCCESS;
            }
            _ => rest.push(a),
        }
    }

    let cmd = rest.first().map(String::as_str).unwrap_or("status");
    let res = match cmd {
        "detect" => hwmon::detect(),
        "check" => config::load(&cfg_path).and_then(|c| daemon::check(c)),
        "run" => config::load(&cfg_path).and_then(|c| daemon::run(c, dry)),
        "calibrate" => config::load(&cfg_path)
            .and_then(|c| calibrate::run(&c, rest.get(1).map(String::as_str))),
        "restore" => daemon::restore_from_state(),
        "status" | "boost" | "set" | "auto" | "ping" | "profile" | "profiles" | "json" | "automation" | "rule" | "rules" => {
            if rest.is_empty() {
                rest.push("status".into());
            }
            ipc::client(&rest)
        }
        _ => {
            usage();
            return ExitCode::from(2);
        }
    };
    match res {
        Ok(()) => ExitCode::SUCCESS,
        Err(e) => {
            eprintln!("fanctl: {e}");
            ExitCode::FAILURE
        }
    }
}
