# Lüfter (fanctl für Windows)

Regelt CPU-, Gehäuse- und Grafikkartenlüfter nach Temperatur. Umsetzung von
[craftking3665/fanctl](https://github.com/craftking3665/fanctl) (Linux) für Windows, eingestellt auf
einen PC mit MSI H510M-A PRO, i9-10900F und RTX 2060.

## Benutzen

Neben der Uhr steht die CPU-Temperatur als Zahl.

- **Linksklick:** Fenster mit Profilen, Boost, Regeln, Temperaturen und Drehzahlen
- **Mittelklick:** 30 Sekunden alle Lüfter auf 100 %
- **Rechtsklick:** Menü, dort auch „Beenden“. Das schließt nur das Symbol, die Regelung läuft weiter.

Ist das Symbol weg, holt es der Startmenü-Eintrag **Lüfter** zurück.

| Farbe der Zahl | Bedeutung |
|---|---|
| Weiß (schwarz bei heller Taskleiste) | alles normal |
| Gelb | Boost oder Profil „Maximum“ |
| Rot | etwas ist zu heiß, alle Lüfter laufen auf 100 % |
| Grauer Lüfter statt Zahl | der Dienst läuft nicht, BIOS und Grafiktreiber regeln selbst |

**Profile:** Ausgewogen, Leise, Gaming, CPU-Volllast, Maximum.

**Automatik:** Läuft ein Steam-Spiel, gilt „Gaming“. Von 23 bis 7 Uhr gilt sonst „Leise“. Die Regeln
änderst du im Fenster unter „Automatik-Regeln“. Klickst du ein Profil an, während eine Regel aktiv ist,
pausiert die Automatik, bis du sie oben wieder einschaltest.

## Sicherheit

- CPU ab 92 °C, Grafikkarte ab 87 °C, SSD ab 76 °C, Spannungswandler ab 105 °C, Chipsatz ab 90 °C oder
  Mainboard ab 70 °C: alle Lüfter sofort 100 %.
- Der CPU-Lüfter läuft nie unter 20 %, der Gehäuselüfter nie unter 30 %, die Grafikkarte nie unter 41 %.
- Fällt ein Sensor aus: betroffene Lüfter sofort 100 %, nach 10 Sekunden übernimmt BIOS oder Grafiktreiber.
- Wird der Dienst beendet, der PC heruntergefahren oder schlafen gelegt: BIOS und Grafiktreiber übernehmen.
- Stürzt der Dienst ab, startet Windows ihn nach einer Sekunde neu. So lange bleibt die letzte Drehzahl.

## Befehle (nur wenn du willst)

In einem Terminal, ohne Adminrechte:

```powershell
fanctl status
fanctl boost 60
fanctl set sys1 50 600
fanctl auto
fanctl profile gaming
fanctl rule add program blender fullload
fanctl help
```

Die Lüfter heißen `cpu`, `sys1` (Gehäuse) und `gpu`. Kurven und Grenzwerte stehen in
`C:\ProgramData\fanctl\fanctl.toml` (nur als Administrator änderbar, danach `Restart-Service fanctl`).
Meldungen stehen in `C:\ProgramData\fanctl\fanctl.log`.

## Was ist installiert

- Programm in `C:\Program Files\fanctl`, Einstellungen in `C:\ProgramData\fanctl`
- Dienst „Lüftersteuerung (fanctl)“ und das Symbol neben der Uhr, beide starten mit Windows
- Treiber **PawnIO** 2.2.0 von namazso, von Microsoft signiert. Ohne ihn kommt unter Windows kein Programm
  an die Mainboard-Lüfter. Er wird auch von FanControl benutzt.

**Entfernen:** Einstellungen → Apps → Installierte Apps → „Lüfter (fanctl)“, danach dort auch „PawnIO“.

**Neu installieren oder aktualisieren** (im Ordner mit diesen Dateien):

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

Vorher den Treiber PawnIO von [pawnio.eu](https://pawnio.eu) installieren.

## Unterschiede zum Original

| Original (Linux) | Hier (Windows) |
|---|---|
| Kernel-Treiber `nct6687`, `coretemp` | Treiber PawnIO, gleiche Sensoren und Namen |
| Fenster in der KDE-Leiste mit Lüfter-Bild und Zahl | Symbol neben der Uhr, dort passt nur die Zahl hin |
| Sensor fällt aus: dauerhaft 100 % | nach 10 Sekunden übernimmt BIOS oder Grafiktreiber |
| Lüfter bleiben im Ruhezustand unter Kontrolle | BIOS und Grafiktreiber übernehmen vor dem Schlafen |
| Kalibrieren misst alle Lüfter bis 0 % | CPU-Lüfter und Pumpe nur bis 20 % |
| Regel `*.exe` = Windows-Spiel | gesperrt, würde hier auf jedes Programm passen |

## Grenzen

- Nur drei Lüfter sind steuerbar: CPU, Gehäuse (SYS_FAN1), Grafikkarte. SYS_FAN2 ist leer.
- Läuft gleichzeitig FanControl, MSI Center oder Afterburner mit eigener Lüfterkurve, streiten sich die Programme.
- **Anti-Cheat:** Zu PawnIO und BattlEye (Siege) waren keine Probleme zu finden. Eine Garantie ist das nicht.
  Meldet ein Spiel den Treiber, fanctl und PawnIO wie oben entfernen.
- **Intelligente App-Steuerung:** Ist sie in Windows eingeschaltet, kann sie dieses selbst gebaute Programm
  blockieren. Dann regelt das BIOS die Lüfter.

Lizenz: MIT, siehe `LICENSE`.
