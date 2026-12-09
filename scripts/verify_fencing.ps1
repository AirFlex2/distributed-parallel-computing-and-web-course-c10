<#
.SYNOPSIS
    Відтворювана перевірка РПО О6.3: два живі координатори + etcd при FENCING=on та FENCING=off у sandbox.
#>

param(
    [string]$DpcBaseUrl = "http://localhost:8000",
    [string]$Token = "secret-c10-token-2026",
    [string]$CoordinatorSecret = "c10-internal-coordinator-secret"
)

$ErrorActionPreference = "Stop"
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = $utf8NoBom
$OutputEncoding = $utf8NoBom

$RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Push-Location $RepoRoot

. (Join-Path $RepoRoot "scripts/verification/Common.ps1")

$dpcTrim = $DpcBaseUrl.TrimEnd('/')
$coordHeaders = @{
    "Authorization"                 = "Bearer $Token"
    "X-Coordinator-Internal-Secret" = $CoordinatorSecret
    "Content-Type"                  = "application/json"
}

function Wait-DpcReady {
    for ($i = 0; $i -lt 45; $i++) {
        Start-Sleep -Milliseconds 400
        try {
            $r = Invoke-WebRequest -Uri "$dpcTrim/ready" -Method Get -TimeoutSec 2 -SkipHttpErrorCheck
            if ([int]$r.StatusCode -eq 200) { return }
        } catch {}
    }
    throw "API $dpcTrim/ready не перейшов у 200 OK"
}

