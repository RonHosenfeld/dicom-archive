<#
.SYNOPSIS
  Remove DICOM Archive services from this machine.

.DESCRIPTION
  Stops and removes the Windows Services and firewall rules. By default the code in
  C:\Program Files\DicomArchive and everything in C:\ProgramData\DicomArchive
  (config, logs, staged files, archived images) is left in place. The database is
  never touched.

.EXAMPLE
  .\Uninstall-DicomArchive.ps1                          # everything on this machine
.EXAMPLE
  .\Uninstall-DicomArchive.ps1 -AgentInstance site2     # just one agent instance
.EXAMPLE
  .\Uninstall-DicomArchive.ps1 -RemoveProgramFiles      # also delete the installed code
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$AgentInstance,
    [switch]$RemoveProgramFiles
)

. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-Admin

$instances = @(Get-InstalledAgentInstances)
if ($AgentInstance) {
    if ($instances -notcontains $AgentInstance) { throw "Agent instance '$AgentInstance' is not installed." }
    $instances = @($AgentInstance)
}

foreach ($i in $instances) {
    $svc = Get-AgentServiceName $i
    if (-not $PSCmdlet.ShouldProcess($svc, 'Remove service')) { continue }
    Write-Step "Removing $svc"
    Stop-Service $svc -ErrorAction SilentlyContinue
    $wrapper = Join-Path (Get-AgentInstanceDir $i) "$svc.exe"
    if (Test-Path $wrapper) { & $wrapper uninstall | Out-Host } else { & sc.exe delete $svc | Out-Null }
    Get-NetFirewallRule -Group $Script:FirewallGroup -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -like "DICOM Archive - Agent $i DICOM*" } | Remove-NetFirewallRule
    Write-Note "Kept $(Get-AgentInstanceDir $i) (config, staged files, logs)"
}

if (-not $AgentInstance -and (Test-ServerInstalled) -and $PSCmdlet.ShouldProcess($Script:ServerService, 'Remove service')) {
    Write-Step "Removing $($Script:ServerService)"
    Stop-Service $Script:ServerService -ErrorAction SilentlyContinue
    & sc.exe delete $Script:ServerService | Out-Null
    Get-NetFirewallRule -Group $Script:FirewallGroup -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -like 'DICOM Archive - Server*' } | Remove-NetFirewallRule
    Write-Note "Kept $Script:DataRoot\server (config, logs) and the archive storage folder"
}

if ($RemoveProgramFiles -and -not $AgentInstance -and $PSCmdlet.ShouldProcess($Script:InstallRoot, 'Delete')) {
    Write-Step "Deleting $Script:InstallRoot"
    Remove-Item $Script:InstallRoot -Recurse -Force
}

Write-Step 'Done.'
