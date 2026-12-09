function Resolve-PythonCommand {
    foreach ($candidate in @("python3", "python", "py")) {
        $cmd = Get-Command $candidate -ErrorAction SilentlyContinue
        if ($null -eq $cmd) { continue }
        try {
            $verOut = & $candidate --version 2>$null
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($verOut)) {
                return $candidate
            }
        } catch { }
    }
    throw "Не знайдено жодного робочого інтерпретатора Python (python3 / python / py) в PATH."
}

function New-VerificationContext {
    param(
        [Parameter(Mandatory = $true)][string]$BaseUrl,
        [string]$DpcBaseUrl = "http://localhost:8000",
        [Parameter(Mandatory = $true)][string]$Token,
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$DockerExe
    )

    $httpClient = [System.Net.Http.HttpClient]::new()
    $httpClient.Timeout = [TimeSpan]::FromSeconds(15)
    $httpClient.DefaultRequestHeaders.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new("Bearer", $Token)

    return [pscustomobject]@{
        BaseUrl              = $BaseUrl.TrimEnd('/')
        DpcBaseUrl           = $DpcBaseUrl.TrimEnd('/')
        Token                = $Token
        RepoRoot             = $RepoRoot
        DockerExe            = $DockerExe
        PythonExe            = (Resolve-PythonCommand)
        HttpClient           = $httpClient
        Headers              = @{
            "Content-Type"  = "application/json"
            "Authorization" = "Bearer $Token"
        }
        ErrorCount           = 0
        WebTokenCache        = @{}
        SpawnedClientProcess = $null
    }
}

function Write-Header([string]$text) {
    Write-Host "`n================================================================================" -ForegroundColor Cyan
    Write-Host "  $text" -ForegroundColor Cyan
    Write-Host "================================================================================" -ForegroundColor Cyan
}

function Write-Pass([string]$text) {
    Write-Host "  [PASS] $text" -ForegroundColor Green
}

function Write-Fail($Ctx, [string]$text) {
    $Ctx.ErrorCount++
    Write-Host "  [FAIL] $text" -ForegroundColor Red
}

function Write-Info([string]$text) {
    Write-Host "  [INFO] $text" -ForegroundColor Gray
}

function Get-ResponseText($resp) {
    if ($null -eq $resp) { return "" }
    if ($resp -is [System.Net.Http.HttpResponseMessage]) {
        return $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    }
    if ($resp.Content -is [byte[]]) {
        return [System.Text.Encoding]::UTF8.GetString($resp.Content)
    }
    return [string]$resp.Content
}

function Ensure-ClientServerRunning($Ctx, [string]$ClientUrl = "http://localhost:3000/api.js") {
    try {
        $probe = Invoke-WebRequest -Uri $ClientUrl -Method Get -TimeoutSec 2 -SkipHttpErrorCheck
        if ([int]$probe.StatusCode -eq 200) {
            Write-Info "Клієнтський сервер на :3000 вже активний."
            return $true
        }
    } catch { }

    if (-not (Get-Command "node" -ErrorAction SilentlyContinue)) {
        Write-Fail $Ctx "CLI 'node' не знайдено в PATH — неможливо запустити client/serve.mjs."
        return $false
    }

    Write-Info "Автоматичний запуск клієнтського HTTP-сервера (node client/serve.mjs) на :3000..."
    $Ctx.SpawnedClientProcess = Start-Process -FilePath "node" -ArgumentList "client/serve.mjs" -WorkingDirectory $Ctx.RepoRoot -PassThru -WindowStyle Hidden
    for ($cw = 0; $cw -lt 20; $cw++) {
        Start-Sleep -Milliseconds 250
        try {
            $chk = Invoke-WebRequest -Uri $ClientUrl -Method Get -TimeoutSec 2 -SkipHttpErrorCheck
            if ([int]$chk.StatusCode -eq 200) {
                Write-Info "Тимчасовий клієнтський сервер на :3000 запущено (PID=$($Ctx.SpawnedClientProcess.Id))."
                return $true
            }
        } catch { }
    }
    return $false
}

function Stop-SpawnedClientServer($Ctx) {
    if ($null -ne $Ctx.SpawnedClientProcess -and -not $Ctx.SpawnedClientProcess.HasExited) {
        Write-Info "Зупинка тимчасового клієнтського сервера на :3000 (PID=$($Ctx.SpawnedClientProcess.Id))..."
        Stop-Process -Id $Ctx.SpawnedClientProcess.Id -Force -ErrorAction SilentlyContinue
        $Ctx.SpawnedClientProcess = $null
    }
}

