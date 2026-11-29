<#
.SYNOPSIS
  First-time install of the DICOM Archive server and/or an ingest agent as Windows Services.

.DESCRIPTION
  Run from the scripts folder of an extracted release zip, in an elevated PowerShell.
  Code goes to C:\Program Files\DicomArchive; config, logs and data to
  C:\ProgramData\DicomArchive. Config files are created once and never overwritten.
  To install a newer release later, use Update-DicomArchive.ps1.

.EXAMPLE
  # Server and agent on one machine (prompts for the Postgres password)
  .\Install-DicomArchive.ps1 -Role Both

.EXAMPLE
  # Agent on another machine, sending to the server
  .\Install-DicomArchive.ps1 -Role Agent -ServerUrl http://archive01:8080 -AgentApiKey <key from server.settings.json>

.EXAMPLE
  # A second agent on the same machine, on another port and AE title
  .\Install-DicomArchive.ps1 -Role Agent -InstanceName site2 -AeTitle SITE2_SCP -ListenPort 11113 -AgentApiKey <key>
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Server', 'Agent', 'Both')][string]$Role,

    # -- Server --
    [int]$HttpPort = 8080,
    [string]$StoragePath,                                   # default C:\ProgramData\DicomArchive\received
    [string]$DbHost = 'localhost',
    [int]$DbPort = 5432,
    [string]$DbName = 'dicom_archive',
    [string]$DbUser = 'dicom',
    [Security.SecureString]$DbPassword,                     # prompted if omitted

    # -- Agent --
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$InstanceName = 'default',
    [string]$AeTitle,                                       # default ARCHIVE_SCP (or the instance name)
    [int]$ListenPort = 11112,
    [string]$ServerUrl,                                     # default http://localhost:<HttpPort>
    [string]$PythonExe,                                     # default: py -3 / python on PATH

    # -- Both --
    [string]$AgentApiKey,                                   # generated for -Role Server/Both if omitted
    [string]$ServiceAccount,                                # default: virtual account NT SERVICE\<service>
    [Security.SecureString]$ServiceAccountPassword          # omit for virtual accounts and gMSAs (name ends in $)
)

. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-Admin

$version     = Get-ReleaseVersion $Script:ReleaseRoot
$doServer    = $Role -in 'Server', 'Both'
$doAgent     = $Role -in 'Agent', 'Both'
Write-Step "Installing DICOM Archive $version ($Role)"

# -- Pre-flight checks (nothing is changed until these pass) -------------------
if ($doServer -and (Test-ServerInstalled)) {
    throw "The server is already installed. Use Update-DicomArchive.ps1 to install a new release."
}
$agentSvc = Get-AgentServiceName $InstanceName
if ($doAgent) {
    if (Get-Service $agentSvc -ErrorAction SilentlyContinue) {
        throw "Agent instance '$InstanceName' ($agentSvc) is already installed. Choose another -InstanceName or use Update-DicomArchive.ps1."
    }
    $existingAgent = Join-Path $Script:InstallRoot 'agent'
    if ((Test-Path $existingAgent) -and (Get-ReleaseVersion $existingAgent) -ne $version) {
        throw "Agent code version $(Get-ReleaseVersion $existingAgent) is installed; this release is $version. Run Update-DicomArchive.ps1 first, then add the instance."
    }
    if (-not $doServer -and -not $AgentApiKey) {
        throw '-AgentApiKey is required for -Role Agent. Copy AGENT_API_KEY from the server''s C:\ProgramData\DicomArchive\server\server.settings.json.'
    }
    if (-not $ServerUrl) { $ServerUrl = "http://localhost:$HttpPort" }
    if (-not $AeTitle) { $AeTitle = if ($InstanceName -eq 'default') { 'ARCHIVE_SCP' } else { $InstanceName.ToUpperInvariant() } }
    if ($AeTitle.Length -gt 16) { throw "AE title '$AeTitle' is longer than 16 characters." }
}
if ($doServer) {
    if (-not (Test-NetConnection -ComputerName $DbHost -Port $DbPort -InformationLevel Quiet -WarningAction SilentlyContinue)) {
        throw "Cannot reach PostgreSQL at ${DbHost}:$DbPort. Start Postgres (or pass -DbHost/-DbPort) and re-run."
    }
    if (-not $StoragePath) { $StoragePath = Join-Path $Script:DataRoot 'received' }
    if (-not $AgentApiKey) {
        # Reinstall over kept config: reuse its key so existing agents keep working.
        $existing = Join-Path $Script:DataRoot 'server\server.settings.json'
        $m = $null
        if (Test-Path $existing) { $m = [regex]::Match((Get-Content $existing -Raw), '"AGENT_API_KEY"\s*:\s*"([^"]+)"') }
        if ($m -and $m.Success) { $AgentApiKey = $m.Groups[1].Value } else { $AgentApiKey = New-RandomSecret }
    }
}

Protect-DataRoot

