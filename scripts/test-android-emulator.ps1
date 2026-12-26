param(
    [Parameter(Mandatory)][ValidatePattern('^emulator-\d+$')][string]$Serial,
    [int]$ServerPort=5037,
    [switch]$ResumeOldTest,
    [string]$SdkRoot=$env:ANDROID_HOME
)
$ErrorActionPreference='Stop'
$adb="$SdkRoot/platform-tools/adb.exe"
$root=(Resolve-Path "$PSScriptRoot/..").Path
$pkg='org.lanshelf.validation'
function Invoke-ShelfEmulator {
    $output=& $adb -P $ServerPort -s $Serial @args
    if ($LASTEXITCODE) { throw "ADB failed $($args[0])" }
    $output
}
if ((Invoke-ShelfEmulator shell getprop ro.boot.qemu) -ne '1') { throw 'Android emulator required' }
if ((Invoke-ShelfEmulator shell getprop sys.boot_completed) -ne '1') { throw 'Wait for boot' }
if (!$ResumeOldTest -and (Invoke-ShelfEmulator shell pm list packages $pkg)) { throw 'Use an empty temporary emulator' }
function Read-ShelfUI {
    $dump=Invoke-ShelfEmulator shell uiautomator dump /data/local/tmp/shelf-lab.xml
    if (!$dump) { return }
    $xml=[xml](Invoke-ShelfEmulator shell cat /data/local/tmp/shelf-lab.xml)
    return $xml.SelectNodes('//node') | Where-Object package -eq $pkg | ForEach-Object text
}
function Test-ShelfText([string]$expected) {
    for ($i=0;$i -lt 5;$i++) {
        Start-Sleep -Seconds 2
        $labels=Read-ShelfUI
        if ($labels -match $expected) { return }
    }
    throw "No matching UI label for $expected"
}
function Start-ShelfShare([string]$value) {
    Invoke-ShelfEmulator shell am start -W -a android.intent.action.SEND -t text/plain --es android.intent.extra.TEXT $value -n "$pkg/.ShelfActivity"
    Test-ShelfText $value
}
$release="$root/dist/android/LanShelf-release.apk"
if ($ResumeOldTest) {
    Test-ShelfText 'shelf-before-upgrade'
} else {
    Invoke-ShelfEmulator install "$root/dist/validation/android-0.3.0/LanShelf-validation.apk"
    Start-ShelfShare 'shelf-before-upgrade'
}
Invoke-ShelfEmulator install -r $release
Invoke-ShelfEmulator shell am start -W -n "$pkg/.ShelfActivity"
Test-ShelfText 'shelf-before-upgrade'
'PASS Android 0.3.0 to 1.0.0 migration retains imported text'
Start-ShelfShare 'https://example.invalid/shelf-after-upgrade'
Invoke-ShelfEmulator shell am force-stop $pkg
Invoke-ShelfEmulator shell am start -W -n "$pkg/.ShelfActivity"
Test-ShelfText 'shelf-after-upgrade'
'PASS Android share intent and persistence'
Invoke-ShelfEmulator uninstall $pkg
if (Invoke-ShelfEmulator shell pm list packages $pkg) { throw 'Uninstall failed' }
'PASS Android uninstall'
Invoke-ShelfEmulator install $release
Start-ShelfShare 'shelf-clean-install'
'PASS clean release installation and text import'
