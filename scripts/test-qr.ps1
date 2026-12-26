param(
    [Parameter(Mandatory)]
    [string]$QrLibrary,
    [string]$JavaHome = $env:JAVA_HOME,
    [string]$RestoreSource
)

$ErrorActionPreference = 'Stop'
$jar = (Resolve-Path -LiteralPath $QrLibrary).Path
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $jar).Hash -ne '71DE5D89341B5FCF5DD89DA7F44E84D825D0E084CDF3EC77C9ABE26B0F0CEB13') {
    throw 'Android ZXing package checksum mismatch.'
}

$base = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $base 'tests/LanShelf.Validation.csproj'
$arguments = @('run', '--configuration', 'Release', '--project', $project)
if ($RestoreSource) { $arguments += "-p:RestoreSources=$RestoreSource" }
$source = Join-Path $base 'apps/android/src/main/java/org/lanshelf/validation'
$fixture = Join-Path $base 'tests/android-qr/PairingQrRoundTrip.java'
$tempRoot = (Resolve-Path ([IO.Path]::GetTempPath())).Path.TrimEnd([IO.Path]::DirectorySeparatorChar)
$work = (New-Item -ItemType Directory -Path (Join-Path $tempRoot "LanShelf-QR-$([guid]::NewGuid())")).FullName
try {
    $windows = Join-Path $work 'windows.png'
    $android = Join-Path $work 'android.png'
    dotnet @arguments -- --qr write $windows
    if ($LASTEXITCODE -ne 0) { throw 'Windows QR encoding test failed.' }
    $sources = @((Join-Path $source 'PairingInvite.java'), (Join-Path $source 'PairingQrCodec.java'), $fixture)
    & (Join-Path $JavaHome 'bin/javac.exe') -encoding UTF-8 -classpath $jar -d $work @sources
    if ($LASTEXITCODE -ne 0) { throw 'Java QR cross-check did not compile.' }
    & (Join-Path $JavaHome 'bin/java.exe') '-Djava.awt.headless=true' -classpath "$work;$jar" org.lanshelf.validation.PairingQrRoundTrip $windows $android
    if ($LASTEXITCODE -ne 0) { throw 'Android QR decoding or encoding test failed.' }
    dotnet @arguments -- --qr read $android
    if ($LASTEXITCODE -ne 0) { throw 'Windows QR decoding test failed.' }
} finally {
    $resolved = (Resolve-Path -LiteralPath $work).Path
    if ($resolved.StartsWith($tempRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
