# Rolling update (Web О6.4): rebuild (unless -SkipBuild) and replace instances ONE BY ONE.
# Drains instance from Nginx upstream before stop/recreate, waits for GET /ready == 200 on port 8080,
# then restores the instance into Nginx and reloads without dropping traffic.
param(
  [switch]$SkipBuild,
  [Parameter(ValueFromRemainingArguments = $true)]
  [string[]]$Services
)

$ErrorActionPreference = "Stop"
$targetServices = if ($Services -and $Services.Count -gt 0) { $Services } else { @("app-a", "app-b") }
$repoRoot = Split-Path -Parent $PSScriptRoot
$webUpstreamFile = Join-Path $repoRoot "configs/nginx/upstreams/web_upstreams.conf"
$wsUpstreamFile = Join-Path $repoRoot "configs/nginx/upstreams/ws_upstreams.conf"

function Invoke-Docker {
  & docker @args
  if ($LASTEXITCODE -ne 0) { throw "docker failed (exit $LASTEXITCODE): $args" }
}

function Get-ReadyPort([string]$svc) {
  $binding = @(Invoke-Docker compose port $svc 8080)[0]
  if ($binding -notmatch ':(\d+)$') { throw "No published readiness port 8080 for $svc" }
  return [int]$Matches[1]
}

function Wait-Ready([string]$svc, [int]$port) {
  for ($i = 0; $i -lt 60; $i++) {
    try {
      $r = Invoke-WebRequest -UseBasicParsing "http://localhost:$port/ready" -TimeoutSec 2
      if ($r.StatusCode -eq 200) { Write-Host "  $svc is ready (port $port)"; return }
    } catch { }
    Start-Sleep -Milliseconds 500
  }
  throw "$svc is NOT ready after 30 s - stopping rollout; sibling instances still serve"
}

function Set-UpstreamPool([string]$svc, [bool]$excludeTarget) {
  if ($svc -match '^app-(a|b)$') {
    $lines = if ($excludeTarget) {
      @('app-a', 'app-b') | Where-Object { $_ -ne $svc } | ForEach-Object { "server $($_):8080 resolve max_fails=1 fail_timeout=2s;" }
    } else {
      @("server app-a:8080 resolve max_fails=1 fail_timeout=2s;", "server app-b:8080 resolve max_fails=1 fail_timeout=2s;")
    }
    [System.IO.File]::WriteAllText($webUpstreamFile, ($lines -join "`n") + "`n", (New-Object System.Text.UTF8Encoding($false)))
  } elseif ($svc -match '^gateway-(a|b)$') {
    $lines = if ($excludeTarget) {
      @('gateway-a', 'gateway-b') | Where-Object { $_ -ne $svc } | ForEach-Object { "server $($_):8080 resolve max_fails=1 fail_timeout=2s;" }
    } else {
      @("server gateway-a:8080 resolve max_fails=1 fail_timeout=2s;", "server gateway-b:8080 resolve max_fails=1 fail_timeout=2s;")
    }
    [System.IO.File]::WriteAllText($wsUpstreamFile, ($lines -join "`n") + "`n", (New-Object System.Text.UTF8Encoding($false)))
  }
  Invoke-Docker compose exec -T nginx nginx -t | Out-Null
  Invoke-Docker compose exec -T nginx nginx -s reload | Out-Null
}

if (-not $SkipBuild -and $env:SKIP_BUILD -ne "1") {
  Write-Host "building: $targetServices"
  Invoke-Docker compose build @targetServices
}

try {
  foreach ($svc in $targetServices) {
    Write-Host "replacing $svc (draining from nginx upstream first)..."
    Set-UpstreamPool -svc $svc -excludeTarget $true
    Start-Sleep -Milliseconds 400
    Invoke-Docker compose up -d --no-deps --force-recreate $svc
    if ($svc -match '^(app-|gateway-)') {
      Wait-Ready $svc (Get-ReadyPort $svc)
      Set-UpstreamPool -svc $svc -excludeTarget $false
      Start-Sleep -Seconds 2
    }
  }
} finally {
  Set-UpstreamPool -svc "app-a" -excludeTarget $false
  Set-UpstreamPool -svc "gateway-a" -excludeTarget $false
}

Write-Host "done: $targetServices replaced"