function Invoke-FencingTrial([string]$fencingMode) {
    Write-Info "Запуск фази РПО О6.3 з FENCING=$fencingMode (coordinator-a + coordinator-b + etcd sandbox)..."
    $env:ALLOW_TEST_OVERRIDES = "true"
    $env:FENCING = $fencingMode
    $env:COORDINATOR_SANDBOX_MODE = "true"
    try {
        docker compose up -d --force-recreate app-a app-b | Out-Null
        docker compose restart nginx | Out-Null
        Wait-DpcReady
        docker compose stop coordinator-a coordinator-b | Out-Null
        Get-ChildItem (Join-Path $RepoRoot "faults/*pause_before_assign*") -Force -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        docker compose exec -T etcd etcdctl del /roles/assigner-sandbox | Out-Null

        $resetRes = Invoke-RestMethod -Uri "$dpcTrim/v1/internal/coordinator/sandbox/reset" -Method Post -Headers $coordHeaders

        # Озброюємо паузу на coordinator-a перед призначенням ресурсу
        Set-Content -Path (Join-Path $RepoRoot "faults/pause_before_assign_coordinator-a") -Value "1" -Encoding UTF8
        docker compose up -d --force-recreate coordinator-a | Out-Null

        $pausedReady = $false
        for ($w = 0; $w -lt 60; $w++) {
            Start-Sleep -Milliseconds 300
            $cLogs = (docker compose logs --tail=30 coordinator-a 2>&1) -join "`n"
            if ($cLogs -match 'prepared_assign_paused') { $pausedReady = $true; break }
        }
        if (-not $pausedReady) { throw "coordinator-a не зафіксував prepared_assign_paused (FENCING=$fencingMode)" }

        docker compose pause coordinator-a | Out-Null
        Start-Sleep -Milliseconds 1500
        docker compose up -d --force-recreate coordinator-b | Out-Null

        $bAssigned = $false
        for ($w = 0; $w -lt 60; $w++) {
            Start-Sleep -Milliseconds 350
            $hList = (Invoke-RestMethod -Uri "$dpcTrim/v1/history?include_isolated_test=true&limit=50" -Method Get -Headers $coordHeaders).items
            if ($hList | Where-Object { $_.is_isolated_test -eq $true -and $_.event_kind -eq "assign_accepted" -and $_.owner -eq "coordinator-b" }) {
                $bAssigned = $true; break
            }
        }
        if (-not $bAssigned) { throw "coordinator-b не перехопив роль та не виконав sandbox-призначення (FENCING=$fencingMode)" }

        docker compose unpause coordinator-a | Out-Null
        Start-Sleep -Seconds 8

        $chkSandbox = Invoke-RestMethod -Uri "$dpcTrim/v1/history/check?scope=unsafe_test" -Method Get -Headers $coordHeaders
        $chkProd    = Invoke-RestMethod -Uri "$dpcTrim/v1/history/check?scope=production" -Method Get -Headers $coordHeaders
        $histAfter  = (Invoke-RestMethod -Uri "$dpcTrim/v1/history?include_isolated_test=true&limit=50" -Method Get -Headers $coordHeaders).items | Where-Object { $_.is_isolated_test -eq $true }
        $aEvents    = @($histAfter | Where-Object { $_.owner -eq "coordinator-a" -and $_.event_kind -in @("assign_accepted", "assign_rejected") })
        $aLastKind  = if ($aEvents.Count -gt 0) { [string]$aEvents[-1].event_kind } else { "none" }
        $avail      = ((docker compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT seats || ',' || available FROM unsafe_fencing_sandbox_groups WHERE group_id='UNSAFE-SANDBOX-G1';") | Out-String).Trim()

        return [pscustomobject]@{
            fencing      = $fencingMode
            intentId     = $resetRes.intent_id
            aFinalEvent  = $aLastKind
            seatsAvail   = $avail
            sandboxOk    = [bool]$chkSandbox.ok
            violations   = $chkSandbox.violations.Count
            productionOk = [bool]$chkProd.ok
        }
    } finally {
        Remove-Item Env:ALLOW_TEST_OVERRIDES, Env:FENCING, Env:COORDINATOR_SANDBOX_MODE -ErrorAction SilentlyContinue
    }
}

$errors = 0
try {
    Write-Header "РПО О6.3: ДВА ЖИВІ КООРДИНАТОРИ + ETCD SANDBOX (FENCING=on vs FENCING=off)"

    $resOn  = Invoke-FencingTrial "on"
    $resOff = Invoke-FencingTrial "off"

    if ($resOn.aFinalEvent -eq "assign_rejected" -and $resOn.seatsAvail -eq "1,0" -and $resOn.sandboxOk -eq $true -and $resOn.productionOk -eq $true) {
        Write-Pass "РПО О6.3 (FENCING=on): застаріле покоління A відхилено (assign_rejected), seats/available=$($resOn.seatsAvail), unsafe_test ok=true, production ok=true"
    } else {
        Write-Host "  [FAIL] Помилка FENCING=on: event=$($resOn.aFinalEvent), seats=$($resOn.seatsAvail), sandboxOk=$($resOn.sandboxOk), prodOk=$($resOn.productionOk)" -ForegroundColor Red
        $errors++
    }

    if ($resOff.aFinalEvent -eq "assign_accepted" -and $resOff.seatsAvail -eq "1,-1" -and $resOff.sandboxOk -eq $false -and $resOff.violations -ge 1 -and $resOff.productionOk -eq $true) {
        Write-Pass "РПО О6.3 (FENCING=off): застарілий запис A прийнято без fencing (assign_accepted, seats/available=$($resOff.seatsAvail)), виявлено порушень=$($resOff.violations), production ok=true"
    } else {
        Write-Host "  [FAIL] Помилка FENCING=off: event=$($resOff.aFinalEvent), seats=$($resOff.seatsAvail), sandboxOk=$($resOff.sandboxOk), violations=$($resOff.violations), prodOk=$($resOff.productionOk)" -ForegroundColor Red
        $errors++
    }
} finally {
    Get-ChildItem (Join-Path $RepoRoot "faults/*pause_before_assign*") -Force -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    docker compose exec -T etcd etcdctl del /roles/assigner-sandbox 2>$null | Out-Null

    Write-Info "Відновлення штатного режиму: ALLOW_TEST_OVERRIDES=false, FENCING=on, COORDINATOR_SANDBOX_MODE=false..."
    $env:ALLOW_TEST_OVERRIDES = "false"
    $env:FENCING = "on"
    $env:COORDINATOR_SANDBOX_MODE = "false"
    try {
        docker compose up -d --force-recreate app-a app-b coordinator-a coordinator-b | Out-Null
        docker compose restart nginx | Out-Null
        Wait-DpcReady
    } finally {
        Remove-Item Env:ALLOW_TEST_OVERRIDES, Env:FENCING, Env:COORDINATOR_SANDBOX_MODE -ErrorAction SilentlyContinue
    }
    Pop-Location
}

if ($errors -gt 0) { exit 1 }
