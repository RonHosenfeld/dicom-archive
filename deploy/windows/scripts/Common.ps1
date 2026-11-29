# Shared helpers for Install / Update / Uninstall-DicomArchive.ps1.
# Windows PowerShell 5.1 compatible. Keep this file ASCII-only.

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$Script:InstallRoot   = Join-Path $env:ProgramFiles 'DicomArchive'   # code - replaced by updates
$Script:DataRoot      = Join-Path $env:ProgramData  'DicomArchive'   # config, logs, data - never touched by updates
$Script:ServerService = 'DicomArchiveServer'
$Script:FirewallGroup = 'DICOM Archive'
$Script:ReleaseRoot   = Split-Path -Parent $PSScriptRoot             # the extracted release zip

function Write-Step([string]$Message) { Write-Host "==> $Message" -ForegroundColor Cyan }
function Write-Note([string]$Message) { Write-Host "    $Message" }
function Write-Warn([string]$Message) { Write-Host "WARNING: $Message" -ForegroundColor Yellow }

function Assert-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not (New-Object Security.Principal.WindowsPrincipal $id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this script from an elevated PowerShell (Run as Administrator).'
    }
}

function Get-ReleaseVersion([string]$Dir) {
    $f = Join-Path $Dir 'VERSION'
    if (Test-Path $f) { return (Get-Content $f -Raw).Trim() }
    return 'unknown'
}

# -- Agent instances -----------------------------------------------------------

function Get-AgentServiceName([string]$Instance) {
    if ($Instance -eq 'default') { return 'DicomArchiveAgent' }
    return "DicomArchiveAgent-$Instance"
}

function Get-AgentInstanceDir([string]$Instance) {
    return Join-Path (Join-Path $Script:DataRoot 'agents') $Instance
}

# Instances that have a folder under ProgramData and a registered service.
function Get-InstalledAgentInstances {
    $root = Join-Path $Script:DataRoot 'agents'
    if (-not (Test-Path $root)) { return @() }
    $result = @()
    foreach ($d in Get-ChildItem $root -Directory) {
        if (Get-Service -Name (Get-AgentServiceName $d.Name) -ErrorAction SilentlyContinue) { $result += $d.Name }
    }
    return $result
}

function Test-ServerInstalled {
    return [bool](Get-Service -Name $Script:ServerService -ErrorAction SilentlyContinue)
}

# -- Templates -----------------------------------------------------------------

function Expand-Template([string]$TemplateName, [hashtable]$Values) {
    $text = Get-Content (Join-Path $Script:ReleaseRoot "templates\$TemplateName") -Raw
    foreach ($k in $Values.Keys) { $text = $text.Replace("{{$k}}", [string]$Values[$k]) }
    if ($text -match '\{\{[A-Z_]+\}\}') { throw "Template $TemplateName has an unfilled placeholder: $($Matches[0])" }
    return $text
}

