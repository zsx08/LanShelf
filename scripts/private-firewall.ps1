[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$Program="$env:LOCALAPPDATA\Programs\LanShelf\LanShelf.Windows.exe",
    [ValidateRange(1024,65535)][int]$Port=48234,
    [switch]$Remove
)
$ErrorActionPreference='Stop'
if (!$Remove) {
    $Program=(Resolve-Path -LiteralPath $Program).Path
    if ([IO.Path]::GetFileName($Program) -ne 'LanShelf.Windows.exe') { throw 'Select the installed LanShelf executable.' }
}
foreach ($protocol in 'TCP','UDP') {
    $number=if ($protocol -eq 'UDP') { 48235 } else { $Port }
    $id="LanShelf-Private-LocalSubnet-$protocol"
    if ($Remove) {
        if ($PSCmdlet.ShouldProcess($id,'Remove LanShelf rule')) { Remove-NetFirewallRule -Name $id }
    } elseif ($PSCmdlet.ShouldProcess("$Program / $protocol $number / Private / LocalSubnet",'Create LanShelf rule')) {
        New-NetFirewallRule -Name $id -DisplayName $id -Program $Program -Direction Inbound -Action Allow -Protocol $protocol -LocalPort $number -Profile Private -RemoteAddress LocalSubnet -EdgeTraversalPolicy Block
    }
}
