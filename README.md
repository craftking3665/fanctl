<div align="center">

<img src="docs/logo.svg" width="96" alt="fanctl logo">

# fanctl

**A tiny, zero-dependency fan control daemon for Linux, written in Rust.**
Per-fan curves, switchable profiles, time & program automation, and a KDE Plasma panel widget.

![Rust](https://img.shields.io/badge/Rust-no_dependencies-b7410e?logo=rust&logoColor=white)
![Linux](https://img.shields.io/badge/Linux-hwmon_%2B_NVML-333?logo=linux&logoColor=white)
![KDE Plasma 6](https://img.shields.io/badge/KDE_Plasma_6-widget-1d99f3?logo=kde&logoColor=white)
![CPU](https://img.shields.io/badge/CPU-%3C0.15%25_of_one_core-2ea44f)
![License: MIT](https://img.shields.io/badge/License-MIT-blue)

<img src="docs/widget.png" width="440" alt="fanctl panel widget showing profiles, automation rules, temperatures and fan speeds">

</div>

> [!IMPORTANT]
> **AI-generated project.** fanctl – the Rust code, the Plasma widget, the configuration and this README – was written by an AI (Claude by Anthropic, via Claude Code) at the request of the repository owner, and tested on a single machine (MSI H510M-A PRO, i9-10900F, RTX 2060).
> It has not been audited by a human expert. Fan control directly affects hardware temperatures: read the [Safety](#safety) section, watch your temperatures after installing, and use it at your own risk.

> [!NOTE]
> **Windows:** a port with the same features lives in [`windows/`](windows/README.md).

---

## Highlights

| | |
|---|---|
| 🌀 **Every fan on its own** | Each fan gets its own curves for any number of sensors. The hottest demand wins. |
| 🎛️ **Profiles** | Balanced, Quiet, Gaming, CPU Full Load, Maximum: switch with one click, persisted across reboots. |
| ⏰ **Automation** | Pick profiles by time of day (`23:00–07:00 → Quiet`) or by running program (`cs2 → Gaming`, any Steam game, `*.exe`). |
| 🚀 **Boost** | All fans to 100 % for 30 s, 5 min or until you stop it, by middle-clicking the widget. |
| 🎮 **NVIDIA GPUs** | GPU temperature and fan control through NVML, loaded at runtime (no build dependency). |
| 📏 **Calibration** | Measures every fan: which header drives which fan, min RPM, stop and restart duty. |
| 🛡️ **Fail-safe** | Critical temperature or a failing sensor → 100 %. On exit or crash the BIOS / driver takes over again. |
| 🪶 **Featherweight** | ~600 KB binary, no crates, one thread, ~3 MB RAM (plus NVIDIA's library if used). |

## Contents

- [Quick start](#quick-start)
- [The panel widget](#the-panel-widget)
- [Profiles](#profiles)
- [Automation](#automation)
- [Configuration](#configuration)
- [Command line](#command-line)
- [How it works](#how-it-works)
- [Safety](#safety)
- [Performance](#performance)
- [Troubleshooting](#troubleshooting)

## Quick start

> [!NOTE]
> fanctl talks to any Linux **hwmon** chip with PWM outputs and to **NVIDIA** GPUs via NVML.
> It was built and tuned on an MSI H510M-A PRO (Nuvoton NCT6687D), Core i9-10900F and RTX 2060.
> The shipped [`dist/fanctl.toml`](dist/fanctl.toml) is that machine's config; use it as a starting point.

**1. Make your fans visible.** Run `fanctl detect` (or `sensors`) after building. If no PWM channels
show up, your board needs a driver. For MSI boards with a Nuvoton NCT6687D, that's the
[nct6687d](https://github.com/Fred78290/nct6687d) driver (on Arch: `nct6687d-dkms-git` from the AUR).

**2. Build and install.**

```bash
git clone https://github.com/craftking3665/fanctl.git
cd fanctl
./install.sh
```

This builds a release binary and installs it to `/usr/local/bin`, plus `/etc/fanctl.toml`
(only if it doesn't exist yet), a systemd service and the Plasma widget for your user.

**3. Calibrate.**

```bash
sudo fanctl calibrate        # all channels, ~1.5 min per fan (Ctrl+C restores everything)
```

It prints ready-made `[fan.…]` blocks. Copy `pwm`, `tach`, `min` and `start` into `/etc/fanctl.toml`
and delete fans you don't have.

**4. Start.**

```bash
fanctl check                          # validate the config and evaluate it once
sudo systemctl enable --now fanctl
```

Then add **Fan Control** to your panel: right-click the panel → *Add Widgets…*.

<details>
<summary><b>Try it without root first</b></summary>

```bash
cargo build --release
FANCTL_SOCKET=$XDG_RUNTIME_DIR/fanctl.sock STATE_DIRECTORY=/tmp/fanctl \
  ./target/release/fanctl -c dist/fanctl.toml run --dry-run
```

The dry run reads all sensors and computes every curve live, but never writes to a fan.
All client commands (`status`, `boost`, `profile`, …) work against it from a second terminal.
</details>

## The panel widget

- **In the panel:** fan icon + CPU temperature. The icon turns yellow during boost or in the Maximum profile and red at a critical temperature.
- **Click:** automation switch, profiles, boost buttons, rule editor, all temperatures and fan speeds.
- **Middle click:** 30 s boost.
- **Cheap to run:** while collapsed it only asks for temperatures and the profile every 5 s (~0.1 ms per request). Fan speeds are only read while the popup is open.

## Profiles

Profiles live in the config as `[profile.ID]` and only override what they mention. The calibrated `min` is a floor no profile can go below, and the critical limits apply in every profile.

| Profile | ID | For | What it does |
|---|---|---|---|
| **Balanced** | `standard` | Everyday use | The calibrated base curves: quiet at idle, cools quickly under load. |
| **Quiet** | `quiet` | Office, movies, night | CPU fan stays at its minimum up to ~60 °C, slow ramps ignore short load spikes. |
| **Gaming** | `gaming` | Games | Keeps the GPU below ~72 °C so it holds its boost clock. The case fan follows the GPU. |
| **CPU Full Load** | `fullload` | Compiling, rendering | Aggressive CPU cooling from 60 °C, 100 % from 80 °C. |
| **Maximum** | `max` | Benchmarks, heat waves | All fans at 100 % permanently. |

```bash
fanctl profile            # list, ▶ = active
fanctl profile gaming     # switch (persisted in /var/lib/fanctl/profile)
```

## Automation

The automation picks the profile for you. Set it up in the widget (*Automation* switch and *Automation rules*) or on the command line, without `sudo`:

```bash
fanctl rules                                     # ▶ = currently matching
fanctl rule add time 22:00 07:00 quiet           # every night (spans midnight)
fanctl rule add time 08:00 17:00 standard mon-fri
fanctl rule add program cs2 gaming               # process name as in System Monitor
fanctl rule add program '*.exe' gaming           # Windows games under Wine / Proton
fanctl rule add program @steam gaming            # any Steam game
fanctl rule up 3 | rule down 3 | rule del 3      # reorder / delete
fanctl automation off | on
```

- **The first matching rule wins.** Without a match, the profile you picked by hand applies.
- **Program rules linger for 20 s** after the program exits, so loading screens and launcher restarts don't make the fans flip-flop.
- **Picking a profile by hand pauses the automation** while a rule is active, so your click always wins. The switch turns it back on.
- **Days:** `mon-fri`, `sat-sun`, `mon,wed,fri`, …
- Rules are stored in `/var/lib/fanctl/automation.toml`. The defaults are *Steam game → Gaming* and *23:00–07:00 → Quiet*.
- The process scan runs every 5 s and costs ~0.3 ms. Process names are cached.

## Configuration

`/etc/fanctl.toml`. A trimmed example:

```toml
[daemon]
interval_ms = 1000       # control loop
socket_group = "wheel"   # members may use the client commands without sudo

[sensor.cpu]
chip = "coretemp"
label = "Package id 0"
smoothing = 0.3          # EMA: ignore 1-second spikes
critical = 92            # all fans → 100 %, unsmoothed

[sensor.gpu]
source = "nvml"
poll_ms = 2000
critical = 87

[fan.cpu]
chip = "nct6687"
pwm = 1
tach = 1
min = 20                 # from `fanctl calibrate`
start = 20
curve.cpu = [[40, 20], [55, 30], [65, 42], [72, 58], [80, 80], [86, 100]]

[fan.case]
chip = "nct6687"
pwm = 3
tach = 3
min = 30
start = 35
curve.cpu = [[45, 30], [70, 50], [85, 100]]
curve.gpu = [[50, 30], [70, 60], [80, 100]]   # highest curve wins

[profile.quiet]
label = "Quiet"
icon = "audio-volume-low-symbolic"
cpu.curve.cpu = [[60, 20], [75, 45], [85, 100]]
cpu.up_rate = 6
```

| Key | Meaning |
|---|---|
| `chip`, `label` / `input` | hwmon chip name and sensor label (or `tempN`). `source = "nvml"` for the GPU. |
| `smoothing`, `poll_ms` | EMA factor (0–1) and how often a slow sensor is read. |
| `critical` | Unsmoothed emergency threshold for all fans. |
| `pwm`, `tach` | hwmon `pwmN` / `fanN` index. |
| `min`, `max`, `start` | Duty limits in %, and the kick-start duty for fans that stop. |
| `curve.SENSOR` | `[temperature, duty]` points, linear in between. |
| `hysteresis`, `up_rate`, `down_rate` | °C before slowing down, %/s ramps. |

The complete, commented config for the reference machine is [`dist/fanctl.toml`](dist/fanctl.toml).

## Command line

```bash
fanctl detect                 # all hwmon chips, sensors, PWM channels and NVIDIA GPUs
fanctl check                  # validate the config, evaluate once
fanctl status                 # temperatures, fans and the reason for every duty
fanctl boost [SECONDS]        # all fans 100 % (default 30 s, 0 = until 'auto')
fanctl set FAN|all PCT [SEC]  # pin a fan
fanctl auto                   # back to curves
fanctl profile [ID]           # list / switch profiles
fanctl json [brief]           # machine-readable state (used by the widget)
journalctl -u fanctl -f       # log
```

## How it works

```mermaid
flowchart LR
    subgraph sensors[Sensors]
        CT[coretemp<br/>CPU]
        NCT[nct6687<br/>VRM · chipset · board]
        NV[NVMe]
        NVML1[NVML<br/>GPU]
    end
    sensors --> EMA[EMA smoothing<br/>per sensor]
    EMA --> CUR[curves of the<br/>active profile]
    AUTO[automation<br/>time · /proc scan] -->|picks| CUR
    CUR --> MAX[max per fan<br/>+ hysteresis + ramps]
    MAX --> PRIO{critical › boost ›<br/>manual › auto}
    PRIO --> PWM[hwmon pwmN]
    PRIO --> GPU[NVML fan]
    SOCK[(Unix socket<br/>/run/fanctl.sock)] <--> CLI[CLI / widget]
    SOCK --- PRIO
```

- **No dependencies:** sysfs files stay open and are read with `pread`; NVML is loaded with `dlopen`; the TOML subset parser, IPC and systemd notification are a few hundred lines of std Rust.
- **Write only on change:** a PWM write happens only when the duty moves by at least ~1 %.
- **Hot zone:** once a curve demands ≥ 80 %, fans jump there immediately instead of ramping, because a modern CPU can heat up by 20 °C in a few seconds.
- **Re-assert:** some BIOSes take control back after suspend; fanctl checks every 10 s (read-only) and takes it back.

## Safety

| Situation | fanctl does |
|---|---|
| A sensor reaches `critical` | **All** fans to 100 %, even during `set`, boost or the Maximum profile. |
| A sensor fails at runtime | The fans that depend on it go to 100 %. |
| Daemon stops, panics or crashes | PWM channels go back to BIOS control, the GPU back to the driver. |
| `kill -9` | `ExecStopPost=fanctl restore` restores from `/run/fanctl.state`. |
| Calibration | Aborts and sets 100 % if the CPU exceeds 85 °C. Ctrl+C restores the original state. |
| Profiles | Can never go below the calibrated `min`, so fans never stall. |

## Performance

Measured on the reference machine (i9-10900F, 6 sensors, 3 fans incl. the GPU):

| | |
|---|---|
| Daemon CPU time | **~75 ms per minute** (≈ 0.12 % of one core) |
| …without the NVIDIA GPU | practically 0 ms |
| RAM | ~3 MB, plus ~27 MB for NVIDIA's library when a GPU is used |
| Binary | ~600 KB, links only against the system C library |
| Widget request (collapsed) | 0.1 ms every 5 s |

Most of the remaining cost is NVML itself (a GPU temperature read costs ~0.4 ms, a GPU fan speed read ~2.5 ms), so fanctl polls the GPU every 2 s and its fan speed at most every 5 s.

## Troubleshooting

<details>
<summary><b>hwmon chip 'nct6687' not found</b></summary>

The driver is missing or not loaded: `sudo modprobe nct6687`, `journalctl -k | grep nct`.
`install.sh` adds it to `/etc/modules-load.d/` so it loads at boot.
</details>

<details>
<summary><b>A fan always spins at the same speed</b></summary>

The header is set to DC instead of PWM in the BIOS (or the other way round). `fanctl calibrate` warns about it. Change it in the BIOS under *Hardware Monitor*.
</details>

<details>
<summary><b>Values are ignored or jump back</b></summary>

Some driver versions need board-specific module parameters: `modinfo nct6687 | grep parm`, then set them in `/etc/modprobe.d/nct6687.conf`.
</details>

<details>
<summary><b>NVML: Insufficient Permissions / Driver/library version mismatch</b></summary>

The daemon must run as root (the service does). After an NVIDIA driver update, reboot. Until then the GPU stays with the driver and the case fans run without the GPU curve.
</details>

## Project layout

```
src/
  main.rs        CLI
  daemon.rs      control loop, profiles, IPC commands
  auto.rs        time & program automation
  config.rs      TOML subset parser + validation
  calibrate.rs   fan calibration
  hwmon.rs       sysfs access
  nvml.rs        NVIDIA (dlopen)
  ipc.rs         Unix socket client/server
  sig.rs         signal handling
dist/            config and systemd service
plasmoid/        KDE Plasma 6 widget (QML)
windows/         Windows port (C#): service, CLI and tray icon
```

## License

[MIT](LICENSE). Provided as is, without warranty: see the AI notice at the top.
