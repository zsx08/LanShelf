param([ValidateRange(8,259200)][int]$IdleSeconds=8)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/..").Path
$setup="$root\dist\windows\LanShelf-Setup-x64.exe"
$reg='HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\LanShelf.Desktop.x64_is1'
$run='HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if ((Test-Path $reg) -or (Get-ItemProperty $run -Name LanShelf -ErrorAction SilentlyContinue) -or
    (Test-Path "$env:LOCALAPPDATA\Programs\LanShelf") -or (Get-Process LanShelf.Windows -ErrorAction SilentlyContinue)) {
    throw 'Existing installation or session detected. Use a clean account.'
}
$work=New-Item -ItemType Directory -Path "$root\apps\windows\build\smoke-$([guid]::NewGuid().ToString('N'))"
$dest="$work\client"
$data="$work\profile"
function Invoke-SetupCheck([string]$file,[string[]]$options) {
    $process=Start-Process -WindowStyle Hidden -FilePath $file -ArgumentList $options -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "Installer returned $($process.ExitCode)" }
}
$opts=@('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/NOICONS','/TASKS=""',('/DIR="'+$dest+'"'))
$uninstall="$dest\unins000.exe"
try {
    $oldVersion="$root\dist\validation\windows-0.4.0"
    if (Test-Path "$oldVersion\LanShelf.Windows.exe") {
        $oldApp=Start-Process -WindowStyle Hidden -FilePath "$oldVersion\LanShelf.Windows.exe" -ArgumentList ('--data-dir "'+$data+'"') -PassThru
        try {
            for ($i=0;$i -lt 30 -and !(Test-Path "$data\shared\shared.sqlite3");$i++) { Start-Sleep -Milliseconds 500 }
            if ($oldApp.HasExited -or !(Test-Path "$data\shared\shared.sqlite3")) { throw 'Old client did not initialize' }
            $oldFingerprint=(Get-FileHash "$data\network\device.cer").Hash
        } finally {
            if (!$oldApp.HasExited) { $oldApp.Kill(); $oldApp.WaitForExit() }
        }
    }
    foreach ($pass in 1,2) {
        Invoke-SetupCheck $setup $opts
        if (!(Test-Path $uninstall) -or !(Test-Path $reg)) { throw 'Uninstaller missing' }
        foreach ($name in 'LanShelf.Windows.exe','LanShelf.Windows.dll','coreclr.dll','PresentationFramework.dll') {
            if ((Get-FileHash "$dest\$name").Hash -ne (Get-FileHash "$root\apps\windows\build\payload\$name").Hash) {
                throw "Installed file mismatch: $name"
            }
        }
        $app=Start-Process -WindowStyle Hidden -FilePath "$dest\LanShelf.Windows.exe" -ArgumentList ('--data-dir "'+$data+'"') -PassThru
        try {
            for ($i=0;$i -lt 30 -and !(Test-Path "$data\shared\shared.sqlite3");$i++) { Start-Sleep -Milliseconds 500 }
            Start-Sleep -Seconds 3
            $app.Refresh()
            if ($app.HasExited -or !$app.Responding -or !(Test-Path "$data\shared\shared.sqlite3")) { throw 'Startup failed' }
            $fingerprint=(Get-FileHash "$data\network\device.cer").Hash
            if ($pass -eq 2 -and $fingerprint -ne $first) { throw 'Identity lost on reinstall' }
            if ($oldFingerprint -and $fingerprint -ne $oldFingerprint) { throw 'Old profile identity changed' }
            if ($oldFingerprint -and $pass -eq 1) { "PASS 0.4.0 profile opened with original certificate" }
            $first=$fingerprint
            $start=$app.TotalProcessorTime
            $timer=[Diagnostics.Stopwatch]::StartNew()
            $duration=if ($pass -eq 1) { 8 } else { $IdleSeconds }
            $sample=0
            while ($sample -lt $duration) {
                $slice=[Math]::Min(60,$duration-$sample)
                Start-Sleep -Seconds $slice
                $sample+=$slice
                $app.Refresh()
                if ($app.HasExited -or !$app.Responding) { throw 'Idle failure' }
                if ($duration -gt 8) { "$sample s, $($app.WorkingSet64) working bytes, $($app.PrivateMemorySize64) private bytes, $($app.HandleCount) handles" }
            }
            $app.Refresh()
            $cpu=100*($app.TotalProcessorTime-$start).TotalSeconds/$timer.Elapsed.TotalSeconds/[Environment]::ProcessorCount
            "PASS install and launch $pass, $duration s CPU {0:N2}%, working set {1:N1} MiB" -f $cpu,($app.WorkingSet64/1MB)
        } finally {
            if (!$app.HasExited) { $app.Kill(); $app.WaitForExit() }
        }
    }
} finally {
    if (Test-Path $uninstall) { Invoke-SetupCheck $uninstall @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART') }
    $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("$data\network".ToUpperInvariant())))
    if ([Security.Cryptography.CngKey]::Exists("LanShelf-$hash")) {
        $key=[Security.Cryptography.CngKey]::Open("LanShelf-$hash")
        $key.Delete()
        $key.Dispose()
    }
}
if ((Test-Path $reg) -or (Test-Path "$dest\LanShelf.Windows.exe") -or !(Test-Path "$data\shared\shared.sqlite3")) {
    throw 'Uninstall residue or data loss'
}
'PASS uninstall, profile retained'