function ConvertTo-JsonString([string]$Value) { return $Value.Replace('\', '\\').Replace('"', '\"') }
function ConvertTo-XmlValue([string]$Value)   { return [Security.SecurityElement]::Escape($Value) }

function Write-TextFile([string]$Path, [string]$Content) {
    # UTF-8 without BOM: readable by both .NET and python-dotenv
    [IO.File]::WriteAllText($Path, $Content, (New-Object Text.UTF8Encoding $false))
}

function New-RandomSecret {
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($bytes); $rng.Dispose()
    return ([BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()
}

function ConvertFrom-SecureStringPlain([Security.SecureString]$Secure) {
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}

# -- Permissions ---------------------------------------------------------------

# ProgramData\DicomArchive holds secrets: only SYSTEM, Administrators and the
# service accounts (granted per folder) may read it.
function Protect-DataRoot {
    New-Item -ItemType Directory -Force -Path $Script:DataRoot | Out-Null
    & icacls $Script:DataRoot /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed on $Script:DataRoot" }
}

function Grant-Modify([string]$Path, [string]$Account) {
    if ($Path.StartsWith('\\')) {
        Write-Warn "Not changing permissions on network path $Path. Grant '$Account' (or this computer's account, DOMAIN\$env:COMPUTERNAME`$, for virtual accounts) Modify rights on the share and folder."
        return
    }
    New-Item -ItemType Directory -Force -Path $Path | Out-Null
    & icacls $Path /grant "${Account}:(OI)(CI)M" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed granting $Account on $Path" }
}

function Grant-Read([string]$Path, [string]$Account) {
    & icacls $Path /grant "${Account}:(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed granting $Account on $Path" }
}

# Run the service as a virtual account (default, NT SERVICE\<name>) or a given
# domain / managed service account.
function Set-ServiceAccount([string]$ServiceName, [string]$Account, [Security.SecureString]$Password) {
    if ([string]::IsNullOrWhiteSpace($Account)) { $Account = "NT SERVICE\$ServiceName" }
    # Virtual accounts and gMSAs take no password. Leave "password=" out entirely:
    # Windows PowerShell drops an empty-string argument to a native command.
    $scArgs = @('config', $ServiceName, 'obj=', $Account)
    if ($Password) { $scArgs += @('password=', (ConvertFrom-SecureStringPlain $Password)) }
    & sc.exe @scArgs | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe config failed setting the account for $ServiceName" }
    return $Account
}

function Add-FirewallPort([string]$Name, [int]$Port) {
    $display = "DICOM Archive - $Name (TCP $Port)"
    Get-NetFirewallRule -DisplayName $display -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -DisplayName $display -Group $Script:FirewallGroup -Direction Inbound `
        -Protocol TCP -LocalPort $Port -Action Allow | Out-Null
    Write-Note "Firewall: allowed inbound TCP $Port ($Name)"
}

# -- Release folders -----------------------------------------------------------

# Replace <InstallRoot>\<Name> with the release copy, keeping the old one as <Name>.previous.
function Install-ComponentFiles([string]$Name) {
    $src  = Join-Path $Script:ReleaseRoot $Name
    $dest = Join-Path $Script:InstallRoot $Name
    $prev = "$dest.previous"
    if (-not (Test-Path $src)) { throw "Release is missing the '$Name' folder: $src" }
    New-Item -ItemType Directory -Force -Path $Script:InstallRoot | Out-Null
    if (Test-Path $dest) {
        if (Test-Path $prev) { Remove-Item $prev -Recurse -Force }
        Rename-Item $dest (Split-Path $prev -Leaf)
    }
    Copy-Item $src $dest -Recurse
}

# Swap <Name> and <Name>.previous (rollback; running it again rolls forward).
function Switch-ComponentFiles([string]$Name) {
    $dest = Join-Path $Script:InstallRoot $Name
    $prev = "$dest.previous"
    if (-not (Test-Path $prev)) { throw "No previous version of '$Name' to roll back to ($prev)." }
    $tmp = "$dest.swap"
    if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
    Rename-Item $dest (Split-Path $tmp -Leaf)
    Rename-Item $prev (Split-Path $dest -Leaf)
    Rename-Item $tmp (Split-Path $prev -Leaf)
}

# -- Python / agent ------------------------------------------------------------

# Base Python 3.11+ installed for all users (a per-user install under C:\Users is
# not readable by the service account).
function Find-BasePython([string]$PythonExe) {
    # Probing writes to stderr on failure (e.g. the Microsoft Store "python" stub);
    # under 'Stop', Windows PowerShell would turn that into a terminating error.
    $ErrorActionPreference = 'Continue'
    $candidates = @()
    if ($PythonExe) { $candidates += ,@($PythonExe) }
    else {
        if (Get-Command py -ErrorAction SilentlyContinue)     { $candidates += ,@('py', '-3') }
        if (Get-Command python -ErrorAction SilentlyContinue) { $candidates += ,@('python') }
    }
    foreach ($c in $candidates) {
        $exe = $c[0]; $pre = @(); if ($c.Count -gt 1) { $pre = $c[1..($c.Count - 1)] }
        $out = & $exe @pre -c 'import sys; print(sys.version_info >= (3, 11)); print(sys.executable)' 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $out) { continue }
        $lines = @($out)
        if ($lines[0] -ne 'True') { Write-Warn "$($lines[1]) is older than Python 3.11; skipping."; continue }
        $path = $lines[1].Trim()
        if ($path -like "$env:SystemDrive\Users\*") {
            throw "Python at $path is a per-user install. Reinstall Python 3.11+ with 'Install for all users' (C:\Program Files\Python3xx), or pass -PythonExe."
        }
        return $path
    }
    throw 'Python 3.11 or later was not found. Install it from python.org with "Install for all users" and "Add to PATH", then re-run.'
}

function Get-RequirementsHash([string]$AgentDir) {
    return (Get-FileHash (Join-Path $AgentDir 'requirements.txt') -Algorithm SHA256).Hash.Substring(0, 12).ToLowerInvariant()
}

# Venvs live in <InstallRoot>\venvs\<requirements hash>, so an update whose
# requirements.txt is unchanged reuses the existing one and needs no download.
# -AgentDir is the folder holding requirements.txt (default: the installed agent).
function Initialize-AgentVenv([string]$PythonExe, [string]$AgentDir) {
    $agentDir = $AgentDir
    if (-not $agentDir) { $agentDir = Join-Path $Script:InstallRoot 'agent' }
    $hash = Get-RequirementsHash $agentDir
    $venv = Join-Path $Script:InstallRoot "venvs\$hash"
    $py   = Join-Path $venv 'Scripts\python.exe'
    if ((Test-Path $py) -and (Test-Path (Join-Path $venv '.complete'))) {
        Write-Note "Python environment unchanged ($hash), reusing it"
        return $py
    }
    Write-Step "Creating Python environment $venv"
    if (Test-Path $venv) { Remove-Item $venv -Recurse -Force }
    $base = Find-BasePython $PythonExe
    & $base -m venv $venv | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'python -m venv failed' }
    & $py -m pip install --disable-pip-version-check --no-input -q -r (Join-Path $agentDir 'requirements.txt') | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'pip install failed (does this machine have internet access to pypi.org?)' }
    New-Item -ItemType File (Join-Path $venv '.complete') | Out-Null
    return $py
}

# Keep only the venvs used by the current and previous agent versions.
function Remove-UnusedVenvs {
    $root = Join-Path $Script:InstallRoot 'venvs'
    if (-not (Test-Path $root)) { return }
    $keep = @()
    foreach ($d in @('agent', 'agent.previous')) {
        $p = Join-Path $Script:InstallRoot $d
        if (Test-Path (Join-Path $p 'requirements.txt')) { $keep += Get-RequirementsHash $p }
    }
    foreach ($v in Get-ChildItem $root -Directory) {
        if ($keep -notcontains $v.Name) { Remove-Item $v.FullName -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# Write the WinSW wrapper (exe + xml) for one instance. WinSW reads the xml each
# time the service starts, so regenerating it is enough to point at new code.
function Write-AgentWrapper([string]$Instance, [string]$PythonVenvExe) {
    $svc = Get-AgentServiceName $Instance
    $dir = Get-AgentInstanceDir $Instance
    $xml = Expand-Template 'agent-service.xml.template' @{
        SERVICE_NAME = ConvertTo-XmlValue $svc
        INSTANCE     = ConvertTo-XmlValue $Instance
        INSTANCE_DIR = ConvertTo-XmlValue $dir
        AGENT_DIR    = ConvertTo-XmlValue (Join-Path $Script:InstallRoot 'agent')
        PYTHON       = ConvertTo-XmlValue $PythonVenvExe
    }
    Write-TextFile (Join-Path $dir "$svc.xml") $xml
    Copy-Item (Join-Path $Script:InstallRoot 'agent\winsw\WinSW-x64.exe') (Join-Path $dir "$svc.exe") -Force
    return (Join-Path $dir "$svc.exe")
}

# -- Health --------------------------------------------------------------------

function Get-ServerHttpPort {
    $f = Join-Path $Script:DataRoot 'server\server.settings.json'
    if (Test-Path $f) {
        $m = [regex]::Match((Get-Content $f -Raw), '"Urls"\s*:\s*"[^"]*?:(\d+)')
        if ($m.Success) { return [int]$m.Groups[1].Value }
    }
    return 8080
}

# Start the server service and wait for /healthz (database reachable + storage writable).
function Start-ServerAndWait([int]$TimeoutSeconds = 90) {
    try { Start-Service $Script:ServerService } catch { Write-Warn "Start-Service: $($_.Exception.Message)"; return $false }
    return Wait-ServerHealthy $TimeoutSeconds
}

function Wait-ServerHealthy([int]$TimeoutSeconds = 90) {
    $url = "http://localhost:$(Get-ServerHttpPort)/healthz"
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $r = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 5
            if ($r.StatusCode -eq 200) { Write-Note "Server healthy ($url)"; return $true }
        } catch { }
        if ((Get-Service $Script:ServerService).Status -eq 'Stopped') { break }
        Start-Sleep -Seconds 3
    }
    Write-Warn "Server did not report healthy at $url. Check $Script:DataRoot\server\logs."
    return $false
}

function Wait-ServiceRunning([string]$Name, [int]$Seconds = 15) {
    try { Start-Service $Name } catch { Write-Warn "Start-Service ${Name}: $($_.Exception.Message)"; return $false }
    Start-Sleep -Seconds $Seconds   # long enough for an immediate crash to show
    $ok = (Get-Service $Name).Status -eq 'Running'
    if ($ok) { Write-Note "$Name running" } else { Write-Warn "$Name is not running." }
    return $ok
}
