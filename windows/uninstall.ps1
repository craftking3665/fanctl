# Entfernt fanctl vollständig. Die Lüfter gehen dabei zurück an BIOS und Grafiktreiber.
param([switch]$Elevated)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
$app = Join-Path $env:ProgramFiles 'fanctl'
$data = Join-Path $env:ProgramData 'fanctl'

if (-not $Elevated) {
    if ([Windows.Forms.MessageBox]::Show('Lüftersteuerung (fanctl) mit allen Einstellungen entfernen?', 'Lüfter', 'YesNo', 'Question') -ne 'Yes') { exit }
    # Run a copy: the original sits in the folder that is about to be deleted.
    $copy = Join-Path ([IO.Path]::GetTempPath()) 'fanctl-uninstall.ps1'
    Copy-Item $PSCommandPath $copy -Force
    try { Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$copy`" -Elevated" -Verb RunAs -Wait } catch { }
    Remove-Item $copy -ErrorAction SilentlyContinue
    exit
}

try {
    if (Get-Service fanctl -ErrorAction SilentlyContinue) {
        Stop-Service fanctl
        # Normally there is nothing left to hand back; if there is and it fails, keep everything.
        & "$app\fanctl.exe" restore | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Die Lüfter konnten nicht an BIOS/Treiber zurückgegeben werden. Bitte den PC neu starten und es noch einmal versuchen.' }
        & "$env:SystemRoot\System32\sc.exe" delete fanctl | Out-Null
    }
    Get-Process fanctl-tray -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq "$app\fanctl-tray.exe" } | Stop-Process -Force
    Start-Sleep -Milliseconds 500

    Remove-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'Lüfter' -ErrorAction SilentlyContinue
    Remove-Item "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Lüfter.lnk" -ErrorAction SilentlyContinue
    $envKey = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment', $true)
    $path = $envKey.GetValue('Path', '', 'DoNotExpandEnvironmentNames')
    $envKey.SetValue('Path', (($path -split ';' | Where-Object { $_ -ne $app }) -join ';'), 'ExpandString')
    $envKey.Close()
    Remove-Item 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\fanctl' -ErrorAction SilentlyContinue
    foreach ($d in $app, $data) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
    [void][Windows.Forms.MessageBox]::Show("Entfernt. Die Lüfter regelt wieder das BIOS.`n`nDer Treiber PawnIO ist noch da, weil ihn auch andere Programme benutzen können. Er lässt sich unter Einstellungen > Apps > Installierte Apps entfernen.", 'Lüfter', 'OK', 'Information')
}
catch { [void][Windows.Forms.MessageBox]::Show("$_", 'Lüfter', 'OK', 'Error') }
