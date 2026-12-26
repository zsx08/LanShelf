param([string]$RestoreSource)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../tests/LanShelf.Validation.csproj'
$arguments = @('run', '--configuration', 'Release', '--project', $project)
if ($RestoreSource) { $arguments += "-p:RestoreSources=$RestoreSource" }
dotnet @arguments
if ($LASTEXITCODE -ne 0) { throw 'LanShelf validation tests failed.' }
