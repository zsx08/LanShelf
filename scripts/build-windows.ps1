param(
    [string]$Output = (Join-Path $PSScriptRoot '../dist/validation/windows'),
    [string]$Artifacts = (Join-Path $PSScriptRoot '../apps/windows/build'),
    [string]$RestoreSource,
    [switch]$Standalone
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../apps/windows/LanShelf.Windows.csproj'
$arguments = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', $Standalone.IsPresent.ToString().ToLowerInvariant(),
    '--artifacts-path', $Artifacts, '-o', $Output)
if ($RestoreSource) { $arguments += "-p:RestoreSources=$RestoreSource" }
dotnet @arguments
if ($LASTEXITCODE -ne 0) { throw 'Windows build failed.' }
