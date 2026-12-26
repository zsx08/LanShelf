param(
    [string]$SdkRoot = $env:ANDROID_HOME,
    [string]$JavaHome = $env:JAVA_HOME,
    [string]$Output = (Join-Path $PSScriptRoot '../dist/validation/android'),
    [string]$Artifacts = (Join-Path $PSScriptRoot '../apps/android/build'),
    [string]$QrLibrary,
    [string]$BuildTools='35.0.0',
    [string]$ToolsPath,
    [int]$Platform=36,
    [switch]$Release,
    [string]$SigningKeystore,
    [string]$SigningAlias,
    [switch]$TestSender
)

$ErrorActionPreference = 'Stop'

function Invoke-Tool {
    param([string]$Executable, [string[]]$Arguments)
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Android build tool failed: $Executable ($LASTEXITCODE)" }
}

if (!$SdkRoot) { throw 'Set ANDROID_HOME or pass -SdkRoot.' }
if (!$JavaHome) { throw 'Set JAVA_HOME or pass -JavaHome.' }

$source = if ($TestSender) {
    Join-Path $PSScriptRoot '../tests/android-sender'
} else {
    Join-Path $PSScriptRoot '../apps/android/src/main'
}
$tools = if ($ToolsPath) { (Resolve-Path $ToolsPath).Path } else { Join-Path $SdkRoot "build-tools/$BuildTools" }
$androidJar = Join-Path $SdkRoot "platforms/android-$Platform/android.jar"
$javac = Join-Path $JavaHome 'bin/javac.exe'
$java = Join-Path $JavaHome 'bin/java.exe'
$keytool = Join-Path $JavaHome 'bin/keytool.exe'
$aapt = Join-Path $tools 'aapt2.exe'
$d8 = Join-Path $tools 'lib/d8.jar'
$align = Join-Path $tools 'zipalign.exe'
$signer = Join-Path $tools 'lib/apksigner.jar'

foreach ($dependency in @($androidJar, $javac, $java, $keytool, $aapt, $d8, $align, $signer)) {
    if (!(Test-Path -LiteralPath $dependency -PathType Leaf)) { throw "Missing Android build dependency: $dependency" }
}

$out = (New-Item -ItemType Directory -Force -Path $Output).FullName
$work = (New-Item -ItemType Directory -Force -Path $Artifacts).FullName
$scratch = (New-Item -ItemType Directory -Path (Join-Path $work ([guid]::NewGuid().ToString('N')))).FullName
$apkName = if ($TestSender) { 'LanShelf-test-sender.apk' } elseif ($Release) { 'LanShelf-release.apk' } else { 'LanShelf-validation.apk' }
$apk = Join-Path $out $apkName
$key = Join-Path $work 'validation.keystore'
try {
    $classPath = $androidJar
    $library = @()
    if (!$TestSender) {
        if (!$QrLibrary) {
            $QrLibrary = Join-Path $work 'zxing-core-3.5.4.jar'
            if (!(Test-Path -LiteralPath $QrLibrary -PathType Leaf)) {
                $download = Join-Path $scratch 'zxing-core-3.5.4.jar'
                $uri = 'https://repo.maven.apache.org/maven2/com/google/zxing/core/3.5.4/core-3.5.4.jar'
                Invoke-WebRequest -Uri $uri -OutFile $download -TimeoutSec 45
                if ((Get-FileHash -Algorithm SHA256 -LiteralPath $download).Hash -ne '71DE5D89341B5FCF5DD89DA7F44E84D825D0E084CDF3EC77C9ABE26B0F0CEB13') {
                    throw 'Downloaded Android ZXing package checksum mismatch.'
                }
                Copy-Item -LiteralPath $download -Destination $QrLibrary
            }
        }
        $resolvedQr = (Resolve-Path -LiteralPath $QrLibrary).Path
        if ((Get-FileHash -Algorithm SHA256 -LiteralPath $resolvedQr).Hash -ne '71DE5D89341B5FCF5DD89DA7F44E84D825D0E084CDF3EC77C9ABE26B0F0CEB13') {
            throw 'Android ZXing package checksum mismatch.'
        }
        $library = @($resolvedQr)
        $classPath = "$androidJar;$resolvedQr"
    }
    $classes = (New-Item -ItemType Directory -Path (Join-Path $scratch 'classes')).FullName
    $dex = (New-Item -ItemType Directory -Path (Join-Path $scratch 'dex')).FullName
    $manifest = Join-Path $source 'AndroidManifest.xml'
    $unsigned = Join-Path $scratch 'unsigned.apk'
    $aligned = Join-Path $scratch 'aligned.apk'
    $sources = @(Get-ChildItem -LiteralPath (Join-Path $source 'java') -Filter '*.java' -File -Recurse).FullName
    Invoke-Tool $javac (@('-encoding', 'UTF-8', '--release', '11', '-Xlint:all', '-Werror',
        '-classpath', $classPath, '-d', $classes) + $sources)
    $compiled = @(Get-ChildItem -LiteralPath $classes -Filter '*.class' -File -Recurse).FullName
    Invoke-Tool $java (@('-cp', $d8, 'com.android.tools.r8.D8', '--release', '--min-api', '29',
        '--lib', $androidJar, '--output', $dex) + $compiled + $library)
    Invoke-Tool $aapt @('link', '-o', $unsigned, '-I', $androidJar, '--manifest', $manifest)

    $archive = [IO.Compression.ZipFile]::Open($unsigned, [IO.Compression.ZipArchiveMode]::Update)
    try {
        foreach ($file in Get-ChildItem -LiteralPath $dex -Filter '*.dex' -File) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $file.Name) | Out-Null
        }
        if (!$TestSender) {
            $docs = Join-Path $PSScriptRoot '../docs'
            $notices = @('THIRD_PARTY_NOTICES.md', 'licenses/Apache-2.0.txt')
            foreach ($notice in $notices) {
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $archive, (Join-Path $docs $notice), "assets/$notice") | Out-Null
            }
        }
    } finally {
        $archive.Dispose()
    }
    Invoke-Tool $align @('-p', '4', $unsigned, $aligned)
    $password = 'pass:android'
    if ($SigningKeystore) {
        if (!$SigningAlias -or !$env:LANSHELF_SIGN_PASSWORD) { throw 'Supply -SigningAlias and LANSHELF_SIGN_PASSWORD.' }
        $key = (Resolve-Path $SigningKeystore).Path
        $password = 'env:LANSHELF_SIGN_PASSWORD'
    } else {
        $SigningAlias = 'validation'
        if ($Release) { Write-Warning 'Local test signature only. Retain this keystore for upgrades.' }
    }
    if (!(Test-Path -LiteralPath $key)) {
        Invoke-Tool $keytool @('-genkeypair', '-keystore', $key, '-storetype', 'PKCS12', '-storepass', 'android',
            '-alias', 'validation', '-keyalg', 'RSA', '-keysize', '2048', '-validity', '3650',
            '-dname', 'CN=LanShelf local validation')
    }
    $signed = Join-Path $scratch 'signed.apk'
    Invoke-Tool $java @('-jar', $signer, 'sign', '--ks', $key, '--ks-pass', $password,
        '--ks-key-alias', $SigningAlias, '--v4-signing-enabled', 'false', '--out', $signed, $aligned)
    Invoke-Tool $java @('-jar', $signer, 'verify', '--verbose', $signed)
    Copy-Item -LiteralPath $signed -Destination $apk -Force
    Get-FileHash -Algorithm SHA256 -LiteralPath $apk
} finally {
    $resolved = (Resolve-Path -LiteralPath $scratch).Path
    if ($resolved.StartsWith($work + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