# -- Server --------------------------------------------------------------------
if ($doServer) {
    Write-Step 'Installing server'
    Install-ComponentFiles 'server'

    $srvData  = Join-Path $Script:DataRoot 'server'
    $logs     = Join-Path $srvData 'logs'
    $settings = Join-Path $srvData 'server.settings.json'
    New-Item -ItemType Directory -Force -Path $logs | Out-Null

    if (Test-Path $settings) {
        Write-Note "Keeping existing $settings"
    } else {
        if (-not $DbPassword) { $DbPassword = Read-Host "Password for PostgreSQL user '$DbUser'" -AsSecureString }
        $csb = New-Object System.Data.Common.DbConnectionStringBuilder   # quotes values containing ; or =
        $csb['Host'] = $DbHost; $csb['Port'] = $DbPort; $csb['Database'] = $DbName
        $csb['Username'] = $DbUser; $csb['Password'] = ConvertFrom-SecureStringPlain $DbPassword
        $cs = $csb.ConnectionString
        Write-TextFile $settings (Expand-Template 'server.settings.json.template' @{
            HTTP_PORT         = $HttpPort
            CONNECTION_STRING = ConvertTo-JsonString $cs
            AGENT_API_KEY     = ConvertTo-JsonString $AgentApiKey
            STORAGE_PATH      = ConvertTo-JsonString $StoragePath
            LOG_PATH          = ConvertTo-JsonString $logs
        })
        Write-Note "Wrote $settings"
    }

    $exe = Join-Path $Script:InstallRoot 'server\DicomArchive.Server.exe'
    New-Service -Name $Script:ServerService -DisplayName 'DICOM Archive Server' `
        -Description "DICOM Archive web UI, REST/WADO API and routing engine. Config: $settings" `
        -BinaryPathName "`"$exe`"" -StartupType Automatic | Out-Null
    # Restart on crash: after 10s, 30s, then every 60s; reset the count after a day.
    & sc.exe failure $Script:ServerService reset= 86400 actions= restart/10000/restart/30000/restart/60000 | Out-Null
    $envKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$($Script:ServerService)"
    New-ItemProperty -Path $envKey -Name Environment -PropertyType MultiString -Force `
        -Value @("DICOMARCHIVE_SETTINGS=$settings") | Out-Null
    $account = Set-ServiceAccount $Script:ServerService $ServiceAccount $ServiceAccountPassword
    Write-Note "Service account: $account"

    Grant-Read   $srvData $account
    Grant-Modify $logs $account
    Grant-Modify $StoragePath $account

    Add-FirewallPort 'Server web UI/API' $HttpPort

    Write-Step 'Starting server'
    if (-not (Start-ServerAndWait)) { throw 'Server failed to start. Fix the problem, then: Start-Service DicomArchiveServer' }
}

# -- Agent ---------------------------------------------------------------------
if ($doAgent) {
    Write-Step "Installing agent instance '$InstanceName' ($agentSvc)"
    if (-not (Test-Path (Join-Path $Script:InstallRoot 'agent'))) { Install-ComponentFiles 'agent' }
    $venvPython = Initialize-AgentVenv $PythonExe

    $dir = Get-AgentInstanceDir $InstanceName
    foreach ($sub in 'staging', 'quarantine', 'logs') { New-Item -ItemType Directory -Force -Path (Join-Path $dir $sub) | Out-Null }
    $envFile = Join-Path $dir 'agent.env'
    if (Test-Path $envFile) {
        Write-Note "Keeping existing $envFile"
    } else {
        Write-TextFile $envFile (Expand-Template 'agent.env.template' @{
            INSTANCE      = $InstanceName
            SERVICE_NAME  = $agentSvc
            AE_TITLE      = $AeTitle
            LISTEN_PORT   = $ListenPort
            SERVER_URL    = $ServerUrl
            AGENT_API_KEY = $AgentApiKey
            INSTANCE_DIR  = $dir.Replace('\', '/')
        })
        Write-Note "Wrote $envFile"
    }

    $wrapper = Write-AgentWrapper $InstanceName $venvPython
    & $wrapper install | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Registering $agentSvc failed" }
    $account = Set-ServiceAccount $agentSvc $ServiceAccount $ServiceAccountPassword
    Write-Note "Service account: $account"
    Grant-Modify $dir $account

    Add-FirewallPort "Agent $InstanceName DICOM" $ListenPort

    Write-Step "Starting $agentSvc"
    if (-not (Wait-ServiceRunning $agentSvc)) { throw "Agent failed to start. See $dir\logs." }
}

Write-Step "Done. DICOM Archive $version installed."
if ($doServer) {
    Write-Note "Web UI:        http://$($env:COMPUTERNAME):$HttpPort/"
    Write-Note "Server config: $Script:DataRoot\server\server.settings.json"
    Write-Note "Agent API key (for agents on other machines): $AgentApiKey"
}
if ($doAgent) {
    Write-Note "Agent '$AeTitle' listening on port $ListenPort. Config: $(Get-AgentInstanceDir $InstanceName)\agent.env"
}
