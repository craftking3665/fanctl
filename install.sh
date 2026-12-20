#!/usr/bin/env bash
# Baut fanctl und installiert Binary, Config, systemd-Service und Modul-Autoload.
set -euo pipefail
cd "$(dirname "$0")"

if ! modinfo nct6687 &>/dev/null; then
    echo "⚠ Treiber 'nct6687' fehlt. Zuerst:  paru -S nct6687d-dkms-git"
    echo "  (danach dieses Skript erneut ausführen; GPU-Steuerung ginge auch ohne)"
    read -rp "Trotzdem nur mit GPU-Steuerung fortfahren? [j/N] " a
    [[ $a == [jJ] ]] || exit 1
fi

cargo build --release
sudo install -Dm755 target/release/fanctl /usr/local/bin/fanctl
if [[ -e /etc/fanctl.toml ]]; then
    echo "/etc/fanctl.toml existiert – nicht überschrieben (Vorlage: dist/fanctl.toml)"
else
    sudo install -Dm644 dist/fanctl.toml /etc/fanctl.toml
fi
sudo install -Dm644 dist/fanctl.service /etc/systemd/system/fanctl.service
echo nct6687 | sudo tee /etc/modules-load.d/nct6687.conf >/dev/null
sudo modprobe nct6687 2>/dev/null || true
sudo systemctl daemon-reload
sudo systemctl try-restart fanctl

# Panel-Widget (für den eigenen Benutzer, ohne sudo)
if command -v kpackagetool6 &>/dev/null; then
    kpackagetool6 -t Plasma/Applet -u plasmoid/local.fanctl.panel 2>/dev/null \
        || kpackagetool6 -t Plasma/Applet -i plasmoid/local.fanctl.panel
fi

cat <<'MSG'

Installiert. Nächste Schritte:
  1. fanctl detect                 # Lüfter sichtbar? (nct6687 + pwm1..)
  2. sudo fanctl calibrate         # ~5 min, misst jeden Lüfter aus
  3. sudoedit /etc/fanctl.toml     # pwm/tach/min/start aus dem Ergebnis eintragen
  4. fanctl check                  # Config prüfen
  5. sudo systemctl enable --now fanctl
  6. Panel: Rechtsklick → Widgets hinzufügen → "Lüftersteuerung"
  7. fanctl status / fanctl profile / fanctl boost
MSG
