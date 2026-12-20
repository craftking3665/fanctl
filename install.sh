#!/usr/bin/env bash
# Builds fanctl and installs the binary, config, systemd service, module autoload and widget.
set -euo pipefail
cd "$(dirname "$0")"

if ! modinfo nct6687 &>/dev/null && ! ls /sys/class/hwmon/*/pwm1 &>/dev/null; then
    echo "⚠ No mainboard PWM channels found and no 'nct6687' driver installed."
    echo "  MSI boards with a Nuvoton NCT6687D need https://github.com/Fred78290/nct6687d"
    echo "  (on Arch: paru -S nct6687d-dkms-git). GPU control works without it."
    read -rp "Continue anyway? [y/N] " a
    [[ $a == [yY] ]] || exit 1
fi

cargo build --release
sudo install -Dm755 target/release/fanctl /usr/local/bin/fanctl
if [[ -e /etc/fanctl.toml ]]; then
    echo "/etc/fanctl.toml exists – not overwritten (template: dist/fanctl.toml)"
else
    sudo install -Dm644 dist/fanctl.toml /etc/fanctl.toml
fi
sudo install -Dm644 dist/fanctl.service /etc/systemd/system/fanctl.service
if modinfo nct6687 &>/dev/null; then
    echo nct6687 | sudo tee /etc/modules-load.d/nct6687.conf >/dev/null
    sudo modprobe nct6687 2>/dev/null || true
fi
sudo systemctl daemon-reload
sudo systemctl try-restart fanctl

# Panel widget (for your own user, no sudo)
if command -v kpackagetool6 &>/dev/null; then
    kpackagetool6 -t Plasma/Applet -u plasmoid/local.fanctl.panel 2>/dev/null \
        || kpackagetool6 -t Plasma/Applet -i plasmoid/local.fanctl.panel
fi

cat <<'MSG'

Installed. Next steps:
  1. fanctl detect                 # fans visible? (hwmon chip with pwm1..)
  2. sudo fanctl calibrate         # measures every fan, ~1.5 min per fan
  3. sudoedit /etc/fanctl.toml     # enter pwm/tach/min/start from the result
  4. fanctl check                  # validate the config
  5. sudo systemctl enable --now fanctl
  6. Panel: right-click → Add Widgets… → "Fan Control"
  7. fanctl status / fanctl profile / fanctl boost
MSG
