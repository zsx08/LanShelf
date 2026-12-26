param(
    [string]$RestoreSource,
    [string]$Iscc=(Join-Path $PSScriptRoot '../apps/windows/build/inno/ISCC.exe')
)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/..").Path
$payload="$root/apps/windows/build/payload"
if (Test-Path $payload) {
    $old=Get-Item -LiteralPath $payload
    if ($old.LinkType -or $old.FullName -ne [IO.Path]::GetFullPath($payload)) { throw 'Invalid staging directory' }
    Rename-Item -LiteralPath $old.FullName -NewName ("previous-"+[guid]::NewGuid().ToString('N'))
}
& "$PSScriptRoot/build-windows.ps1" -Standalone -Output $payload -RestoreSource $RestoreSource
$packages=if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME/.nuget/packages" }
$runtime=(Get-Content "$payload/LanShelf.Windows.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions.includedFrameworks[0].version
if (!$runtime -or !(Test-Path "$payload/coreclr.dll") -or !(Test-Path "$payload/PresentationFramework.dll")) { throw 'Missing offline runtime' }
Copy-Item "$packages/microsoft.netcore.app.runtime.win-x64/$runtime/LICENSE.TXT" "$payload/licenses/Dotnet.txt"
Copy-Item "$packages/microsoft.netcore.app.runtime.win-x64/$runtime/THIRD-PARTY-NOTICES.TXT" "$payload/licenses/Dotnet-notices.txt"
Copy-Item "$packages/microsoft.windowsdesktop.app.runtime.win-x64/$runtime/LICENSE" "$payload/licenses/WindowsDesktop.txt"
& $Iscc /Qp "$PSScriptRoot/LanShelf.iss"
if ($LASTEXITCODE) { throw 'Installer compilation failed' }
