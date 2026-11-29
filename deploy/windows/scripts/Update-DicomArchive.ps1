<#
.SYNOPSIS
  Update every installed DICOM Archive component on this machine to this release,
  or roll back to the previously installed one.

.DESCRIPTION
  Run from the scripts folder of the extracted NEW release, in an elevated PowerShell.
  Stops the services, keeps the current code as *.previous, installs the new code,
  restarts, and checks health. If the server does not come back healthy, or an
  agent does not start, the previous version is put back automatically.
  Config, logs, staged files and archived images (C:\ProgramData\DicomArchive)
  are never touched. Database tables are upgraded by the server on start.

.EXAMPLE
  .\Update-DicomArchive.ps1

.EXAMPLE
  # Go back to the version that was installed before the last update
  .\Update-DicomArchive.ps1 -Rollback
#>
[CmdletBinding()]
param(
    [switch]$Rollback,
    [string]$PythonExe
)

. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-Admin

$hasServer = Test-ServerInstalled
$agents    = @(Get-InstalledAgentInstances)
if (-not $hasServer -and $agents.Count -eq 0) { throw 'Nothing is installed on this machine. Use Install-DicomArchive.ps1.' }

$components = @()
if ($hasServer)         { $components += 'server' }
if ($agents.Count -gt 0) { $components += 'agent' }

function Stop-All {
    foreach ($i in $agents) {
        $svc = Get-AgentServiceName $i
        Write-Note "Stopping $svc"; Stop-Service $svc -ErrorAction SilentlyContinue
    }
    if ($hasServer) { Write-Note "Stopping $($Script:ServerService)"; Stop-Service $Script:ServerService }
}

function Start-All {
    $ok = $true
    if ($hasServer) {
        Write-Note "Starting $($Script:ServerService)"
        $ok = (Start-ServerAndWait) -and $ok
    }
    if ($agents.Count -gt 0) {
        $py = Initialize-AgentVenv $PythonExe
        foreach ($i in $agents) {
            Write-AgentWrapper $i $py | Out-Null
            $ok = (Wait-ServiceRunning (Get-AgentServiceName $i)) -and $ok
        }
    }
    return $ok
}

function Show-Versions([string]$Label) {
    foreach ($c in $components) {
        Write-Note ("{0,-8} {1}: {2}" -f $c, $Label, (Get-ReleaseVersion (Join-Path $Script:InstallRoot $c)))
    }
}

if ($Rollback) {
    Write-Step 'Rolling back to the previous version'
    Show-Versions 'current'
    Stop-All
    foreach ($c in $components) { Switch-ComponentFiles $c }
    Show-Versions 'now'
    if (-not (Start-All)) { throw 'Rolled back, but a service is not healthy. Check the logs under C:\ProgramData\DicomArchive.' }
    Write-Step 'Rollback complete. Run -Rollback again to return to the newer version.'
    return
}

$version = Get-ReleaseVersion $Script:ReleaseRoot
Write-Step "Updating to $version"
Show-Versions 'installed'

# Build the new Python environment before stopping anything, so a pip failure
# costs no downtime. (The venv is keyed by requirements.txt; usually it exists.)
if ($agents.Count -gt 0) { Initialize-AgentVenv $PythonExe (Join-Path $Script:ReleaseRoot 'agent') | Out-Null }

Stop-All
foreach ($c in $components) { Install-ComponentFiles $c }

if (Start-All) {
    Remove-UnusedVenvs
    Show-Versions 'now'
    Write-Step "Update to $version complete."
    return
}

Write-Warn 'The new version did not start cleanly. Restoring the previous version.'
Stop-All
foreach ($c in $components) { Switch-ComponentFiles $c }
if (Start-All) {
    Show-Versions 'restored'
    throw "Update to $version failed and was rolled back. The failed version is in *.previous; check the logs under C:\ProgramData\DicomArchive."
}
throw 'Update failed and the previous version also did not start. Check the logs under C:\ProgramData\DicomArchive.'
