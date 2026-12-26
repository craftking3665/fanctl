# Installiert fanctl: Programm, Dienst, Symbol neben der Uhr, ein Startmenü-Eintrag "Lüfter".
# Der Treiber PawnIO muss schon installiert sein (siehe ANLEITUNG.md).
# Erneut ausführen = aktualisieren; Einstellungen in C:\ProgramData\fanctl bleiben erhalten.
param([switch]$Elevated, [string]$Log)
$ErrorActionPreference = 'Stop'
$app = Join-Path $env:ProgramFiles 'fanctl'
$data = Join-Path $env:ProgramData 'fanctl'
$tray = Join-Path $app 'fanctl-tray.exe'

if (-not $Elevated) {
    # Only the part below needs admin rights; the tray program must start without them.
    $Log = [IO.Path]::GetTempFileName()
    $a = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$PSCommandPath`" -Elevated -Log `"$Log`""
    try { $p = Start-Process powershell.exe -ArgumentList $a -Verb RunAs -PassThru -Wait }
    catch { Remove-Item $Log; throw 'Abgebrochen: ohne Administratorrechte geht die Installation nicht.' }
    Get-Content $Log -Encoding UTF8
    Remove-Item $Log
    if ($p.ExitCode -ne 0) { exit 1 }
    Start-Process $tray -ArgumentList '--tray'

    # Windows hides new icons behind the arrow. Show this one (only this one) next to the clock.
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 500
        $k = Get-ChildItem 'HKCU:\Control Panel\NotifyIconSettings' -ErrorAction SilentlyContinue | Where-Object { $_.GetValue('ExecutablePath') -like '*\fanctl\fanctl-tray.exe' }
        if ($k) { $k | ForEach-Object { Set-ItemProperty $_.PSPath -Name IsPromoted -Value 1 -Type DWord }; break }
    }
    exit 0
}

function Write-Note([string]$Text) { [IO.File]::AppendAllText($Log, $Text + "`r`n") }
function Invoke-Sc { $r = & "$env:SystemRoot\System32\sc.exe" $args; if ($LASTEXITCODE -ne 0) { throw "sc $args`: $r" } }

try {
    foreach ($f in 'fanctl.exe', 'fanctl-tray.exe') { if (-not (Test-Path "$PSScriptRoot\bin\$f")) { throw "bin\$f fehlt – zuerst build.ps1 ausführen" } }

    # An older version: stopping the service hands the fans back to BIOS and graphics driver.
    if (Get-Service fanctl -ErrorAction SilentlyContinue) { Stop-Service fanctl }
    Get-Process fanctl-tray -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $tray } | Stop-Process -Force
    Start-Sleep -Milliseconds 300

    New-Item -ItemType Directory -Force $app, $data | Out-Null
    Copy-Item "$PSScriptRoot\bin\fanctl.exe", "$PSScriptRoot\bin\fanctl-tray.exe", "$PSScriptRoot\pawnio\LpcIO.bin", "$PSScriptRoot\pawnio\IntelMSR.bin", "$PSScriptRoot\pawnio\COPYING.txt",
        "$PSScriptRoot\uninstall.ps1", "$PSScriptRoot\LICENSE", "$PSScriptRoot\ANLEITUNG.md" $app -Force

    # Settings: everyone may read, only administrators and the service may change them.
    & "$env:SystemRoot\System32\icacls.exe" $data /setowner '*S-1-5-32-544' /T /Q | Out-Null
    & "$env:SystemRoot\System32\icacls.exe" $data /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' /Q | Out-Null
    if (-not (Test-Path "$data\fanctl.toml")) { Copy-Item "$PSScriptRoot\dist\fanctl.toml" "$data\fanctl.toml" }

    # Service. After a crash Windows starts it again, and the first thing it does is hand the fans back.
    $cmd = "`"$app\fanctl.exe`" run"
    if (Get-Service fanctl -ErrorAction SilentlyContinue) { Invoke-Sc config fanctl binPath= $cmd start= auto | Out-Null }
    else { New-Service -Name fanctl -BinaryPathName $cmd -DisplayName 'Lüftersteuerung (fanctl)' -Description 'Regelt CPU-, Gehäuse- und Grafikkartenlüfter nach Temperatur.' -StartupType Automatic | Out-Null }
    Invoke-Sc failure fanctl reset= 3600 actions= restart/1000/restart/2000/restart/30000 | Out-Null
    Invoke-Sc failureflag fanctl 1 | Out-Null

    # 'fanctl' as a command in every new terminal
    $envKey = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment', $true)
    $path = $envKey.GetValue('Path', '', 'DoNotExpandEnvironmentNames')
    if (($path -split ';') -notcontains $app) {
        $envKey.SetValue('Path', $path.TrimEnd(';') + ';' + $app, 'ExpandString')
        [Environment]::SetEnvironmentVariable('fanctl_tmp', $null, 'User') # tells running programs about the change
    }
    $envKey.Close()

    # One Start menu entry, one autostart entry (the icon next to the clock)
    $lnk = (New-Object -ComObject WScript.Shell).CreateShortcut("$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Lüfter.lnk")
    $lnk.TargetPath = $tray
    $lnk.Description = 'Lüfter und Temperaturen'
    $lnk.Save()
    Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'Lüfter' -Value "`"$tray`" --tray"

    # Entry under Settings > Apps > Installed apps
    $u = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\fanctl'
    New-Item $u -Force | Out-Null
    $size = [int]((Get-ChildItem $app | Measure-Object Length -Sum).Sum / 1KB)
    @{ DisplayName = 'Lüfter (fanctl)'; DisplayVersion = '0.1.0'; Publisher = 'fanctl für Windows'; DisplayIcon = $tray; InstallLocation = $app
       UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$app\uninstall.ps1`"" }.GetEnumerator() | ForEach-Object { Set-ItemProperty $u -Name $_.Key -Value $_.Value }
    @{ EstimatedSize = $size; NoModify = 1; NoRepair = 1 }.GetEnumerator() | ForEach-Object { Set-ItemProperty $u -Name $_.Key -Value $_.Value -Type DWord }

    Start-Service fanctl
    Write-Note 'fanctl ist installiert und läuft.'
}
catch { Write-Note "Fehler: $_"; exit 1 }
