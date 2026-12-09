<#
.SYNOPSIS
    Комплексний оркестратор автоматизованої верифікації ЛР1–ЛР6 (Web + РПО)
    Тема С10: «Запис на вибіркові дисципліни»
#>

param(
    [string]$BaseUrl = "http://localhost:8080",
    [string]$Token = "secret-c10-token-2026",
    [switch]$IncludeLab6Disruptive
)

$ErrorActionPreference = "Stop"
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = $utf8NoBom
$OutputEncoding = $utf8NoBom

$RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Push-Location $RepoRoot

$DockerExe = "docker"
if (-not (Get-Command "docker" -ErrorAction SilentlyContinue)) {
    if (Test-Path "C:\Program Files\Docker\Docker\resources\bin\docker.exe") {
        $DockerExe = "C:\Program Files\Docker\Docker\resources\bin\docker.exe"
    }
}

$verificationDir = Join-Path $RepoRoot "scripts/verification"
foreach ($mod in @(
    "Common.ps1",
    "Preflight.ps1",
    "DpcLab1.ps1",
    "WebLab1To3.ps1",
    "DpcLab2To4.ps1",
    "WebLab4.ps1",
    "JointScenario.ps1",
    "WebLab5To6.ps1",
    "DpcLab5.ps1",
    "DpcLab6.ps1"
)) {
    . (Join-Path $verificationDir $mod)
}

$Ctx = New-VerificationContext -BaseUrl $BaseUrl -DpcBaseUrl "http://localhost:8000" -Token $Token -RepoRoot $RepoRoot -DockerExe $DockerExe

Write-Header "СТАРТ КОМПЛЕКСНОЇ ПЕРЕВІРКИ ЛР1–ЛР6 (Тема С10: Web + РПО)"
Write-Info "Цільовий сервіс (Nginx): $($Ctx.BaseUrl)"

try {
    if (-not (Invoke-PreflightChecks $Ctx)) {
        exit 1
    }

    try {
        Write-Info "Активація контрольованого тестового режиму ALLOW_TEST_OVERRIDES=true..."
        if (-not (Set-TestOverridesMode $Ctx $true)) {
            Write-Fail $Ctx "Не вдалося активувати ALLOW_TEST_OVERRIDES=true"
            throw "Test mode activation failed"
        }
        $null = Invoke-RestMethod -Uri "$($Ctx.BaseUrl)/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Ctx.Headers

        Invoke-DpcLab1Checks $Ctx
        Invoke-WebLab1To3Checks $Ctx
        Invoke-DpcLab2To4Checks $Ctx
        Invoke-WebLab4Checks $Ctx
        Invoke-JointScenarioChecks $Ctx
    } finally {
        Stop-SpawnedClientServer $Ctx
        try { $null = Invoke-RestMethod -Uri "$($Ctx.BaseUrl)/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Ctx.Headers } catch {}
        Remove-Item (Join-Path $RepoRoot "faults/*") -Exclude ".gitkeep" -Force -ErrorAction SilentlyContinue
        Remove-Item Env:SIM_REJECT_SHARE, Env:FAULTS -ErrorAction SilentlyContinue
        try { & $DockerExe compose up -d publisher worker external-sim ray-worker ray-worker-2 spark-worker-1 gateway-a gateway-b stream etcd coordinator-a coordinator-b | Out-Null } catch {}

        Write-Info "Повернення середовища у штатно-захищений режим ALLOW_TEST_OVERRIDES=false..."
        if (Set-TestOverridesMode $Ctx $false) {
            Write-Pass "Захищений режим ALLOW_TEST_OVERRIDES=false успішно відновлено."
        } else {
            Write-Fail $Ctx "Не вдалося відновити захищений режим ALLOW_TEST_OVERRIDES=false!"
        }
    }

    Invoke-WebLab5To6Checks $Ctx
    Invoke-DpcLab5Checks $Ctx
    Invoke-DpcLab6Checks $Ctx
    if ($IncludeLab6Disruptive) {
        & pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $RepoRoot "scripts/verify_rolling_update.ps1") -BaseUrl $Ctx.BaseUrl
        if ($LASTEXITCODE -ne 0) { Write-Fail $Ctx "Помилка перевірки Web О6.4 (scripts/verify_rolling_update.ps1)" }
        & pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $RepoRoot "scripts/verify_fencing.ps1") -DpcBaseUrl $Ctx.DpcBaseUrl -Token $Ctx.Token
        if ($LASTEXITCODE -ne 0) { Write-Fail $Ctx "Помилка перевірки РПО О6.3 (scripts/verify_fencing.ps1)" }
    }
} finally {
    $Ctx.HttpClient.Dispose()
    Pop-Location
}

Write-Header "РЕЗУЛЬТАТ КОМПЛЕКСНОЇ ПЕРЕВІРКИ ЛР1–ЛР6"
if ($Ctx.ErrorCount -eq 0) {
    Write-Host "`n  Всі перевірки пройдено успішно (0 помилок).`n" -ForegroundColor Green
} else {
    Write-Host "`n  Виявлено $($Ctx.ErrorCount) помилок.`n" -ForegroundColor Red
    exit 1
}
