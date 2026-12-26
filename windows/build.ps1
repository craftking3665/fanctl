# Baut fanctl.exe und fanctl-tray.exe nach .\bin. Der C#-Compiler ist Teil von Windows,
# es muss nichts installiert werden.   .\build.ps1 -Test  führt auch die Tests aus.
param([switch]$Test)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$bin = Join-Path $root 'bin'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
New-Item -ItemType Directory -Force $bin | Out-Null

function Invoke-Compiler([string[]]$Options) {
    & $csc /nologo /platform:x64 /optimize+ /warn:4 /codepage:65001 $Options
    if ($LASTEXITCODE -ne 0) { throw "Kompilieren fehlgeschlagen ($LASTEXITCODE)" }
}

$core = Get-ChildItem "$root\src\*.cs" | ForEach-Object FullName
$tray = "$root\src\Ipc.cs", "$root\src\Util.cs", "$root\src\Config.cs", "$root\src-tray\Tray.cs"
$icon = "/win32icon:$root\dist\fanctl.ico"
Invoke-Compiler (@("/out:$bin\fanctl.exe", $icon, '/r:System.ServiceProcess.dll') + $core)
Invoke-Compiler (@("/out:$bin\fanctl-tray.exe", $icon, '/target:winexe', "/win32manifest:$root\src-tray\app.manifest") + $tray)
Copy-Item "$root\pawnio\*.bin" $bin # modules of the PawnIO driver, loaded from the program's folder
"Fertig: $bin"

if ($Test) {
    $exe = Join-Path ([IO.Path]::GetTempPath()) 'fanctl-tests.exe'
    Invoke-Compiler (@("/out:$exe", '/main:Fanctl.Tests', '/r:System.ServiceProcess.dll') + $core + "$root\tests\Tests.cs")
    # The groups do not depend on each other: run them side by side.
    $groups = 'TestConfig TestAuto TestRules TestDry', 'TestControl', 'TestFailures', 'TestPipe'
    $runs = foreach ($g in $groups) {
        $log = [IO.Path]::GetTempFileName()
        $proc = Start-Process $exe -ArgumentList "`"$root\dist\fanctl.toml`" $g" -NoNewWindow -PassThru -RedirectStandardOutput $log
        $null = $proc.Handle # keeps the exit code readable
        @{ P = $proc; Log = $log }
    }
    $bad = 0
    foreach ($r in $runs) { $r.P.WaitForExit(); Get-Content $r.Log -Encoding UTF8; Remove-Item $r.Log; if ($r.P.ExitCode -ne 0) { $bad++ } }
    Remove-Item $exe
    if ($bad) { throw "$bad Testgruppe(n) mit Fehlern" }
    'Alle Tests bestanden'
}
