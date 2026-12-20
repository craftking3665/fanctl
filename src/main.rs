//! fanctl – fan control for hwmon PWM chips (e.g. Nuvoton NCT6687D) + NVIDIA GPUs.
//!
//! A single thread, no dependencies. Each tick (default 1 s) reads a few sysfs
//! files with `pread` (handles stay open) and writes PWM values only when they
//! change. Between ticks the process sleeps in `recv` on the control socket and
//! wakes up immediately when a command arrives.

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
        "fanctl {ver} – fan control

Usage: fanctl [-c CONFIG] COMMAND

Daemon / setup:
  detect                 Show detected chips, sensors, fans and GPUs
  check                  Validate the config and evaluate it once (writes nothing)
  run [--dry-run]        Start the control daemon (root; --dry-run writes nothing)
  calibrate [CHANNEL]    Measure fans: mapping, max RPM, stop/start PWM (root)
  restore                Hand control back to BIOS/driver (for ExecStopPost)

Control (talks to the running daemon):
  status                 Temperatures, fans, mode
  boost [SEC|off]        All fans to 100 % (default 30 s, 0 = until 'auto')
  set FAN|all PERCENT [SEC]
                         Pin a fan to a fixed duty (optionally for a while)
  auto [FAN|all]         Back to curves (also ends a boost)
  profile [NAME]         List / switch profiles (persists across reboots)
  json [brief]           State as JSON (for the panel widget)

Automation (profile by time of day / program, first matching rule wins):
  automation [on|off]    Show / enable / disable
  rules                  List rules (▶ = currently matching)
  rule add time FROM TO PROFILE [DAYS]
                         e.g. rule add time 22:00 07:00 quiet mon-fri
  rule add program NAME PROFILE
                         e.g. rule add program cs2 gaming · *.exe · @steam
  rule del|up|down N     Delete a rule / change its priority

Options:
  -c, --config PATH      Config file (default {cfg})
  -n, --dry-run          Compute only, write nothing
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