function Get-WebToken($Ctx, [string]$login, [string]$password = $null) {
    if ($Ctx.WebTokenCache.ContainsKey($login)) {
        return $Ctx.WebTokenCache[$login]
    }
    $pwdValue = if (![string]::IsNullOrEmpty($password)) {
        $password
    } elseif ($login -in @("staff-1", "deanery")) {
        if (![string]::IsNullOrWhiteSpace($env:DEMO_STAFF_PASSWORD)) { $env:DEMO_STAFF_PASSWORD } else { "StaffPass2026!" }
    } else {
        if (![string]::IsNullOrWhiteSpace($env:DEMO_STUDENT_PASSWORD)) { $env:DEMO_STUDENT_PASSWORD } else { "StudentPass2026!" }
    }
    $body = @{ login = $login; password = $pwdValue } | ConvertTo-Json
    $resp = Invoke-RestMethod -Uri "$($Ctx.BaseUrl)/v1/auth/login" -Method Post -ContentType "application/json" -Body $body
    $tok = [string]$resp.access_token
    if ([string]::IsNullOrWhiteSpace($tok)) {
        throw "Failed to obtain Web Bearer token for '$login'"
    }
    $Ctx.WebTokenCache[$login] = $tok
    return $tok
}

function Get-WebEnrollmentHeaders($Ctx, [string]$studentId, [string]$ik = $null) {
    $key = if ([string]::IsNullOrWhiteSpace($ik)) { "web-$studentId-$([System.Guid]::NewGuid().ToString('N'))" } else { $ik }
    $webTok = Get-WebToken $Ctx $studentId
    return @{
        "Content-Type"    = "application/json"
        "Authorization"   = "Bearer $webTok"
        "Idempotency-Key" = $key
    }
}

function Set-TestOverridesMode($Ctx, [bool]$enable) {
    $val = if ($enable) { "true" } else { "false" }
    $env:ALLOW_TEST_OVERRIDES = $val
    & $Ctx.DockerExe compose up -d app-a app-b | Out-Null
    & $Ctx.DockerExe compose restart nginx | Out-Null
    Remove-Item Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue

    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 300
        try {
            $m = Invoke-RestMethod -Uri "$($Ctx.BaseUrl)/metrics" -Method Get -Headers $Ctx.Headers -TimeoutSec 2
            if ($null -ne $m.configuration -and [bool]$m.configuration.allow_test_overrides -eq $enable) {
                return $true
            }
        } catch { }
    }
    return $false
}

function Restart-AppWithConfig($Ctx, [string]$engine, [string]$model) {
    if (![string]::IsNullOrEmpty($engine)) { $env:QUEUE_ENGINE = $engine }
    if (![string]::IsNullOrEmpty($model)) { $env:EXECUTION_MODEL = $model }
    $env:ALLOW_TEST_OVERRIDES = "true"
    & $Ctx.DockerExe compose up -d --force-recreate app-a | Out-Null
    & $Ctx.DockerExe compose restart nginx | Out-Null
    Remove-Item Env:QUEUE_ENGINE -ErrorAction SilentlyContinue
    Remove-Item Env:EXECUTION_MODEL -ErrorAction SilentlyContinue
    Remove-Item Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue

    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 300
        try {
            $m = Invoke-RestMethod -Uri "$($Ctx.BaseUrl)/metrics" -Method Get -Headers $Ctx.Headers -TimeoutSec 2
            $engineMatch = [string]::IsNullOrEmpty($engine) -or ($m.configuration.queue_engine -eq $engine)
            $modelMatch  = [string]::IsNullOrEmpty($model) -or ($m.configuration.execution_model -eq $model)
            if ($engineMatch -and $modelMatch) { return $true }
        } catch { }
    }
    return $false
}

function Compare-SparkRowsWithReference($sparkRows, $refRows) {
    $refMap = @{}
    foreach ($rr in $refRows) { $refMap["$($rr.level)|$($rr.entity_id)"] = $rr }
    $diffs = 0
    if ($sparkRows.Count -ne $refRows.Count) { return 9999 }
    foreach ($sr in $sparkRows) {
        $k = "$($sr.level)|$($sr.entity_id)"
        if (-not $refMap.ContainsKey($k)) { $diffs++; continue }
        $rr = $refMap[$k]
        if ([long]$sr.enrolled_count -ne [long]$rr.enrolled_count -or
            [long]$sr.capacity -ne [long]$rr.capacity -or
            [Math]::Abs([double]$sr.occupancy_ratio - [double]$rr.occupancy_ratio) -gt 1.0e-6) {
            $diffs++
        }
    }
    return $diffs
}

function Invoke-DrainWait($Ctx, [int]$expectedProcessed) {
    for ($w = 0; $w -lt 60; $w++) {
        Start-Sleep -Milliseconds 250
        $mDrain = Invoke-RestMethod -Uri "$($Ctx.BaseUrl)/metrics" -Method Get -Headers $Ctx.Headers
        if ($mDrain.queue_length -eq 0 -and
            $mDrain.in_processing -eq 0 -and
            ($mDrain.counters.total_done + $mDrain.counters.total_rejected) -ge $expectedProcessed) {
            break
        }
    }
}
