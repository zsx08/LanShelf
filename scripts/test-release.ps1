param(
    [Parameter(Mandatory)][string]$ToolsPath,
    [string]$JavaHome=$env:JAVA_HOME,
    [string]$UpgradeFrom
)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/../dist").Path
$hashes=Get-Content "$root/checksums.txt"
foreach ($path in 'windows/LanShelf-Setup-x64.exe','android/LanShelf-release.apk') {
    if ($hashes -notcontains ((Get-FileHash "$root/$path").Hash+'  '+$path)) { throw "Hash mismatch: $path" }
}
'PASS both release SHA-256 hashes'
function Read-Signer([string]$file) {
    $lines=& "$JavaHome/bin/java.exe" -jar "$ToolsPath/lib/apksigner.jar" verify --verbose --print-certs $file
    if ($LASTEXITCODE -or !($lines -match 'Verified using v3 scheme .*true')) { throw "APK verification failed" }
    $cert=$lines -match 'certificate SHA-256 digest:'
    if (@($cert).Count -ne 1) { throw 'Expected one signer' }
    $cert
}
$apk="$root/android/LanShelf-release.apk"
$signer=Read-Signer $apk
if ($UpgradeFrom -and (Read-Signer $UpgradeFrom) -ne $signer) { throw 'Signature changed' }
$meta=& "$ToolsPath/aapt2.exe" dump badging $apk
if ($LASTEXITCODE -or !($meta -match "name='org.lanshelf.validation' versionCode='10'") -or
    !($meta -match "targetSdkVersion:'35'") -or !($meta -match "launchable-activity: name='org.lanshelf.validation.ShelfActivity'") -or
    ($meta -match 'application-debuggable')) { throw 'Unexpected Android package metadata' }
$manifest=(& "$ToolsPath/aapt2.exe" dump xmltree $apk --file AndroidManifest.xml) -join [Environment]::NewLine
if ($LASTEXITCODE) { throw 'Manifest extraction failed' }
foreach ($feature in 'android.intent.action.SEND_MULTIPLE','android.intent.action.SEND','.ShelfService','.ExportProvider','FOREGROUND_SERVICE_CONNECTED_DEVICE','grantUriPermissions') {
    if (!$manifest.Contains($feature)) { throw "Missing manifest entry $feature" }
}
& "$ToolsPath/zipalign.exe" -c -p 4 $apk
if ($LASTEXITCODE) { throw 'APK not aligned' }
$archive=[IO.Compression.ZipFile]::OpenRead($apk)
try {
    if (!$archive.GetEntry('classes.dex') -or !$archive.GetEntry('assets/licenses/Apache-2.0.txt') -or
        @($archive.Entries | Where-Object FullName -like 'lib/*').Count) { throw 'Unexpected universal APK contents' }
} finally { $archive.Dispose() }
"PASS v3 signature, manifest, universal DEX, license, alignment. $signer"
$stream=[IO.File]::OpenRead("$root/windows/LanShelf-Setup-x64.exe")
$reader=[IO.BinaryReader]::new($stream)
try {
    $stream.Position=60
    $stream.Position=$reader.ReadUInt32()
    if ($reader.ReadUInt32() -ne 17744 -or $reader.ReadUInt16() -ne 34404) { throw 'Installer is not x64 PE' }
} finally { $reader.Dispose() }
'PASS Windows x64 installer PE'
