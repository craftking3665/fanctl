# fanctl for Windows

A port of fanctl to Windows with the same features, commands, profiles and config format:
a Windows service, the `fanctl` command and an icon next to the clock that shows the CPU temperature.
The interface is in German. German guide: [ANLEITUNG.md](ANLEITUNG.md).

<img src="../docs/widget-windows.png" width="440" alt="fanctl popup on Windows with profiles, automation rules, temperatures and fan speeds">

> [!IMPORTANT]
> **AI-generated**, like the rest of this project (Claude by Anthropic, via Claude Code), and tested on a single
> machine (MSI H510M-A PRO, i9-10900F, RTX 2060, Windows 11). Not audited by a human expert. Use it at your own risk
> and watch your temperatures after installing.

## Requirements

- 64-bit Windows 11 and the .NET Framework 4.8 that comes with it. The C# compiler is part of Windows, no SDK needed.
- [PawnIO](https://pawnio.eu), a signed kernel driver, for mainboard fans and CPU temperature.
- Mainboard fans: a Nuvoton **NCT6687D** (many MSI boards). CPU temperature: Intel. GPU: NVIDIA.
  Other chips are not supported yet.

## Install

1. Install PawnIO.
2. Adjust [`dist/fanctl.toml`](dist/fanctl.toml) to your PC. It is the config of the reference machine.
3. In this folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

`bin\fanctl.exe detect` (as administrator) lists all sensors and fans. `bin\fanctl.exe -c dist\fanctl.toml run --dry-run`
computes everything without writing to a fan.

Installed are the program in `C:\Program Files\fanctl`, the config in `C:\ProgramData\fanctl`, the service `fanctl`,
one Start menu entry, one autostart entry for the icon, and an entry in `PATH`.
Remove it under *Settings > Apps > Installed apps*. PawnIO has its own entry there.

## Using it

- **Left click:** profiles, boost, automation rules, temperatures and fan speeds
- **Middle click:** 30 s boost
- **Right click:** menu
- `fanctl help` lists all commands. They work without admin rights.

## Differences from the Linux version

| Linux | Windows |
|---|---|
| Kernel drivers `nct6687` and `coretemp` | PawnIO modules, same chip and sensor names |
| Unix socket | Named pipe `\\.\pipe\fanctl`, local only |
| Failing sensor: 100 % | 100 % at once, after 10 s BIOS / driver take over until the sensor is back |
| Keeps control during suspend | Hands the fans back before sleep, takes them again afterwards |
| `kill -9`: `ExecStopPost` restores | Windows restarts the service after 1 s, which hands the fans back first |
| Calibration measures down to 0 % | CPU fan and pump (channels 1 and 2) never below 20 % |
| Rule `*.exe` = any Windows game | Rejected, it would match every program |

## Tested and not tested

Tested on the reference machine: reading all sensors, controlling CPU, case and GPU fan, handing them back after
Ctrl+C, a killed process (`restore`), a killed service and a stopped service, and the popup.

Only tested with simulated hardware: failing sensors and critical temperatures.

**Not tested yet:** `calibrate` on real hardware, sleep and reboot, uninstalling, games with kernel anti-cheat
while PawnIO is loaded. Self-built programs are unsigned, so Smart App Control may block them.

## License

[MIT](../LICENSE). `pawnio/LpcIO.bin` and `pawnio/IntelMSR.bin` are unmodified modules from
[PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) 0.2.12 under the LGPL 2.1, see [LICENSE](LICENSE).
