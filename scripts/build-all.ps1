param(
    [string]$SdkRoot=$env:ANDROID_HOME,
    [string]$JavaHome=$env:JAVA_HOME,
    [int]$Platform=36,
    [string]$ToolsPath,
    [string]$QrLibrary,
    [string]$RestoreSource,
    [string]$Iscc=(Join-Path $PSScriptRoot '../apps/windows/build/inno/ISCC.exe'),
    [string]$SigningKeystore,
    [string]$SigningAlias
)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/..").Path
& "$PSScriptRoot/build-installer.ps1" -RestoreSource $RestoreSource -Iscc $Iscc
& "$PSScriptRoot/build-android.ps1" -Release -SdkRoot $SdkRoot -JavaHome $JavaHome -Platform $Platform -ToolsPath $ToolsPath -QrLibrary $QrLibrary -Output "$root/dist/android" -SigningKeystore $SigningKeystore -SigningAlias $SigningAlias
$hashes=foreach ($path in 'windows/LanShelf-Setup-x64.exe','android/LanShelf-release.apk') {
    (Get-FileHash -Algorithm SHA256 "$root/dist/$path").Hash+"  "+$path
}
$hashes | Set-Content "$root/dist/checksums.txt" -Encoding ascii
$hashes
