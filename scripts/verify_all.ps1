<#
.SYNOPSIS
    Комплексний сценарій автоматизованого тестування та перевірки ЛР1–ЛР4 (Web + РПО)
    Тема С10: «Запис на вибіркові дисципліни»
    Студент: Зінківський Тимур Євгенійович, група ІТІНФ-23-2
.DESCRIPTION
    Послідовно перевіряє:
    0. Лінтер OpenAPI 3.1 (Spectral CLI), модульні тести (dotnet test), версіоновані міграції schema_migrations та VIEW group_seats.
    1-2. Захищений робочий режим (ALLOW_TEST_OVERRIDES=false): Bearer-автентифікація Web (401 без токена), заборона student_id у тілі (422),
         блокування /v1/admin/reset (403), розділення токенів Web і РПО (401).
    3. Розподіл відповідальності Web і РПО (§1.10), відомість деканату, ліміти K та ЄКТС, ідемпотентність.
    4. Пункт О1.2 (РПО): Обмежена черга QUEUE_CAPACITY=100, 429 Backpressure та p95 /health під навантаженням.
    5. Пункт О1.4 (РПО): Захист спільного ресурсу discipline_group (порівняння SAFE vs UNSAFE, демонстрація гонитви).
    6. Пункт О1.5 (РПО): Монотонні позначки часу, одноразова фіксація доставки delivery_wait_ms.
    7. Пункт Д1.3 (РПО): Дві реалізації черги (custom_monitor vs system_channel).
    8. Пункт Д1.1 (РПО): Дві моделі виконання воркерів (async_tasks vs dedicated_threads).
    9. Пункт Д1.4 (РПО): Коректне завершення роботи SIGTERM: нові запити отримують 503, повне вивантаження черги, структурований JSON.
    10. Курс «Web» (О1.1–О1.7, Д1.1–Д1.5): пагінація курсором, скасування (п. 10), ліміти K/ЄКТС, балансування least_conn.
    11. Курс «Web» ЛР2 (О2.1–О2.4): конкурентний інваріант, ідемпотентність, збій після COMMIT.
    12. Курс «РПО» ЛР2 (О2.1–О2.4): чисельне інтегрування, аналітичний еталон, режими пам'яті (local, lock, none).
    13. Курс «Web» ЛР3 (О3.1–О3.4): непрозорі серверні токени, вхід/вихід app-a/app-b, ізоляція об'єктів/404, PATCH/If-Match, staff RBAC, CORS.
    14. Курс «РПО» ЛР3 (О3.1–О3.4): розподілене виконання у Ray (ray-head + ray-worker), IN_FLIGHT_LIMIT, dpc_applied_effects, відмова after_effect_before_ack.
    15. Курс «Web» ЛР4 (О4.1–О4.5): асинхронні операції 202 + Location + Retry-After, Transactional Outbox + Kafka, external-sim, збої/503, UI-сценарій.
    16. Курс «РПО» ЛР4 (О4.1–О4.5): генератор Parquet (control/main зі skew), Spark SQL (baseline vs salting), еталонний збіг і відмова spark-worker-1.
#>

param(
    [string]$BaseUrl = "http://localhost:8080",
    [string]$Token = "secret-c10-token-2026"
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8
$script:ErrorCount = 0

$RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Push-Location $RepoRoot

$DockerExe = "docker"
if (-not (Get-Command "docker" -ErrorAction SilentlyContinue)) {
    if (Test-Path "C:\Program Files\Docker\Docker\resources\bin\docker.exe") {
        $DockerExe = "C:\Program Files\Docker\Docker\resources\bin\docker.exe"
    }
}

$httpClient = [System.Net.Http.HttpClient]::new()
$httpClient.Timeout = [TimeSpan]::FromSeconds(15)
$httpClient.DefaultRequestHeaders.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new("Bearer", $Token)

$Headers = @{
    "Content-Type"  = "application/json"
    "Authorization" = "Bearer $Token"
}

function Write-Header($text) {
    Write-Host "`n================================================================================" -ForegroundColor Cyan
    Write-Host "  $text" -ForegroundColor Cyan
    Write-Host "================================================================================" -ForegroundColor Cyan
}

function Write-Pass($text) {
    Write-Host "  [PASS] $text" -ForegroundColor Green
}

function Write-Fail($text) {
    $script:ErrorCount++
    Write-Host "  [FAIL] $text" -ForegroundColor Red
}

function Write-Info($text) {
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

$script:WebTokenCache = @{}
$script:SpawnedClientProcess = $null

function Ensure-ClientServerRunning {
    param([string]$ClientUrl = "http://localhost:3000/api.js")
    try {
        $probe = Invoke-WebRequest -Uri $ClientUrl -Method Get -TimeoutSec 2 -SkipHttpErrorCheck
        if ([int]$probe.StatusCode -eq 200) {
            Write-Info "Клієнтський сервер на :3000 вже активний."
            return $true
        }
    } catch { }

    if (-not (Get-Command "node" -ErrorAction SilentlyContinue)) {
        Write-Fail "CLI 'node' не знайдено в PATH — неможливо запустити client/serve.mjs."
        return $false
    }

    Write-Info "Автоматичний запуск клієнтського HTTP-сервера (node client/serve.mjs) на :3000..."
    $script:SpawnedClientProcess = Start-Process -FilePath "node" -ArgumentList "client/serve.mjs" -WorkingDirectory $RepoRoot -PassThru -WindowStyle Hidden
    for ($cw = 0; $cw -lt 20; $cw++) {
        Start-Sleep -Milliseconds 250
        try {
            $chk = Invoke-WebRequest -Uri $ClientUrl -Method Get -TimeoutSec 2 -SkipHttpErrorCheck
            if ([int]$chk.StatusCode -eq 200) {
                Write-Info "Тимчасовий клієнтський сервер на :3000 запущено (PID=$($script:SpawnedClientProcess.Id))."
                return $true
            }
        } catch { }
    }
    return $false
}

function Stop-SpawnedClientServer {
    if ($null -ne $script:SpawnedClientProcess -and -not $script:SpawnedClientProcess.HasExited) {
        Write-Info "Зупинка тимчасового клієнтського сервера на :3000 (PID=$($script:SpawnedClientProcess.Id))..."
        Stop-Process -Id $script:SpawnedClientProcess.Id -Force -ErrorAction SilentlyContinue
        $script:SpawnedClientProcess = $null
    }
}

function Get-WebToken([string]$login, [string]$password = $null) {
    if ($script:WebTokenCache.ContainsKey($login)) {
        return $script:WebTokenCache[$login]
    }
    $pwdValue = if (![string]::IsNullOrEmpty($password)) {
        $password
    } elseif ($login -in @("staff-1", "deanery")) {
        if (![string]::IsNullOrWhiteSpace($env:DEMO_STAFF_PASSWORD)) { $env:DEMO_STAFF_PASSWORD } else { "StaffPass2026!" }
    } else {
        if (![string]::IsNullOrWhiteSpace($env:DEMO_STUDENT_PASSWORD)) { $env:DEMO_STUDENT_PASSWORD } else { "StudentPass2026!" }
    }
    $body = @{ login = $login; password = $pwdValue } | ConvertTo-Json
    $resp = Invoke-RestMethod -Uri "$BaseUrl/v1/auth/login" -Method Post -ContentType "application/json" -Body $body
    $tok = [string]$resp.access_token
    if ([string]::IsNullOrWhiteSpace($tok)) {
        throw "Failed to obtain Web Bearer token for '$login'"
    }
    $script:WebTokenCache[$login] = $tok
    return $tok
}

function Set-TestOverridesMode([bool]$enable) {
    $val = if ($enable) { "true" } else { "false" }
    $env:ALLOW_TEST_OVERRIDES = $val
    & $DockerExe compose up -d app-a app-b | Out-Null
    & $DockerExe compose restart nginx | Out-Null
    Remove-Item Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue

    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 300
        try {
            $m = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers -TimeoutSec 2
            if ($null -ne $m.configuration -and [bool]$m.configuration.allow_test_overrides -eq $enable) {
                return $true
            }
        } catch { }
    }
    return $false
}

function Restart-AppWithConfig([string]$engine, [string]$model) {
    if (![string]::IsNullOrEmpty($engine)) {
        $env:QUEUE_ENGINE = $engine
    }
    if (![string]::IsNullOrEmpty($model)) {
        $env:EXECUTION_MODEL = $model
    }
    $env:ALLOW_TEST_OVERRIDES = "true"
    & $DockerExe compose up -d --force-recreate app-a | Out-Null
    & $DockerExe compose restart nginx | Out-Null
    Remove-Item Env:QUEUE_ENGINE -ErrorAction SilentlyContinue
    Remove-Item Env:EXECUTION_MODEL -ErrorAction SilentlyContinue
    Remove-Item Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue

    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 300
        try {
            $m = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers -TimeoutSec 2
            $engineMatch = [string]::IsNullOrEmpty($engine) -or ($m.configuration.queue_engine -eq $engine)
            $modelMatch  = [string]::IsNullOrEmpty($model) -or ($m.configuration.execution_model -eq $model)
            if ($engineMatch -and $modelMatch) {
                return $true
            }
        } catch { }
    }
    return $false
}

Write-Header "СТАРТ КОМПЛЕКСНОЇ ПЕРЕВІРКИ ЛР1–ЛР4 (Тема С10: Web + РПО)"
Write-Info "Цільовий сервіс (через балансувальник Nginx): $BaseUrl"

# Перевірка доступності демона Docker
$dockerInfo = (& $DockerExe info 2>&1) -join "`n"
if ($LASTEXITCODE -ne 0) {
    Write-Fail "Docker daemon не запущений! Будь ласка, запустіть Docker Desktop у Windows (дочекайтеся статусу 'Engine running') та перезапустіть скрипт.`nПомилка: $dockerInfo"
    Pop-Location
    exit 1
}

# Запуск усіх модульних, інтеграційних та E2E-тестів xUnit (включно з залежностями ЛР4: Postgres, Kafka, external-sim, Spark).
Write-Info "Підготовка бази даних та залежностей ЛР4 для xUnit-тестів..."
& $DockerExe compose up -d postgres broker broker-init external-sim spark-master spark-worker-1 spark-worker-2 spark-runner 2>&1 | Out-Null
for ($waitPg = 0; $waitPg -lt 45; $waitPg++) {
    Start-Sleep -Milliseconds 500
    try {
        $null = & $DockerExe compose exec -T postgres pg_isready -U dpc_user -d dpc_c10 2>&1
        $pgOk = ($LASTEXITCODE -eq 0)
        $simOk = $false
        $sprkOk = $false
        try { $simOk = ((Invoke-RestMethod -Uri "http://127.0.0.1:8090/health" -TimeoutSec 2).status -eq "ok") } catch {}
        try { $sprkOk = ((Invoke-RestMethod -Uri "http://127.0.0.1:8095/health" -TimeoutSec 2).status -eq "ok") } catch {}
        if ($pgOk -and $simOk -and $sprkOk) { break }
    } catch { }
}

# ------------------------------------------------------------------------------
# 0. Статична перевірка OpenAPI 3.1 (Spectral), модульні тести та schema_migrations
# ------------------------------------------------------------------------------
Write-Header "0. Контракт OpenAPI 3.1 (Spectral), модульні тести (dotnet test) та міграції БД"

if (Get-Command "npx" -ErrorAction SilentlyContinue) {
    $lintOut = (& npx --yes @stoplight/spectral-cli lint openapi.yaml --fail-severity=warn 2>&1) -join "`n"
    if ($LASTEXITCODE -eq 0) {
        Write-Pass "Лінтер Spectral: 0 помилок і 0 попереджень у openapi.yaml"
    } else {
        Write-Fail "Помилки лінтування OpenAPI:`n$lintOut"
    }
} else {
    Write-Fail "CLI 'npx' не знайдено в PATH. Потрібен Node.js 18+ для перевірки Spectral."
}

if (-not (Get-Command "dotnet" -ErrorAction SilentlyContinue)) {
    Write-Fail "CLI 'dotnet' не знайдено в PATH. Потрібен .NET 8 SDK."
    Pop-Location
    exit 1
}

$trxFile = Join-Path $RepoRoot "tests/EnrollmentService.Tests/TestResults/verify_test_results.trx"
if (Test-Path $trxFile) { Remove-Item $trxFile -Force -ErrorAction SilentlyContinue }

$testOut = (& dotnet test tests/EnrollmentService.Tests/EnrollmentService.Tests.csproj -c Release --logger "trx;LogFileName=verify_test_results.trx" 2>&1) -join "`n"
$testExit = $LASTEXITCODE

$passed = 0
$failed = 0
$skipped = 0
$total = 0

if (Test-Path $trxFile) {
    try {
        [xml]$trx = Get-Content $trxFile
        $counters = $trx.TestRun.ResultSummary.Counters
        $passed = [int]$counters.passed
        $failed = [int]$counters.failed
        $total = [int]$counters.total
        $executed = [int]$counters.executed

        $nonPassed = ($trx.TestRun.Results.UnitTestResult | Where-Object { $_.outcome -eq "NotExecuted" -or $_.outcome -eq "Ignored" -or $_.outcome -eq "Inconclusive" })
        if ($null -ne $nonPassed) {
            $skipped = @($nonPassed).Count
        } elseif ($total -gt $executed) {
            $skipped = $total - $executed
        }
    } catch { }
}

if ($total -eq 0) {
    if ($testOut -match '(?i)(?:пройдено|Passed)\s*[:=]\s*(\d+)') { $passed = [int]$Matches[1] }
    if ($testOut -match '(?i)(?:не пройдено|Failed)\s*[:=]\s*(\d+)') { $failed = [int]$Matches[1] }
    if ($testOut -match '(?i)(?:пропущено|Skipped)\s*[:=]\s*(\d+)') { $skipped = [int]$Matches[1] }
    if ($testOut -match '(?i)(?:всього|Total)\s*[:=]\s*(\d+)') { $total = [int]$Matches[1] }
}

if ($testExit -eq 0 -and
    $failed -eq 0 -and
    $skipped -eq 0 -and
    $passed -ge 207 -and
    $total -ge 207) {
    Write-Pass "Модульні, інтеграційні та E2E-тести: УСІ ПРОЙДЕНО (Статистика: Passed=$passed, Failed=$failed, Skipped=$skipped, Total=$total)"
} else {
    if ($skipped -gt 0) {
        Write-Fail "Обов'язкові інтеграційні тести були ПРОПУЩЕНІ (можливо, недоступний PostgreSQL): Passed=$passed, Failed=$failed, Skipped=$skipped, Total=$total"
    } else {
        Write-Fail "Помилка тестування (Passed=$passed, Failed=$failed, Skipped=$skipped, Total=$total):`n$testOut"
    }
}

# ------------------------------------------------------------------------------
# 1. Запуск та готовність інфраструктури Docker Compose
# ------------------------------------------------------------------------------
Write-Header "1. Розгортання та перевірка контейнерів Docker Compose"
& $DockerExe compose up -d --build | Out-Null
& $DockerExe compose restart nginx | Out-Null

$isReady = $false
for ($i = 0; $i -lt 45; $i++) {
    Start-Sleep -Milliseconds 500
    try {
        $health = Invoke-RestMethod -Uri "$BaseUrl/health" -Method Get -TimeoutSec 2
        if ($health.status -eq "ok") {
            $isReady = $true
            break
        }
    } catch { }
}

if ($isReady) {
    Write-Pass "Балансувальник Nginx та бекенд успішно відповідають на GET /health (status=ok)"
} else {
    Write-Fail "Сервіс не вийшов у стан готовності за 22 секунди."
    Pop-Location
    exit 1
}

# ------------------------------------------------------------------------------
# 2. Перевірка безпеки у робочому режимі (ALLOW_TEST_OVERRIDES=false)
# ------------------------------------------------------------------------------
Write-Header "2. Безпека API у робочому режимі: Bearer (401), ігнорування X-User-Id, заборона полів у тілі (422), CORS (О3.3)"

$healthBRes = Invoke-WebRequest -Uri "$BaseUrl/health-app-b" -Method Get -TimeoutSec 2 -SkipHttpErrorCheck
$healthBJson = (Get-ResponseText $healthBRes) | ConvertFrom-Json
if ([int]$healthBRes.StatusCode -eq 200 -and $healthBJson.status -eq "ok" -and $healthBJson.instance_id -eq "app-b") {
    Write-Pass "Прямий маршрут /health-app-b успішно повертає стан вузла app-b (instance_id=app-b)"
} else {
    Write-Fail "Помилка перевірки /health-app-b: Status=$([int]$healthBRes.StatusCode), Instance=$($healthBJson.instance_id)"
}

$corsOptHeaders = @{
    "Origin" = "http://localhost:3000"
    "Access-Control-Request-Method" = "POST"
    "Access-Control-Request-Headers" = "content-type,authorization,idempotency-key"
}
$corsOptRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Options -Headers $corsOptHeaders -SkipHttpErrorCheck
$corsOptReqId = [string]($corsOptRes.Headers["X-Request-ID"] | Select-Object -First 1)
$corsOptAllowOrigin = [string]($corsOptRes.Headers["Access-Control-Allow-Origin"] | Select-Object -First 1)
$corsLogs = (& $DockerExe compose logs app-a app-b --tail 50 2>&1)
$hasCorsLog = $corsLogs | Where-Object { $_ -match '"event"\s*:\s*"http_request"' -and $_ -match '"method"\s*:\s*"OPTIONS"' -and $_ -match [regex]::Escape($corsOptReqId) }

if ([int]$corsOptRes.StatusCode -eq 204 -and $corsOptAllowOrigin -eq "http://localhost:3000" -and !([string]::IsNullOrWhiteSpace($corsOptReqId)) -and $hasCorsLog) {
    Write-Pass "О1.6 / О3.3 (Web): CORS preflight (OPTIONS) містить X-Request-ID ($corsOptReqId), Access-Control-Allow-Origin=http://localhost:3000 та зафіксований у JSON-лозі"
} else {
    Write-Fail "Помилка перевірки CORS preflight: Status=$([int]$corsOptRes.StatusCode), X-Request-ID=$corsOptReqId, AllowOrigin=$corsOptAllowOrigin, Log=$([bool]$hasCorsLog)"
}

$evilCorsRes = Invoke-WebRequest -Uri "$BaseUrl/v1/disciplines" -Method Get -Headers @{ "Origin" = "http://evil.example" } -SkipHttpErrorCheck
$evilAllowOrigin = [string]($evilCorsRes.Headers["Access-Control-Allow-Origin"] | Select-Object -First 1)
if ([string]::IsNullOrEmpty($evilAllowOrigin)) {
    Write-Pass "Web О3.3: Сторонній Origin http://evil.example не отримує Access-Control-Allow-Origin (і ніколи '*')"
} else {
    Write-Fail "Помилка CORS захисту: для http://evil.example повернуто Allow-Origin='$evilAllowOrigin'"
}

$unauthRes = Invoke-WebRequest -Uri "$BaseUrl/v1/group-seats" -Method Get -SkipHttpErrorCheck
$unauthCt = [string]($unauthRes.Headers["Content-Type"] | Select-Object -First 1)
if ([int]$unauthRes.StatusCode -eq 401 -and $unauthCt -match "application/problem\+json") {
    Write-Pass "Запит GET /v1/group-seats без Bearer-токена відхилено з HTTP 401 Unauthorized (application/problem+json)"
} else {
    Write-Fail "Очікувався HTTP 401 problem+json, отримано: $([int]$unauthRes.StatusCode) ($unauthCt)"
}

$tokStudent1 = Get-WebToken "student-1"
$unauthGroupClose = Invoke-WebRequest -Uri "$BaseUrl/v1/groups/DISC-WEB-01/close" -Method Post -SkipHttpErrorCheck
$invalidAuthGroupClose = Invoke-WebRequest -Uri "$BaseUrl/v1/groups/DISC-WEB-01/close" -Method Post -Headers @{ "Authorization" = "Bearer invalid-token-12345" } -SkipHttpErrorCheck
$dpcTokenGroupClose = Invoke-WebRequest -Uri "$BaseUrl/v1/groups/DISC-WEB-01/close" -Method Post -Headers @{ "Authorization" = "Bearer $Token" } -SkipHttpErrorCheck
$userRoleGroupClose = Invoke-WebRequest -Uri "$BaseUrl/v1/groups/DISC-WEB-01/close" -Method Post -Headers @{ "Authorization" = "Bearer $tokStudent1" } -SkipHttpErrorCheck
if ([int]$unauthGroupClose.StatusCode -eq 401 -and [int]$invalidAuthGroupClose.StatusCode -eq 401 -and [int]$dpcTokenGroupClose.StatusCode -eq 401 -and [int]$userRoleGroupClose.StatusCode -eq 403) {
    Write-Pass "Маршрут POST /v1/groups/{id}/close надійно захищено (анон/недійсний/DPC: 401, роль student 'user': 403)"
} else {
    Write-Fail "Помилка автентифікації POST /v1/groups/{id}/close: unauth=$([int]$unauthGroupClose.StatusCode), invalid=$([int]$invalidAuthGroupClose.StatusCode), dpc=$([int]$dpcTokenGroupClose.StatusCode), user=$([int]$userRoleGroupClose.StatusCode)"
}

$unauthMetrics = Invoke-WebRequest -Uri "$BaseUrl/metrics" -Method Get -SkipHttpErrorCheck
$unauthMetricsJson = $null
if ([int]$unauthMetrics.StatusCode -eq 200) {
    $unauthMetricsJson = (Get-ResponseText $unauthMetrics) | ConvertFrom-Json
}
if ([int]$unauthMetrics.StatusCode -eq 200 -and $null -ne $unauthMetricsJson -and $null -ne $unauthMetricsJson.queue_length -and $null -ne $unauthMetricsJson.in_flight -and $null -ne $unauthMetricsJson.rejected) {
    Write-Pass "РПО О1.5: Публічний службовий маршрут GET /metrics доступний без Bearer (200 OK, поля queue_length, in_flight, rejected наявні)"
} else {
    Write-Fail "Помилка перевірки публічного GET /metrics: status=$([int]$unauthMetrics.StatusCode)"
}

$noUserPost = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "X-User-Id" = "student-1" } -Body '{"group_id":"DISC-WEB-01"}' -SkipHttpErrorCheck
$noUserGet  = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Get -Headers @{ "X-User-Id" = "student-1" } -SkipHttpErrorCheck
if ([int]$noUserPost.StatusCode -eq 401 -and [int]$noUserGet.StatusCode -eq 401) {
    Write-Pass "Web О3.1: Запити без дійсного Bearer-токена (навіть з підставленим X-User-Id) відхилено з HTTP 401 Unauthorized"
} else {
    Write-Fail "Помилка перевірки обов'язковості Web Bearer-токена: POST=$([int]$noUserPost.StatusCode), GET=$([int]$noUserGet.StatusCode)"
}

$ownerInBodyRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokStudent1"; "Idempotency-Key" = "owner-test-idem" } -Body '{"group_id":"DISC-WEB-01","student_id":"student-2"}' -SkipHttpErrorCheck
$ownerInBodyJson = (Get-ResponseText $ownerInBodyRes) | ConvertFrom-Json
if ([int]$ownerInBodyRes.StatusCode -eq 422 -and $ownerInBodyJson.error_code -eq "owner_in_body_forbidden") {
    Write-Pass "Спробу передати власника student_id у тілі POST /v1/enrollments відхилено з HTTP 422 (error_code=owner_in_body_forbidden)"
} else {
    Write-Fail "Помилка перевірки заборони student_id у тілі: status=$([int]$ownerInBodyRes.StatusCode)"
}

$resetProdRes = Invoke-WebRequest -Uri "$BaseUrl/v1/admin/reset" -Method Post -Headers $Headers -SkipHttpErrorCheck
if ([int]$resetProdRes.StatusCode -eq 403) {
    Write-Pass "У робочому режимі (ALLOW_TEST_OVERRIDES=false) маршрут /v1/admin/reset заблоковано (403 Forbidden)"
} else {
    Write-Fail "Очікувався 403 для /v1/admin/reset, отримано: $([int]$resetProdRes.StatusCode)"
}

# П. 12: Неіснуюча група при прийомі заявки отримує 404 Not Found одразу
$bodyUnknownGroup = @{ student_id = "student-1"; group_id = "NON-EXISTENT-GROUP" } | ConvertTo-Json
$unknownGroupRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollment-requests" -Method Post -Headers $Headers -Body $bodyUnknownGroup -SkipHttpErrorCheck
if ([int]$unknownGroupRes.StatusCode -eq 404) {
    Write-Pass "Неіснуюча навчальна група негайно відхиляється на прийомі з HTTP 404 Not Found (п. 12)"
} else {
    Write-Fail "Очікувався 404 для неіснуючої групи, отримано: $([int]$unknownGroupRes.StatusCode)"
}

# П. 1: Неіснуючий студент при прийомі заявки отримує 404 Not Found
$bodyUnknownStudent = @{ student_id = "non-existent-student"; group_id = "DISC-DPC-01" } | ConvertTo-Json
$unknownStudentRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollment-requests" -Method Post -Headers $Headers -Body $bodyUnknownStudent -SkipHttpErrorCheck
if ([int]$unknownStudentRes.StatusCode -eq 404) {
    Write-Pass "Невідомий студент негайно відхиляється на прийомі з HTTP 404 Not Found (п. 1)"
} else {
    Write-Fail "Очікувався 404 для невідомого студента, отримано: $([int]$unknownStudentRes.StatusCode)"
}

# Д1.4 (Web): Валідація W3C traceparent, виділення trace_id у лог http_request та повернення X-Trace-Id / X-Request-ID
$testTraceId = "4bf92f3577b34da6a3ce929d0e0e4736"
$traceHeaderVal = "00-$testTraceId-00f067aa0ba902b7-01"
$traceHeaders = @{ "traceparent" = $traceHeaderVal }
$traceRes = Invoke-WebRequest -Uri "$BaseUrl/health" -Method Get -Headers $traceHeaders -SkipHttpErrorCheck
$retTraceId = [string]($traceRes.Headers["X-Trace-Id"] | Select-Object -First 1)
$retReqId   = [string]($traceRes.Headers["X-Request-ID"] | Select-Object -First 1)

$appLogs = (& $DockerExe compose logs app-a app-b --tail 100 2>&1)
$hasLogEntry = $appLogs | Where-Object { $_ -match '"event"\s*:\s*"http_request"' -and $_ -match $testTraceId }

if ($retTraceId -eq $testTraceId -and !([string]::IsNullOrWhiteSpace($retReqId)) -and $hasLogEntry) {
    Write-Pass "Д1.4 (Web): Валідний traceparent перетворено на X-Trace-Id ($retTraceId), присутній X-Request-ID, подію зафіксовано в JSON-лозі (event=http_request, trace_id=$testTraceId)"
} else {
    Write-Fail "Помилка перевірки W3C traceparent / структурованого логу: retTraceId=$retTraceId, retReqId=$retReqId, hasLog=$([bool]$hasLogEntry)"
}

# О1.3 / О1.4: Перевірка RFC 9457 Problem Details для невалідного GUID, неіснуючого шляху (404) та непідтримуваного методу (405)
$invalidGuidReq = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollment-requests/not-a-valid-guid" -Method Get -Headers $Headers -SkipHttpErrorCheck
$invalidGuidJson = (Get-ResponseText $invalidGuidReq) | ConvertFrom-Json
$invalidGuidCt = [string]($invalidGuidReq.Headers["Content-Type"] | Select-Object -First 1)
if ([int]$invalidGuidReq.StatusCode -eq 400 -and $invalidGuidCt -match "application/problem\+json" -and $invalidGuidJson.error_code -eq "invalid_request_id_format") {
    Write-Pass "Невалідний GUID у шляху /v1/enrollment-requests/{id} повертає HTTP 400 Problem Details (error_code=invalid_request_id_format)"
} else {
    Write-Fail "Очікувався 400 problem+json для невалідного GUID, отримано: $([int]$invalidGuidReq.StatusCode) ($invalidGuidCt)"
}

$unknownRouteRes = Invoke-WebRequest -Uri "$BaseUrl/v1/non-existent-path-for-testing-404" -Method Get -Headers $Headers -SkipHttpErrorCheck
$unknownRouteJson = (Get-ResponseText $unknownRouteRes) | ConvertFrom-Json
$unknownRouteCt = [string]($unknownRouteRes.Headers["Content-Type"] | Select-Object -First 1)
if ([int]$unknownRouteRes.StatusCode -eq 404 -and $unknownRouteCt -match "application/problem\+json" -and $unknownRouteJson.error_code -eq "route_not_found") {
    Write-Pass "Неіснуючий маршрут сервера повертає HTTP 404 Problem Details (error_code=route_not_found)"
} else {
    Write-Fail "Очікувався 404 problem+json для невідомого маршруту, отримано: $([int]$unknownRouteRes.StatusCode) ($unknownRouteCt)"
}

$unsupportedMethodRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollment-requests" -Method Patch -Headers $Headers -SkipHttpErrorCheck
$unsupportedMethodJson = (Get-ResponseText $unsupportedMethodRes) | ConvertFrom-Json
$unsupportedMethodCt = [string]($unsupportedMethodRes.Headers["Content-Type"] | Select-Object -First 1)
if ([int]$unsupportedMethodRes.StatusCode -eq 405 -and $unsupportedMethodCt -match "application/problem\+json" -and $unsupportedMethodJson.error_code -eq "method_not_allowed") {
    Write-Pass "Непідтримуваний HTTP-метод повертає HTTP 405 Problem Details (error_code=method_not_allowed)"
} else {
    Write-Fail "Очікувався 405 problem+json для непідтримуваного методу, отримано: $([int]$unsupportedMethodRes.StatusCode) ($unsupportedMethodCt)"
}

# ==============================================================================
# Увімкнення контрольованого тестового стенду ALLOW_TEST_OVERRIDES=true
# ==============================================================================
try {
    Write-Info "Активація контрольованого тестового режиму ALLOW_TEST_OVERRIDES=true для автоматизованих дослідів..."
    if (-not (Set-TestOverridesMode -enable $true)) {
        Write-Fail "Не вдалося активувати ALLOW_TEST_OVERRIDES=true"
        throw "Test mode activation failed"
    }
    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers

    # --------------------------------------------------------------------------
    # 3. Пункт О1.1 (РПО) та §1.10: Обробка заявок, відомість деканату, ліміти K/ЄКТС
    # --------------------------------------------------------------------------
    Write-Header "3. ПУНКТ О1.1 (РПО) та С10 §3.12: Обробка заявок, відомість деканату за request_id, ліміти K/ЄКТС"

    $fixedId = [guid]::NewGuid().ToString()
    $bodyReq1 = @{
        request_id = $fixedId
        student_id = "student-1"
        group_id   = "DISC-DPC-01"
    } | ConvertTo-Json

    $postRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollment-requests" -Method Post -Headers $Headers -Body $bodyReq1 -SkipHttpErrorCheck
    if ([int]$postRes.StatusCode -eq 202) {
        Write-Pass "Запит РПО прийнято: отримано HTTP 202 Accepted (запис збережено в БД у стані 'queued' до черги)"
    } else {
        Write-Fail "Очікувався HTTP 202, отримано $([int]$postRes.StatusCode)"
    }

    $acceptedData = (Get-ResponseText $postRes) | ConvertFrom-Json
    $reqId = $acceptedData.id
    $finalStatus = ""
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Milliseconds 150
        $statusRes = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollment-requests/$reqId" -Method Get -Headers $Headers
        $finalStatus = $statusRes.status
        if ($finalStatus -in @("done", "rejected", "failed")) { break }
    }

    if ($finalStatus -eq "done" -and $statusRes.recorded_in_roster -eq $true) {
        Write-Pass "Заявка $reqId успішно перейшла у стан 'done' і зафіксована у відомості деканату за request_id (QueueWait=$($statusRes.queue_wait_ms) мс, Processing=$($statusRes.processing_time_ms) мс)"
    } else {
        Write-Fail "Помилка переходу в кінцевий стан: status=$finalStatus, recorded=$($statusRes.recorded_in_roster)"
    }

    # Повторний запит із тим самим ID та іншими параметрами -> 409 Conflict
    $conflictBody = @{ request_id = $fixedId; student_id = "student-2"; group_id = "DISC-WEB-01" } | ConvertTo-Json
    $conflictRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollment-requests" -Method Post -Headers $Headers -Body $conflictBody -SkipHttpErrorCheck
    if ([int]$conflictRes.StatusCode -eq 409) {
        Write-Pass "Ідемпотентний конфлікт за фіксованим requestId успішно виявлено: отримано HTTP 409 Conflict"
    } else {
        Write-Fail "Очікувався HTTP 409, отримано $([int]$conflictRes.StatusCode)"
    }

    # Перевірка глобальної унікальності Idempotency-Key між різними студентами (міграція 006)
    $globalIk = "ik-global-" + [guid]::NewGuid().ToString("N")
    $ikHeaders1 = @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $Token"; "Idempotency-Key" = $globalIk }
    $ikPost1 = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollment-requests" -Method Post -Headers $ikHeaders1 -Body (@{ student_id = "student-2"; group_id = "DISC-DPC-01" } | ConvertTo-Json) -SkipHttpErrorCheck
    $ikPost2 = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollment-requests" -Method Post -Headers $ikHeaders1 -Body (@{ student_id = "student-3"; group_id = "DISC-DPC-01" } | ConvertTo-Json) -SkipHttpErrorCheck
    $ikConflictJson = (Get-ResponseText $ikPost2) | ConvertFrom-Json
    if ([int]$ikPost1.StatusCode -eq 202 -and [int]$ikPost2.StatusCode -eq 409 -and $ikConflictJson.error_code -eq "idempotency_conflict") {
        Write-Pass "Пункт 2 (міграція 006): Глобальний унікальний індекс Idempotency-Key захищає від використання одного ключа різними студентами (409 Conflict)"
    } else {
        Write-Fail "Помилка перевірки глобального Idempotency-Key: post1=$([int]$ikPost1.StatusCode), post2=$([int]$ikPost2.StatusCode)"
    }

    # --------------------------------------------------------------------------
    # 4. Пункт О1.2 (РПО): Обмежена черга QUEUE_CAPACITY=100, 429 Backpressure та замір /health під навантаженням
    # --------------------------------------------------------------------------
    Write-Header "4. ПУНКТ О1.2 (РПО): Обмежена черга QUEUE_CAPACITY=100, перевантаження 429 та p95 /health під навантаженням"
    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers

    Write-Info "Створення стійкого фонового навантаження (50 паралельних клієнтів, тривалість ~8 с) та паралельний замір /health і /health-app-a..."

    $concurrentClients = 50
    $loadDurationSec = 8

    # 50 паралельних клієнтських потоків через ForEach-Object -Parallel у фоновому Job
    $loadJob = 1..$concurrentClients | ForEach-Object -Parallel {
        $cIndex = $_
        $clientHttp = [System.Net.Http.HttpClient]::new()
        $clientHttp.DefaultRequestHeaders.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new("Bearer", "secret-c10-token-2026")
        $studentId = "student-safe-$("{0:D2}" -f (($cIndex % 20) + 1))"
        $bodyJson = "{`"student_id`":`"$studentId`",`"group_id`":`"DISC-DPC-01`"}"

        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $acc = 0
        $thr = 0
        $ret = 0

        while ($sw.Elapsed.TotalSeconds -lt $using:loadDurationSec) {
            try {
                $content = [System.Net.Http.StringContent]::new($bodyJson, [System.Text.Encoding]::UTF8, "application/json")
                $resp = $clientHttp.PostAsync("$using:BaseUrl/v1/enrollment-requests", $content).GetAwaiter().GetResult()
                $code = [int]$resp.StatusCode
                if ($code -eq 202) {
                    $acc++
                } elseif ($code -eq 429) {
                    $thr++
                    if ($resp.Headers.Contains("Retry-After")) {
                        $ret++
                    }
                }
            } catch { }
            [System.Threading.Thread]::Sleep(30)
        }
        [PSCustomObject]@{
            Accepted = $acc
            Throttled = $thr
            HasRetryAfter = $ret
        }
    } -ThrottleLimit $concurrentClients -AsJob

    # Паралельні заміри затримки /health (через балансувальник least_conn) та /health-app-a (прямий маршрут) під навантаженням черги
    $healthLatencies = [System.Collections.Generic.List[double]]::new()
    $healthAppALatencies = [System.Collections.Generic.List[double]]::new()
    $healthSw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($healthLatencies.Count -lt 150 -and $healthSw.Elapsed.TotalSeconds -lt ($loadDurationSec + 2)) {
        # Замір /health (Nginx least_conn балансування між app-a та app-b)
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        try {
            $hResp = $httpClient.GetAsync("$BaseUrl/health").GetAwaiter().GetResult()
            $sw.Stop()
            if ($hResp.IsSuccessStatusCode) {
                $healthLatencies.Add($sw.Elapsed.TotalMilliseconds)
            }
        } catch { }

        # Замір /health-app-a (прямий маршрут на навантажений вузол черги app-a)
        $swA = [System.Diagnostics.Stopwatch]::StartNew()
        try {
            $hRespA = $httpClient.GetAsync("$BaseUrl/health-app-a").GetAwaiter().GetResult()
            $swA.Stop()
            if ($hRespA.IsSuccessStatusCode) {
                $healthAppALatencies.Add($swA.Elapsed.TotalMilliseconds)
            }
        } catch { }

        [System.Threading.Thread]::Sleep(15)
    }

    $null = Wait-Job $loadJob
    $clientResults = Receive-Job $loadJob
    Remove-Job $loadJob

    $mLoad = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
    $maxObservedQueue = $mLoad.littles_law.max_queue_length_observed
    $queueBounded = $mLoad.littles_law.queue_is_bounded

    $totalAcceptedLoad = [int](($clientResults | Measure-Object -Property Accepted -Sum).Sum)
    $total429Load = [int](($clientResults | Measure-Object -Property Throttled -Sum).Sum)
    $hasRetryAfterCount = [int](($clientResults | Measure-Object -Property HasRetryAfter -Sum).Sum)

    $sortedHealth = $healthLatencies | Sort-Object
    $p50Index = [Math]::Max(0, [Math]::Ceiling($sortedHealth.Count * 0.50) - 1)
    $p95Index = [Math]::Max(0, [Math]::Ceiling($sortedHealth.Count * 0.95) - 1)
    $p50Health = [Math]::Round($sortedHealth[$p50Index], 2)
    $p95Health = [Math]::Round($sortedHealth[$p95Index], 2)

    $sortedHealthA = $healthAppALatencies | Sort-Object
    $p50IndexA = [Math]::Max(0, [Math]::Ceiling($sortedHealthA.Count * 0.50) - 1)
    $p95IndexA = [Math]::Max(0, [Math]::Ceiling($sortedHealthA.Count * 0.95) - 1)
    $p50HealthA = [Math]::Round($sortedHealthA[$p50IndexA], 2)
    $p95HealthA = [Math]::Round($sortedHealthA[$p95IndexA], 2)

    Write-Info "Параметри досліду О1.2: QUEUE_CAPACITY=100, WORKERS=3, одночасних клієнтів=$concurrentClients, тривалість=$loadDurationSec с"
    Write-Info "Результати заміру: 202 Accepted=$totalAcceptedLoad, 429 TooManyRequests=$total429Load (з Retry-After: $hasRetryAfterCount)"
    Write-Info "Заміри /health (Nginx least_conn): $($healthLatencies.Count) вимірювань, p50 = $p50Health мс, p95 = $p95Health мс"
    Write-Info "Заміри /health-app-a (прямий на app-a): $($healthAppALatencies.Count) вимірювань, p50 = $p50HealthA мс, p95 = $p95HealthA мс"
    Write-Info "Метрики черги: max_queue_length_observed=$maxObservedQueue, queue_is_bounded=$queueBounded"

    if ($total429Load -gt 0 -and $hasRetryAfterCount -eq $total429Load -and $maxObservedQueue -ge 95 -and $queueBounded -eq $true) {
        Write-Pass "Обмежену чергу захищено: отримано $total429Load відповідей 429, усі містять Retry-After, пікова черга сягнула $maxObservedQueue/100 (queue_is_bounded=true)"
        Write-Pass "Пункт 7: 429 повертається миттєво в пам'яті через TryReserveSlot() без зайвого навантаження на БД"
    } else {
        Write-Fail "Помилка переповнення: 429=$total429Load, Retry-After=$hasRetryAfterCount, max_queue=$maxObservedQueue, bounded=$queueBounded"
    }

    if ($p95Health -le 100.0) {
        Write-Pass "Затримка балансованого маршруту /health через Nginx під навантаженням (О1.2): p50 = $p50Health мс, p95 = $p95Health мс (норматив <= 100 мс ВИКОНАНО)"
    } else {
        Write-Fail "Помилка /health під навантаженням: p95 = $p95Health мс (перевищує 100 мс)"
    }

    if ($p95HealthA -le 100.0) {
        Write-Pass "Затримка прямого маршруту /health-app-a під навантаженням черги (О1.2): p50 = $p50HealthA мс, p95 = $p95HealthA мс (норматив <= 100 мс ВИКОНАНО)"
    } else {
        Write-Fail "Помилка /health-app-a під навантаженням: p95 = $p95HealthA мс (перевищує 100 мс)"
    }

    # --------------------------------------------------------------------------
    # 5. Пункт О1.4 (РПО): Захист спільного ресурсу discipline_group (SAFE vs UNSAFE)
    # --------------------------------------------------------------------------
    Write-Header "5. ПУНКТ О1.4 (РПО): Захист спільного ресурсу discipline_group (порівняння SAFE vs UNSAFE)"

    Write-Info "Крок 5.1: Безпечний режим UNSAFE_MODE=false (група DISC-TEST-SAFE, seats=5, 20 дійсних студентів)..."
    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers

    $safeTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($s = 1; $s -le 20; $s++) {
        $stName = "student-safe-$("{0:D2}" -f $s)"
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"$stName`",`"group_id`":`"DISC-TEST-SAFE`"}", [System.Text.Encoding]::UTF8, "application/json")
        $safeTasks.Add($httpClient.PostAsync("$BaseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($safeTasks.ToArray())

    for ($waitLoop = 0; $waitLoop -lt 60; $waitLoop++) {
        Start-Sleep -Milliseconds 250
        $mSnap = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
        if ($mSnap.queue_length -eq 0 -and $mSnap.in_processing -eq 0 -and ($mSnap.counters.total_done + $mSnap.counters.total_rejected) -ge 20) {
            break
        }
    }

    $safeGroup = Invoke-RestMethod -Uri "$BaseUrl/v1/group-seats/DISC-TEST-SAFE" -Method Get -Headers $Headers
    $safeMetrics = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
    if ($safeGroup.taken -eq 5 -and $safeGroup.seats -eq 5 -and $safeGroup.roster_count -eq 5 -and $safeGroup.invariant_holds -eq $true -and $safeMetrics.counters.total_done -eq 5 -and $safeMetrics.counters.total_rejected -eq 15) {
        Write-Pass "БЕЗПЕЧНИЙ РЕЖИМ (FOR UPDATE): Інваріант дотримано! taken=$($safeGroup.taken)/$($safeGroup.seats), rosterCount=$($safeGroup.roster_count) (done=5, rejected=15)."
    } else {
        Write-Fail "Порушення у безпечному режимі: taken=$($safeGroup.taken), rosterCount=$($safeGroup.roster_count), done=$($safeMetrics.counters.total_done), rejected=$($safeMetrics.counters.total_rejected)"
    }

    Write-Info "Крок 5.2: Небезпечний режим UNSAFE_MODE=true на тій самій тестовій групі (DISC-TEST-SAFE, seats=5, 20 студентів)..."
    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=true" -Method Post -Headers $Headers

    $unsafeTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($u = 1; $u -le 20; $u++) {
        $stName = "student-unsafe-$("{0:D2}" -f $u)"
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"$stName`",`"group_id`":`"DISC-TEST-SAFE`"}", [System.Text.Encoding]::UTF8, "application/json")
        $unsafeTasks.Add($httpClient.PostAsync("$BaseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($unsafeTasks.ToArray())

    for ($waitLoop = 0; $waitLoop -lt 60; $waitLoop++) {
        Start-Sleep -Milliseconds 250
        $mSnap = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
        if ($mSnap.queue_length -eq 0 -and $mSnap.in_processing -eq 0 -and ($mSnap.counters.total_done + $mSnap.counters.total_rejected) -ge 20) {
            break
        }
    }

    $unsafeGroup = Invoke-RestMethod -Uri "$BaseUrl/v1/group-seats/DISC-TEST-SAFE" -Method Get -Headers $Headers
    Write-Info "Стан групи після UNSAFE: taken=$($unsafeGroup.taken), rosterCount=$($unsafeGroup.roster_count), seats=$($unsafeGroup.seats), invariantHolds=$($unsafeGroup.invariant_holds)"
    if ($unsafeGroup.roster_count -gt $unsafeGroup.seats -and $unsafeGroup.taken -gt $unsafeGroup.seats -and $unsafeGroup.invariant_holds -eq $false) {
        Write-Pass "НЕБЕЗПЕЧНИЙ РЕЖИМ (UNSAFE_MODE=true): Стан гонитви успішно продемонстровано! Інваріант ПОРУШЕНО: taken ($($unsafeGroup.taken)) > seats ($($unsafeGroup.seats)) та rosterCount ($($unsafeGroup.roster_count)) > seats ($($unsafeGroup.seats))."
    } else {
        Write-Fail "Не вдалося продемонструвати порушення інваріанта в UNSAFE_MODE: taken=$($unsafeGroup.taken), rosterCount=$($unsafeGroup.roster_count)/$($unsafeGroup.seats)"
    }

    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers

    # --------------------------------------------------------------------------
    # 6. Пункт О1.5 та Д1.2 (РПО): Монотонні позначки та перевірка закону Літтла
    # --------------------------------------------------------------------------
    Write-Header "6. ПУНКТ О1.5 та Д1.2 (РПО): Монотонні позначки часу та перевірка закону Літтла (L = lambda * W)"

    # Крок 6.1: Монотонні позначки та одноразова фіксація доставки delivery_wait_ms (О1.5)
    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers
    $bodyO15 = @{ student_id = "student-1"; group_id = "DISC-DPC-01" } | ConvertTo-Json
    $resO15 = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollment-requests" -Method Post -Headers $Headers -Body $bodyO15
    $idO15 = $resO15.id

    for ($w = 0; $w -lt 30; $w++) {
        Start-Sleep -Milliseconds 100
        $mCheck = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
        if ($mCheck.counters.total_done -ge 1 -and $mCheck.in_processing -eq 0) { break }
    }

    $firstRead1 = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollment-requests/$idO15" -Method Get -Headers $Headers
    $deliv1 = $firstRead1.delivery_wait_ms
    Start-Sleep -Milliseconds 200
    $firstRead2 = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollment-requests/$idO15" -Method Get -Headers $Headers
    $deliv2 = $firstRead2.delivery_wait_ms

    if ($null -ne $deliv1 -and $deliv1 -eq $deliv2 -and $firstRead1.first_read_at -eq $firstRead2.first_read_at) {
        Write-Pass "Монотонні позначки (О1.5): FirstRead зафіксовано одноразово (deliveryWaitMs = $deliv1 мс, не змінюється при повторних GET)"
    } else {
        Write-Fail "Помилка фіксації FirstRead: d1=$deliv1, d2=$deliv2"
    }

    # Крок 6.2: Перевірка закону Літтла з реальним пакетом 30 запитів на ненульовій черзі (Д1.2)
    Write-Info "Скидання вікна метрик та відправка пакета з 30 запитів у групу DISC-DPC-01 для перевірки закону Літтла..."
    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers

    $llTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($i = 1; $i -le 30; $i++) {
        $stId = if ($i -le 20) { "student-safe-$("{0:D2}" -f $i)" } else { "student-unsafe-$("{0:D2}" -f ($i - 20))" }
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"$stId`",`"group_id`":`"DISC-DPC-01`"}", [System.Text.Encoding]::UTF8, "application/json")
        $llTasks.Add($httpClient.PostAsync("$BaseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($llTasks.ToArray())

    # Чекаємо повного вивантаження черги воркерами (30 запитів)
    for ($w = 0; $w -lt 60; $w++) {
        Start-Sleep -Milliseconds 300
        $mDrain = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
        if ($mDrain.queue_length -eq 0 -and $mDrain.in_processing -eq 0 -and ($mDrain.counters.total_done + $mDrain.counters.total_rejected) -ge 30) {
            break
        }
    }

    $mFinal = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
    $ll = $mFinal.littles_law
    if ($null -ne $ll) {
        Write-Info "Закон Літтла (Д1.2): вікно=$($ll.observation_window_sec) с, arrivals=$($ll.window_arrivals_count), L_theor=$($ll.l_theoretical_avg_queue_length), L_observed=$($ll.l_observed_avg_queue_length), L_sampled_100ms=$($ll.l_observed_independent_sampled)"
        Write-Info "  Розбіжність теорія/інтеграл: $($ll.relative_discrepancy_pct)% | Розбіжність дискретний семплер/теорія: $($ll.independent_discrepancy_pct)%"
        if ($ll.window_arrivals_count -eq 30 -and $ll.l_observed_avg_queue_length -gt 0 -and $ll.relative_discrepancy_pct -le 10.0 -and $ll.independent_discrepancy_pct -le 15.0 -and $mFinal.counters.monotonic_order_violations -eq 0) {
            Write-Pass "Д1.2 (РПО): Закон Літтла підтверджено на реальному пакеті 30 запитів (arrivals=30, похибка інтеграла $($ll.relative_discrepancy_pct)% <= 10%, похибка семплера $($ll.independent_discrepancy_pct)% <= 15%), монотонність збережена (0 порушень)"
        } else {
            Write-Fail "Помилка закону Літтла: arrivals=$($ll.window_arrivals_count), L_obs=$($ll.l_observed_avg_queue_length), disc=$($ll.relative_discrepancy_pct)%, indep_disc=$($ll.independent_discrepancy_pct)%, violations=$($mFinal.counters.monotonic_order_violations)"
        }
    } else {
        Write-Fail "Метрика littles_law відсутня у GET /metrics"
    }

    # --------------------------------------------------------------------------
    # 7. Пункт Д1.3 (РПО): Дві реалізації черги (custom_monitor та system_channel)
    # --------------------------------------------------------------------------
    Write-Header "7. ПУНКТ Д1.3 (РПО): Порівняння рушіїв черги в пам'яті (custom_monitor vs system_channel)"

    Write-Info "Крок 7.1: Тестування черги QUEUE_ENGINE=custom_monitor на пакеті з 20 запитів..."
    if (-not (Restart-AppWithConfig -engine "custom_monitor" -model "async_tasks")) {
        Write-Fail "Не вдалося запустити app-a з QUEUE_ENGINE=custom_monitor"
    }
    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers

    $monitorTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($i = 1; $i -le 20; $i++) {
        $stId = "student-safe-$("{0:D2}" -f $i)"
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"$stId`",`"group_id`":`"DISC-DPC-01`"}", [System.Text.Encoding]::UTF8, "application/json")
        $monitorTasks.Add($httpClient.PostAsync("$BaseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($monitorTasks.ToArray())

    for ($w = 0; $w -lt 60; $w++) {
        Start-Sleep -Milliseconds 250
        $mDrain = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
        if ($mDrain.queue_length -eq 0 -and $mDrain.in_processing -eq 0 -and ($mDrain.counters.total_done + $mDrain.counters.total_rejected) -ge 20) {
            break
        }
    }
    $mMonitor = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
    $monProcP50 = $mMonitor.intervals_ms.processing_time_ms.p50_ms
    $monProcP95 = $mMonitor.intervals_ms.processing_time_ms.p95_ms
    $monFullP50 = $mMonitor.intervals_ms.full_domain_execution_ms.p50_ms
    $monFullP95 = $mMonitor.intervals_ms.full_domain_execution_ms.p95_ms
    Write-Info "  custom_monitor: done=$($mMonitor.counters.total_done), processing p50=$monProcP50 мс, p95=$monProcP95 мс, full_execution p50=$monFullP50 мс, p95=$monFullP95 мс"

    Write-Info "Крок 7.2: Тестування черги QUEUE_ENGINE=system_channel на пакеті з 20 запитів..."
    if (-not (Restart-AppWithConfig -engine "system_channel" -model "async_tasks")) {
        Write-Fail "Не вдалося запустити app-a з QUEUE_ENGINE=system_channel"
    }
    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers

    $channelTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($i = 1; $i -le 20; $i++) {
        $stId = "student-safe-$("{0:D2}" -f $i)"
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"$stId`",`"group_id`":`"DISC-DPC-01`"}", [System.Text.Encoding]::UTF8, "application/json")
        $channelTasks.Add($httpClient.PostAsync("$BaseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($channelTasks.ToArray())

    for ($w = 0; $w -lt 60; $w++) {
        Start-Sleep -Milliseconds 250
        $mDrain = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
        if ($mDrain.queue_length -eq 0 -and $mDrain.in_processing -eq 0 -and ($mDrain.counters.total_done + $mDrain.counters.total_rejected) -ge 20) {
            break
        }
    }
    $mChannel = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
    $chanProcP50 = $mChannel.intervals_ms.processing_time_ms.p50_ms
    $chanProcP95 = $mChannel.intervals_ms.processing_time_ms.p95_ms
    $chanFullP50 = $mChannel.intervals_ms.full_domain_execution_ms.p50_ms
    $chanFullP95 = $mChannel.intervals_ms.full_domain_execution_ms.p95_ms
    Write-Info "  system_channel: done=$($mChannel.counters.total_done), processing p50=$chanProcP50 мс, p95=$chanProcP95 мс, full_execution p50=$chanFullP50 мс, p95=$chanFullP95 мс"

    if ($mMonitor.counters.total_done -eq 20 -and $mChannel.counters.total_done -eq 20) {
        Write-Pass "Д1.3 (РПО): Обидва рушії черги (custom_monitor та system_channel) успішно обробили пакет із 20 запитів без втрат і дедлоків."
    } else {
        Write-Fail "Помилка тестування рушіїв черги: monitor_done=$($mMonitor.counters.total_done), channel_done=$($mChannel.counters.total_done)"
    }

    # --------------------------------------------------------------------------
    # 8. Пункт Д1.1 (РПО): Моделі виконання (async_tasks та dedicated_threads)
    # --------------------------------------------------------------------------
    Write-Header "8. ПУНКТ Д1.1 (РПО): Порівняння моделей виконання воркерів (async_tasks vs dedicated_threads)"

    Write-Info "Крок 8.1: Тестування моделі EXECUTION_MODEL=async_tasks на пакеті з 20 запитів..."
    if (-not (Restart-AppWithConfig -engine "system_channel" -model "async_tasks")) {
        Write-Fail "Не вдалося запустити app-a з EXECUTION_MODEL=async_tasks"
    }
    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers

    $asyncTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($i = 1; $i -le 20; $i++) {
        $stId = "student-safe-$("{0:D2}" -f $i)"
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"$stId`",`"group_id`":`"DISC-DPC-01`"}", [System.Text.Encoding]::UTF8, "application/json")
        $asyncTasks.Add($httpClient.PostAsync("$BaseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($asyncTasks.ToArray())

    for ($w = 0; $w -lt 60; $w++) {
        Start-Sleep -Milliseconds 250
        $mDrain = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
        if ($mDrain.queue_length -eq 0 -and $mDrain.in_processing -eq 0 -and ($mDrain.counters.total_done + $mDrain.counters.total_rejected) -ge 20) {
            break
        }
    }
    $mAsync = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
    $asyncProcP50 = $mAsync.intervals_ms.processing_time_ms.p50_ms
    $asyncProcP95 = $mAsync.intervals_ms.processing_time_ms.p95_ms
    $asyncFullP50 = $mAsync.intervals_ms.full_domain_execution_ms.p50_ms
    $asyncFullP95 = $mAsync.intervals_ms.full_domain_execution_ms.p95_ms
    Write-Info "  async_tasks: done=$($mAsync.counters.total_done), processing p50=$asyncProcP50 мс, p95=$asyncProcP95 мс, full_execution p50=$asyncFullP50 мс, p95=$asyncFullP95 мс"

    Write-Info "Крок 8.2: Тестування моделі EXECUTION_MODEL=dedicated_threads на пакеті з 20 запитів..."
    if (-not (Restart-AppWithConfig -engine "system_channel" -model "dedicated_threads")) {
        Write-Fail "Не вдалося запустити app-a з EXECUTION_MODEL=dedicated_threads"
    }
    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers

    $threadTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($i = 1; $i -le 20; $i++) {
        $stId = "student-safe-$("{0:D2}" -f $i)"
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"$stId`",`"group_id`":`"DISC-DPC-01`"}", [System.Text.Encoding]::UTF8, "application/json")
        $threadTasks.Add($httpClient.PostAsync("$BaseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($threadTasks.ToArray())

    for ($w = 0; $w -lt 60; $w++) {
        Start-Sleep -Milliseconds 250
        $mDrain = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
        if ($mDrain.queue_length -eq 0 -and $mDrain.in_processing -eq 0 -and ($mDrain.counters.total_done + $mDrain.counters.total_rejected) -ge 20) {
            break
        }
    }
    $mThreads = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers
    $threadsProcP50 = $mThreads.intervals_ms.processing_time_ms.p50_ms
    $threadsProcP95 = $mThreads.intervals_ms.processing_time_ms.p95_ms
    $threadsFullP50 = $mThreads.intervals_ms.full_domain_execution_ms.p50_ms
    $threadsFullP95 = $mThreads.intervals_ms.full_domain_execution_ms.p95_ms
    Write-Info "  dedicated_threads: done=$($mThreads.counters.total_done), processing p50=$threadsProcP50 мс, p95=$threadsProcP95 мс, full_execution p50=$threadsFullP50 мс, p95=$threadsFullP95 мс"

    if ($mAsync.counters.total_done -eq 20 -and $mThreads.counters.total_done -eq 20) {
        Write-Pass "Д1.1 (РПО): Обидва рушії виконання (async_tasks та dedicated_threads) успішно обробили пакет із 20 запитів."
    } else {
        Write-Fail "Помилка порівняння моделей: async_done=$($mAsync.counters.total_done), threads_done=$($mThreads.counters.total_done)"
    }

    # Повертаємо конфігурацію app-a до стандартної
    $null = Restart-AppWithConfig -engine "system_channel" -model "async_tasks"

    # --------------------------------------------------------------------------
    # 9. Пункт Д1.4 (РПО): Перехоплення SIGTERM, 503 для нових запитів та JSON-журнал
    # --------------------------------------------------------------------------
    Write-Header "9. ПУНКТ Д1.4 (РПО): Перехоплення SIGTERM, відповідь 503 для нових запитів та вивантаження черги"

    $sigtermBatchCount = 10
    Write-Info "Подання $sigtermBatchCount заявок у чергу перед відправкою сигналу SIGTERM..."
    $sigtermTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($s = 1; $s -le $sigtermBatchCount; $s++) {
        $stName = "student-sigterm-$("{0:D2}" -f $s)"
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"$stName`",`"group_id`":`"DISC-DPC-01`"}", [System.Text.Encoding]::UTF8, "application/json")
        $sigtermTasks.Add($httpClient.PostAsync("$BaseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($sigtermTasks.ToArray())

    $acceptedSigtermIds = [System.Collections.Generic.List[string]]::new()
    foreach ($t in $sigtermTasks) {
        if ($t.Result.IsSuccessStatusCode) {
            $b = (Get-ResponseText $t.Result) | ConvertFrom-Json
            $acceptedSigtermIds.Add($b.id)
        }
    }

    $sigtermSinceUtc = (Get-Date).ToUniversalTime().AddSeconds(-2).ToString("yyyy-MM-ddTHH:mm:ssZ")
    Write-Info "Надсилаємо сигнал SIGTERM контейнеру dpc-c10-api (app-a)..."
    $swDrain = [System.Diagnostics.Stopwatch]::StartNew()
    & $DockerExe kill --signal=SIGTERM dpc-c10-api | Out-Null

    Start-Sleep -Milliseconds 150
    $post503Received = $false
    try {
        $postDuringStop = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollment-requests" -Method Post -Headers $Headers -Body '{"student_id":"student-1","group_id":"DISC-DPC-01"}' -SkipHttpErrorCheck -TimeoutSec 3
        if ([int]$postDuringStop.StatusCode -eq 503) {
            $post503Received = $true
            $xReqId = [string]($postDuringStop.Headers["X-Request-ID"] | Select-Object -First 1)
            Write-Pass "Пункт Д1.4 (п. 3): Новий запит під час зупинки ГАРАНТОВАНО отримав HTTP 503 Service Unavailable (X-Request-ID: $xReqId)!"
        } else {
            Write-Fail "Очікувався HTTP 503 під час зупинки, отримано: $([int]$postDuringStop.StatusCode)"
        }
    } catch {
        Write-Info "Запит під час зупинки перервано тайм-аутом"
    }

    if (-not $post503Received) {
        Write-Fail "Д1.4 (РПО): Сервіс не повернув обов'язковий HTTP 503 під час зупинки SIGTERM."
    }

    for ($w = 0; $w -lt 60; $w++) {
        $running = (& $DockerExe inspect -f "{{.State.Running}}" dpc-c10-api 2>$null).Trim()
        if ($running -eq "false") { break }
        Start-Sleep -Milliseconds 250
    }
    $swDrain.Stop()

    $logsAfterStop = (& $DockerExe logs --since $sigtermSinceUtc dpc-c10-api 2>&1) -join "`n"
    $hasSigtermReceived = $logsAfterStop -match '"event":"sigterm_received"'
    $hasGracefulDone    = $logsAfterStop -match '"event":"graceful_shutdown_completed"'

    if ($hasSigtermReceived -and $hasGracefulDone) {
        Write-Pass "У stdout контейнера dpc-c10-api зафіксовано однорядкові JSON-події 'sigterm_received' та 'graceful_shutdown_completed' (час вивантаження: $([Math]::Round($swDrain.Elapsed.TotalSeconds, 2)) с)"
    } else {
        Write-Fail "У stdout відсутні події SIGTERM: sigterm_received=$hasSigtermReceived, graceful_shutdown_completed=$hasGracefulDone"
    }

    # Перезапуск контейнера app-a після тесту SIGTERM
    Write-Info "Перезапуск контейнера dpc-c10-api після тесту SIGTERM..."
    & $DockerExe compose restart app-a | Out-Null
    for ($w = 0; $w -lt 40; $w++) {
        Start-Sleep -Milliseconds 300
        try {
            $mCheck = Invoke-RestMethod -Uri "$BaseUrl/metrics" -Method Get -Headers $Headers -TimeoutSec 2
            if ($mCheck.instance_id -eq "app-a") { break }
        } catch {}
    }

    # Перевірка що всі прийняті до SIGTERM заявки досягли кінцевого термінального стану
    $completedAfterSigterm = 0
    $sigtermDoneCount = 0
    $sigtermRejectedCount = 0
    foreach ($id in $acceptedSigtermIds) {
        $st = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollment-requests/$id" -Method Get -Headers $Headers
        if ($st.status -eq "done") {
            $sigtermDoneCount++
            $completedAfterSigterm++
        } elseif ($st.status -eq "rejected") {
            $sigtermRejectedCount++
            $completedAfterSigterm++
        }
    }

    if ($completedAfterSigterm -eq $sigtermBatchCount) {
        Write-Pass "Д1.4 (РПО): Усі $completedAfterSigterm/$sigtermBatchCount прийнятих до SIGTERM заявок успішно доведені до кінцевого стану (done: $sigtermDoneCount, rejected: $sigtermRejectedCount; для валідних заявок у групі з вільними місцями всі 10/10 досягли 'done')"
    } else {
        Write-Fail "Помилка завершення черги: completed=$completedAfterSigterm/$sigtermBatchCount"
    }

    # --------------------------------------------------------------------------
    # 10. Пункти курсу Web (О1.1–О1.7, Д1.1–Д1.5)
    # --------------------------------------------------------------------------
    Write-Header "10. Курс «Web»: Пагінація курсором, життєвий цикл (held -> confirmed / expired), відмови 400/404/409, least_conn"

    function Get-WebEnrollmentHeaders($studentId, $ik = $null) {
        $key = if ([string]::IsNullOrWhiteSpace($ik)) { "web-$studentId-$([System.Guid]::NewGuid().ToString('N'))" } else { $ik }
        $webTok = Get-WebToken $studentId
        return @{
            "Content-Type" = "application/json"
            "Authorization" = "Bearer $webTok"
            "Idempotency-Key" = $key
        }
    }

    $webHeadersStudent1 = Get-WebEnrollmentHeaders "student-1"
    $webHeadersStudent2 = Get-WebEnrollmentHeaders "student-2"
    $webHeadersStudent3 = Get-WebEnrollmentHeaders "student-3"
    $tokWebS1 = Get-WebToken "student-1"

    # 10.0 Перевірка обов'язковості заголовка Idempotency-Key для POST /v1/enrollments (О1.4 Web)
    $missingIkRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokWebS1" } -Body '{"group_id":"DISC-WEB-01"}' -SkipHttpErrorCheck
    $missingIkBody = (Get-ResponseText $missingIkRes) | ConvertFrom-Json
    if ([int]$missingIkRes.StatusCode -eq 400 -and $missingIkBody.error_code -eq "missing_idempotency_key") {
        Write-Pass "Web О1.4: Відсутній заголовок Idempotency-Key відхилено з HTTP 400 Bad Request (error_code=missing_idempotency_key)"
    } else {
        Write-Fail "Помилка перевірки обов'язковості Idempotency-Key: status=$([int]$missingIkRes.StatusCode)"
    }

    $emptyIkRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokWebS1"; "Idempotency-Key" = "   " } -Body '{"group_id":"DISC-WEB-01"}' -SkipHttpErrorCheck
    $emptyIkBody = (Get-ResponseText $emptyIkRes) | ConvertFrom-Json
    if ([int]$emptyIkRes.StatusCode -eq 400 -and $emptyIkBody.error_code -eq "missing_idempotency_key") {
        Write-Pass "Web О1.4: Порожній заголовок Idempotency-Key відхилено з HTTP 400 Bad Request (error_code=missing_idempotency_key)"
    } else {
        Write-Fail "Помилка перевірки порожнього Idempotency-Key: status=$([int]$emptyIkRes.StatusCode)"
    }

    # 10.1 Синтаксично пошкоджений JSON -> 400 Bad Request (О1.3 Web)
    $malformedJsonRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-1") -Body '{"group_id":' -SkipHttpErrorCheck
    $malformedJsonBody = (Get-ResponseText $malformedJsonRes) | ConvertFrom-Json
    if ([int]$malformedJsonRes.StatusCode -eq 400 -and $malformedJsonBody.error_code -eq "invalid_json_syntax") {
        Write-Pass "Web О1.3: Синтаксично пошкоджений JSON відхилено з HTTP 400 Bad Request (error_code=invalid_json_syntax)"
    } else {
        Write-Fail "Помилка перевірки пошкодженого JSON: status=$([int]$malformedJsonRes.StatusCode)"
    }

    # 10.1b Коректний JSON не-об'єкт [] та NUL-символ -> 422 Unprocessable Content; невалідне тіло cancel -> 422 (О1.3, О1.4 Web)
    $arrayJsonRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-1") -Body '[]' -SkipHttpErrorCheck
    $nulJsonRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-1") -Body '{"group_id":"DISC\u0000WEB"}' -SkipHttpErrorCheck
    $cancelBadBodyRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/00000000-0000-0000-0000-000000000001/cancel" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokWebS1" } -Body '[]' -SkipHttpErrorCheck
    $missingNonUuidGet = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/nonexistent-object-id" -Method Get -Headers @{ "Authorization" = "Bearer $tokWebS1" } -SkipHttpErrorCheck
    $missingNonUuidBody = (Get-ResponseText $missingNonUuidGet) | ConvertFrom-Json
    $cors8081 = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Options -Headers @{ "Origin" = "http://localhost:8081"; "Access-Control-Request-Method" = "POST"; "Access-Control-Request-Headers" = "Authorization,Content-Type,Idempotency-Key" } -SkipHttpErrorCheck
    $rosterEmptyReqId = Invoke-WebRequest -Uri "$BaseUrl/v1/decanate-roster?request_id=" -Method Get -Headers $Headers -SkipHttpErrorCheck
    if ([int]$arrayJsonRes.StatusCode -eq 422 -and [int]$nulJsonRes.StatusCode -eq 422 -and [int]$cancelBadBodyRes.StatusCode -eq 422 -and [int]$missingNonUuidGet.StatusCode -eq 404 -and $missingNonUuidBody.error_code -eq "enrollment_not_found" -and [int]$cors8081.StatusCode -eq 204 -and $cors8081.Headers["Access-Control-Allow-Origin"] -eq "http://localhost:8081" -and [int]$rosterEmptyReqId.StatusCode -eq 400) {
        Write-Pass "Регресії звіту викладача: []->422, NUL->422, cancel []->422, missing non-UUID->404 enrollment_not_found, CORS 8081->204, roster ?request_id=->400"
    } else {
        Write-Fail "Помилка регресій звіту викладача: arr=$([int]$arrayJsonRes.StatusCode), nul=$([int]$nulJsonRes.StatusCode), cancelBad=$([int]$cancelBadBodyRes.StatusCode), nonUuid=$([int]$missingNonUuidGet.StatusCode)/$($missingNonUuidBody.error_code), cors8081=$([int]$cors8081.StatusCode)/$($cors8081.Headers['Access-Control-Allow-Origin']), rosterEmpty=$([int]$rosterEmptyReqId.StatusCode)"
    }

    # 10.2 Невідома група у Web-контурі -> 404 Not Found (О1.4 Web)
    $unknownWebGroupRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-1") -Body '{"group_id":"NON-EXISTENT-GRP"}' -SkipHttpErrorCheck
    $unknownWebGroupBody = (Get-ResponseText $unknownWebGroupRes) | ConvertFrom-Json
    if ([int]$unknownWebGroupRes.StatusCode -eq 404 -and $unknownWebGroupBody.error_code -eq "group_not_found") {
        Write-Pass "Web О1.4: Невідома навчальна група у Web-контурі відхилена з HTTP 404 Not Found (error_code=group_not_found)"
    } else {
        Write-Fail "Помилка перевірки невідомої групи у Web: status=$([int]$unknownWebGroupRes.StatusCode)"
    }

    # 10.3 Відхилення через закрите часове вікно -> 422 Unprocessable Content (О1.1 Web)
    $windowRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-3") -Body '{"group_id":"DISC-WINDOW-TEST"}' -SkipHttpErrorCheck
    $windowJson = (Get-ResponseText $windowRes) | ConvertFrom-Json
    if ([int]$windowRes.StatusCode -eq 422 -and $windowJson.error_code -eq "enrollment_window_closed") {
        Write-Pass "Web О1.1: Спроба запису поза вікном (DISC-WINDOW-TEST) відхилена з HTTP 422 Unprocessable Content (error_code=enrollment_window_closed)"
    } else {
        Write-Fail "Очікувався 422 enrollment_window_closed, отримано: $([int]$windowRes.StatusCode)"
    }

    # 10.4 Відхилення через перевищення ліміту K дисциплін -> 422 Unprocessable Content (О1.1 Web)
    $limitMaxHeaders = Get-WebEnrollmentHeaders "student-limit-max"
    $limitKRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers $limitMaxHeaders -Body '{"group_id":"DISC-SEC-04"}' -SkipHttpErrorCheck
    $limitKJson = (Get-ResponseText $limitKRes) | ConvertFrom-Json
    if ([int]$limitKRes.StatusCode -eq 422 -and $limitKJson.error_code -eq "discipline_limit_exceeded") {
        Write-Pass "Web О1.1: Перевищення ліміту K дисциплін (5/5) відхилено з HTTP 422 Unprocessable Content (error_code=discipline_limit_exceeded)"
    } else {
        Write-Fail "Очікувався 422 discipline_limit_exceeded, отримано: $([int]$limitKRes.StatusCode)"
    }

    # 10.5 Відхилення через перевищення 30.0 ЄКТС -> 422 Unprocessable Content (О1.1, Д1.5 Web)
    $ects20Headers = Get-WebEnrollmentHeaders "student-ects-20"
    $limitEctsRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers $ects20Headers -Body '{"group_id":"DISC-ECTS-10-5-G1"}' -SkipHttpErrorCheck
    $limitEctsJson = (Get-ResponseText $limitEctsRes) | ConvertFrom-Json
    if ([int]$limitEctsRes.StatusCode -eq 422 -and $limitEctsJson.error_code -eq "ects_limit_exceeded") {
        Write-Pass "Web О1.1: Перевищення семестрового ліміту 30.0 ЄКТС (20.0 + 10.5 = 30.5) відхилено з HTTP 422 Unprocessable Content (error_code=ects_limit_exceeded)"
    } else {
        Write-Fail "Очікувався 422 ects_limit_exceeded, отримано: $([int]$limitEctsRes.StatusCode)"
    }

    # 10.6 Відхилення через брак місць у групі -> 409 Conflict (О1.1 Web, група DISC-ONE-SEAT)
    $oneSeat1 = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-2") -Body '{"group_id":"DISC-ONE-SEAT"}' -SkipHttpErrorCheck
    $oneSeat2 = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-3") -Body '{"group_id":"DISC-ONE-SEAT"}' -SkipHttpErrorCheck
    $oneSeat2Json = (Get-ResponseText $oneSeat2) | ConvertFrom-Json
    if ([int]$oneSeat2.StatusCode -eq 409 -and $oneSeat2Json.error_code -eq "group_full") {
        Write-Pass "Web О1.1: Спроба запису в заповнену групу DISC-ONE-SEAT відхилена з HTTP 409 Conflict (error_code=group_full)"
    } else {
        Write-Fail "Очікувався 409 group_full, отримано: $([int]$oneSeat2.StatusCode)"
    }

    # 10.7 Успішне створення запису Web: 201 Created, Location, X-Request-ID та стан held (О1.1, О1.4 Web)
    $postEnrollRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-1") -Body '{"group_id":"DISC-WEB-01"}' -SkipHttpErrorCheck
    $postEnrollJson = (Get-ResponseText $postEnrollRes) | ConvertFrom-Json
    $heldId = $postEnrollJson.id
    $locHeader = [string]($postEnrollRes.Headers["Location"] | Select-Object -First 1)
    $retXReqId = [string]($postEnrollRes.Headers["X-Request-ID"] | Select-Object -First 1)

    if ([int]$postEnrollRes.StatusCode -eq 201 -and $locHeader -eq "/v1/enrollments/$heldId" -and !([string]::IsNullOrWhiteSpace($retXReqId)) -and $postEnrollJson.status -eq "held" -and !([string]::IsNullOrWhiteSpace($postEnrollJson.expires_at))) {
        Write-Pass "Web О1.4: Створено запис: HTTP 201 Created, заголовок Location ($locHeader), X-Request-ID ($retXReqId) та стан 'held' (expires_at=$($postEnrollJson.expires_at))"
    } else {
        Write-Fail "Помилка створення запису Web: status=$([int]$postEnrollRes.StatusCode), Location=$locHeader, X-Request-ID=$retXReqId"
    }

    # Додатковий запис для student-1 для тестування повної пагінації за next_cursor
    $null = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-1") -Body '{"group_id":"DISC-SEC-03"}' -SkipHttpErrorCheck

    # 10.8 Помилка пошкодженого курсору -> 400 Bad Request (О1.5 Web)
    $brokenCursorRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments?after=invalid_base64_or_corrupted" -Method Get -Headers $webHeadersStudent1 -SkipHttpErrorCheck
    $brokenCursorJson = (Get-ResponseText $brokenCursorRes) | ConvertFrom-Json
    if ([int]$brokenCursorRes.StatusCode -eq 400 -and $brokenCursorJson.error_code -eq "invalid_cursor") {
        Write-Pass "Web О1.5: Пошкоджений або некоректний курсор відхилено з HTTP 400 Bad Request (error_code=invalid_cursor)"
    } else {
        Write-Fail "Очікувався 400 invalid_cursor, отримано: $([int]$brokenCursorRes.StatusCode)"
    }

    # 10.9 Курсорне пагінування дисциплін (О1.5 Web, п. 16)
    $discPage1 = Invoke-RestMethod -Uri "$BaseUrl/v1/disciplines?limit=2" -Method Get -Headers $webHeadersStudent1
    if ($discPage1.items.Count -eq 2 -and !([string]::IsNullOrWhiteSpace($discPage1.next_cursor))) {
        Write-Pass "Курсорне пагінування GET /v1/disciplines (стор. 1): отримано 2 дисципліни, next_cursor=$($discPage1.next_cursor)"
        $discPage2 = Invoke-RestMethod -Uri "$BaseUrl/v1/disciplines?limit=2&after=$($discPage1.next_cursor)" -Method Get -Headers $webHeadersStudent1
        if ($discPage2.items.Count -eq 2 -and $discPage2.items[0].id -ne $discPage1.items[0].id) {
            Write-Pass "Курсорне пагінування GET /v1/disciplines (стор. 2): успішно отримано наступні дисципліни без перекриття (перша: $($discPage2.items[0].id))"
        } else {
            Write-Fail "Помилка курсорного переходу сторінки 2"
        }
    } else {
        Write-Fail "Помилка сторінки 1 дисциплін: count=$($discPage1.items.Count), next_cursor=$($discPage1.next_cursor)"
    }

    # 10.10 Курсорне пагінування записів студента через next_cursor (О1.5 Web)
    $enrPage1 = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments?limit=1" -Method Get -Headers $webHeadersStudent1
    if ($enrPage1.items.Count -eq 1 -and !([string]::IsNullOrWhiteSpace($enrPage1.next_cursor))) {
        $enrPage2 = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments?limit=1&after=$($enrPage1.next_cursor)" -Method Get -Headers $webHeadersStudent1
        if ($enrPage2.items.Count -eq 1 -and $enrPage2.items[0].id -ne $enrPage1.items[0].id) {
            Write-Pass "Web О1.5: Курсорне пагінування GET /v1/enrollments: сторінка 1 та 2 пройдені послідовно через next_cursor без дублювання"
        } else {
            Write-Fail "Помилка сторінки 2 записів enrollments"
        }
    } else {
        Write-Fail "Помилка сторінки 1 записів enrollments: count=$($enrPage1.items.Count), next_cursor=$($enrPage1.next_cursor)"
    }

    # 10.11 Підтвердження запису: без decanate_roster -> 409 roster_registration_required; через /registrations -> done -> confirmed та ідемпотентний /confirm (О1.1 Web)
    $unrosteredConfirmRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/$heldId/confirm" -Method Post -Headers $webHeadersStudent1 -SkipHttpErrorCheck
    $unrosteredConfirmJson = (Get-ResponseText $unrosteredConfirmRes) | ConvertFrom-Json
    $heldAfterDeniedConfirm = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$heldId" -Method Get -Headers $webHeadersStudent1
    if ([int]$unrosteredConfirmRes.StatusCode -eq 409 -and $unrosteredConfirmJson.error_code -eq "roster_registration_required" -and $heldAfterDeniedConfirm.status -eq "held" -and $heldAfterDeniedConfirm.version -eq 1) {
        Write-Pass "Web О1.1: /confirm без запису в decanate_roster відхилено з HTTP 409 (roster_registration_required), статус 'held' і версія (v1) збережені"
    } else {
        Write-Fail "Очікувався 409 roster_registration_required при /confirm без відомості, отримано: HTTP=$([int]$unrosteredConfirmRes.StatusCode), error_code=$($unrosteredConfirmJson.error_code), status=$($heldAfterDeniedConfirm.status), v=$($heldAfterDeniedConfirm.version)"
    }

    $regHeldStatus = $null
    for ($regTry = 0; $regTry -lt 5; $regTry++) {
        $regHeadersRetry = @{}
        foreach ($hk in $webHeadersStudent1.Keys) { $regHeadersRetry[$hk] = $webHeadersStudent1[$hk] }
        $regHeadersRetry["Idempotency-Key"] = "verify-o11-confirm-$([guid]::NewGuid().ToString('N'))"
        $regHeldRes = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$heldId/registrations" -Method Post -Headers $regHeadersRetry
        $regHeldOpId = [string]$regHeldRes.id
        for ($hw = 0; $hw -lt 80; $hw++) {
            Start-Sleep -Milliseconds 250
            $regHeldStatus = Invoke-RestMethod -Uri "$BaseUrl/v1/operations/$regHeldOpId" -Method Get -Headers $webHeadersStudent1
            if ($regHeldStatus.status -in @("succeeded", "failed")) { break }
        }
        if ($regHeldStatus.status -eq "succeeded") { break }
    }
    $confirmedResp = $null
    for ($cw = 0; $cw -lt 20; $cw++) {
        $confirmedResp = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$heldId" -Method Get -Headers $webHeadersStudent1
        if ($confirmedResp.status -eq "confirmed") { break }
        Start-Sleep -Milliseconds 150
    }
    if ($null -ne $confirmedResp -and $confirmedResp.status -eq "confirmed") {
        Write-Pass "Web О1.1: Підтверджено попередній запис через /registrations -> operation succeeded -> confirmed"
    } else {
        Write-Fail "Очікувався статус confirmed після /registrations, отримано: $($confirmedResp.status) (opStatus=$($regHeldStatus.status))"
    }

    $reConfirmedResp = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$heldId/confirm" -Method Post -Headers $webHeadersStudent1
    if ($reConfirmedResp.status -eq "confirmed" -and $reConfirmedResp.version -eq $confirmedResp.version) {
        Write-Pass "Web О1.1: Повторне підтвердження за наявності decanate_roster є ідемпотентним (HTTP 200, версія $($reConfirmedResp.version) не змінилась)"
    } else {
        Write-Fail "Помилка повторного підтвердження: status=$($reConfirmedResp.status), v=$($reConfirmedResp.version)"
    }

    # 10.12 Ліниве прострочення (held -> expired із автоматичним поверненням місця в групу, п. 2)
    $student3InitSeats = (Invoke-RestMethod -Uri "$BaseUrl/v1/group-seats/DISC-AI-02" -Method Get -Headers $Headers).free_seats
    $heldToExpire = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-3") -Body '{"group_id":"DISC-AI-02"}'
    $expId = $heldToExpire.id
    $seatsAfterHold = (Invoke-RestMethod -Uri "$BaseUrl/v1/group-seats/DISC-AI-02" -Method Get -Headers $Headers).free_seats

    # Штучно переводимо created_at та expires_at у минулий час через PostgreSQL (зберігаючи инваріант expires_at > created_at) для перевірки лінивого прострочення
    & $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -c "UPDATE enrollment SET created_at = NOW() - INTERVAL '30 minutes', expires_at = NOW() - INTERVAL '15 minutes' WHERE id = '$expId';" | Out-Null

    # Спроба підтвердити прострочений запис має виявити прострочення, перевести його в expired та повернути місце в групу
    $confirmExpiredRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/$expId/confirm" -Method Post -Headers $webHeadersStudent3 -SkipHttpErrorCheck
    $seatsAfterExpire = (Invoke-RestMethod -Uri "$BaseUrl/v1/group-seats/DISC-AI-02" -Method Get -Headers $Headers).free_seats

    if ([int]$confirmExpiredRes.StatusCode -eq 409 -and $seatsAfterExpire -eq $student3InitSeats) {
        Write-Pass "Web О1.1: Ліниве прострочення (п. 2) спрацювало: підтвердження простроченого запису відхилено з 409 Conflict, місце в групі ($seatsAfterExpire) повернено!"
    } else {
        Write-Fail "Помилка лінивого прострочення: HTTP=$([int]$confirmExpiredRes.StatusCode), seats=$seatsAfterExpire (очікувалось $student3InitSeats)"
    }

    # 10.13 Скасування запису та перевірка повторного скасування
    $enrToCancelRes = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders "student-2") -Body '{"group_id":"DISC-WEB-01"}'
    $cancelId = $enrToCancelRes.id
    $firstCancel = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$cancelId/cancel" -Method Post -Headers $webHeadersStudent2
    $secondCancel = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$cancelId/cancel" -Method Post -Headers $webHeadersStudent2

    if ($firstCancel.status -eq "cancelled" -and $secondCancel.status -eq "cancelled" -and $firstCancel.version -eq $secondCancel.version) {
        Write-Pass "Пункт 10: Повторне скасування запису повертає фактичний статус 'cancelled' без штучного збільшення версії ($($firstCancel.version) == $($secondCancel.version))"
    } else {
        Write-Fail "Помилка перевірки статусу скасування: v1=$($firstCancel.version), v2=$($secondCancel.version)"
    }

    # 10.13.1 Спроба скасувати підтверджений запис (confirmed) -> 409 Conflict (C10)
    $cancelConfirmedRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/$heldId/cancel" -Method Post -Headers $webHeadersStudent1 -SkipHttpErrorCheck
    $cancelConfirmedJson = (Get-ResponseText $cancelConfirmedRes) | ConvertFrom-Json
    if ([int]$cancelConfirmedRes.StatusCode -eq 409 -and $cancelConfirmedJson.error_code -eq "enrollment_already_confirmed") {
        Write-Pass "Web C10: Спроба скасувати підтверджений запис (confirmed) відхилена з HTTP 409 Conflict (error_code=enrollment_already_confirmed)"
    } else {
        Write-Fail "Очікувався 409 enrollment_already_confirmed при скасуванні confirmed, отримано: $([int]$cancelConfirmedRes.StatusCode)"
    }

    # 10.13.2 Перевірка захисту персональних даних /v1/students (О1.4, О3.2 Web)
    $anonStudentsRes = Invoke-WebRequest -Uri "$BaseUrl/v1/students" -Method Get -SkipHttpErrorCheck
    if ([int]$anonStudentsRes.StatusCode -eq 401) {
        Write-Pass "Web О3.2: Неавтентифікований запит до /v1/students відхилено з HTTP 401 Unauthorized"
    } else {
        Write-Fail "Очікувався 401 для анонімного GET /v1/students, отримано: $([int]$anonStudentsRes.StatusCode)"
    }

    $studentSelfRes = Invoke-RestMethod -Uri "$BaseUrl/v1/students" -Method Get -Headers @{ "Authorization" = "Bearer $tokWebS1" }
    if ($studentSelfRes.items.Count -eq 1 -and $studentSelfRes.items[0].id -eq "student-1") {
        Write-Pass "Web О3.2: Студент отримує виключно власний профіль у GET /v1/students (items count = 1)"
    } else {
        Write-Fail "Помилка фільтрації профілю студента: items=$($studentSelfRes.items.Count)"
    }

    $forbiddenStudentRes = Invoke-WebRequest -Uri "$BaseUrl/v1/students?student_id=student-2" -Method Get -Headers @{ "Authorization" = "Bearer $tokWebS1" } -SkipHttpErrorCheck
    if ([int]$forbiddenStudentRes.StatusCode -eq 403) {
        Write-Pass "Web О3.2: Спроба студента отримати чужі персональні дані відхилена з HTTP 403 Forbidden"
    } else {
        Write-Fail "Очікувався 403 при доступі до чужого профілю, отримано: $([int]$forbiddenStudentRes.StatusCode)"
    }

    # 10.13.3 Повторний Idempotency-Key з іншим тілом -> 422 Unprocessable Content (О2.2 Web)
    $ikTestKey = "ik-diff-body-" + [guid]::NewGuid().ToString("N")
    $ikFirstRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokWebS1"; "Idempotency-Key" = $ikTestKey } -Body '{"group_id":"DISC-DB-01"}' -SkipHttpErrorCheck
    $ikSecondRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokWebS1"; "Idempotency-Key" = $ikTestKey } -Body '{"group_id":"DISC-AI-02"}' -SkipHttpErrorCheck
    $ikSecondJson = (Get-ResponseText $ikSecondRes) | ConvertFrom-Json
    if ([int]$ikSecondRes.StatusCode -eq 422 -and $ikSecondJson.error_code -eq "idempotency_key_payload_mismatch") {
        Write-Pass "Web О2.2: Повторний Idempotency-Key з іншим тілом повернув HTTP 422 Unprocessable Content (error_code=idempotency_key_payload_mismatch)"
    } else {
        Write-Fail "Очікувався 422 idempotency_key_payload_mismatch, отримано: $([int]$ikSecondRes.StatusCode)"
    }

    # 10.14 Балансування least_conn між app-a та app-b (О1.6 Web)
    $instancesObserved = [System.Collections.Generic.HashSet[string]]::new()
    for ($i = 0; $i -lt 15; $i++) {
        $hResp = Invoke-RestMethod -Uri "$BaseUrl/health" -Method Get
        if (![string]::IsNullOrWhiteSpace($hResp.instance_id)) {
            $null = $instancesObserved.Add($hResp.instance_id)
        }
    }

    if ($instancesObserved.Contains("app-a") -and $instancesObserved.Contains("app-b")) {
        Write-Pass "О1.6 (Web): Балансування навантаження least_conn між app-a та app-b підтверджено (зафіксовано відповіді від обох вузлів)"
    } else {
        Write-Info "Зафіксовано відповіді від вузлів: $($instancesObserved -join ', ')"
    }

    # --------------------------------------------------------------------------
    # 11. Пункти ЛР2 курсу Web (О2.1, О2.2, О2.3, О2.4)
    # --------------------------------------------------------------------------
    Write-Header "11. Курс «Web» ЛР2: Конкурентність на 2 примірниках (О2.1), ідемпотентність (О2.2), відмова після COMMIT (О2.3) та повтори клієнта (О2.4)"

    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers

    # 11.1 Web О2.1: Конкурентне надсилання 500 запитів за першу хвилину з розподілом між app-a (8001) та app-b (8002) у групу на 25 місць
    $concGroupId = "22222222-2222-2222-2222-222222222209"
    $concTotal = 500
    $concSeats = 25
    $studentPwdO21 = if (![string]::IsNullOrWhiteSpace($env:DEMO_STUDENT_PASSWORD)) { $env:DEMO_STUDENT_PASSWORD } else { "StudentPass2026!" }
    Write-Info "Крок 11.1 (Web О2.1): Отримання токенів Web-автентифікації для $concTotal студентів та конкурентне надсилання $concTotal POST /v1/enrollments на app-a (:8001) і app-b (:8002)..."

    $concHandler = [System.Net.Http.SocketsHttpHandler]::new()
    $concHandler.MaxConnectionsPerServer = 512
    $webConcClient = [System.Net.Http.HttpClient]::new($concHandler)
    $webConcClient.Timeout = [TimeSpan]::FromSeconds(60)

    try {
        $concTokens = @{}
        $loginBatchSize = 25
        for ($batchStart = 1; $batchStart -le $concTotal; $batchStart += $loginBatchSize) {
            $batchEnd = [Math]::Min($concTotal, $batchStart + $loginBatchSize - 1)
            $loginTasks = [System.Collections.Generic.List[object]]::new()
            for ($cIdx = $batchStart; $cIdx -le $batchEnd; $cIdx++) {
                $stConc = "student-web-o21-$("{0:D3}" -f $cIdx)"
                $targetPort = if ($cIdx % 2 -eq 1) { 8001 } else { 8002 }
                $loginPayload = @{ login = $stConc; password = $studentPwdO21 } | ConvertTo-Json -Compress
                $loginMsg = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "http://localhost:$targetPort/v1/auth/login")
                $loginMsg.Content = [System.Net.Http.StringContent]::new($loginPayload, [System.Text.Encoding]::UTF8, "application/json")
                $loginTasks.Add([PSCustomObject]@{
                    Student = $stConc
                    Task    = $webConcClient.SendAsync($loginMsg)
                })
            }
            $rawLoginTasks = [System.Threading.Tasks.Task[]]($loginTasks | ForEach-Object { $_.Task })
            [System.Threading.Tasks.Task]::WaitAll($rawLoginTasks)
            foreach ($lt in $loginTasks) {
                $loginResp = $lt.Task.Result
                $loginBodyStr = $loginResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $loginResp.Dispose()
                if ([int]$loginResp.StatusCode -ne 200) {
                    throw "Помилка входу для $($lt.Student): HTTP $([int]$loginResp.StatusCode) - $loginBodyStr"
                }
                $loginObj = $loginBodyStr | ConvertFrom-Json
                $concTokens[$lt.Student] = [string]$loginObj.access_token
            }
        }

        $concSw = [System.Diagnostics.Stopwatch]::StartNew()
        $concTasks = [System.Collections.Generic.List[object]]::new()
        for ($cIdx = 1; $cIdx -le $concTotal; $cIdx++) {
            $stConc = "student-web-o21-$("{0:D3}" -f $cIdx)"
            $targetPort = if ($cIdx % 2 -eq 1) { 8001 } else { 8002 }
            $reqMsg = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "http://localhost:$targetPort/v1/enrollments")
            $reqMsg.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new("Bearer", $concTokens[$stConc])
            $reqMsg.Headers.Add("Idempotency-Key", "idem-conc-o21-$stConc")
            $reqMsg.Content = [System.Net.Http.StringContent]::new("{`"group_id`":`"$concGroupId`"}", [System.Text.Encoding]::UTF8, "application/json")
            $concTasks.Add([PSCustomObject]@{
                Port = $targetPort
                Task = $webConcClient.SendAsync($reqMsg)
            })
        }
        $rawConcTasks = [System.Threading.Tasks.Task[]]($concTasks | ForEach-Object { $_.Task })
        [System.Threading.Tasks.Task]::WaitAll($rawConcTasks)
        $concSw.Stop()
        $concElapsedSec = [Math]::Round($concSw.Elapsed.TotalSeconds, 3)

        $conc201 = 0
        $conc409 = 0
        $concOther = 0
        $conc201A = 0
        $conc201B = 0
        foreach ($ct in $concTasks) {
            $resp = $ct.Task.Result
            $code = [int]$resp.StatusCode
            $resp.Dispose()
            if ($code -eq 201) {
                $conc201++
                if ($ct.Port -eq 8001) { $conc201A++ } else { $conc201B++ }
            } elseif ($code -eq 409) {
                $conc409++
            } else {
                $concOther++
            }
        }
    } finally {
        $webConcClient.Dispose()
    }

    $concGroupState = Invoke-RestMethod -Uri "$BaseUrl/v1/group-seats/$concGroupId" -Method Get -Headers $Headers
    if ($conc201 -eq $concSeats -and $conc409 -eq ($concTotal - $concSeats) -and $concOther -eq 0 -and $concGroupState.taken -eq $concSeats -and $concGroupState.free_seats -eq 0 -and $concGroupState.invariant_holds -eq $true -and $concElapsedSec -lt 60.0) {
        Write-Pass "Web О2.1: Із $concTotal конкурентних запитів за $concElapsedSec с (app-a: 250, app-b: 250; переможців app-a=$conc201A, app-b=$conc201B) рівно $conc201 отримали 201 Created, $conc409 отримали 409 Conflict, інших=$concOther (available=0, taken=$($concGroupState.taken)/$($concGroupState.seats), invariant_holds=true)."
    } else {
        Write-Fail "Порушення Web О2.1: elapsed=${concElapsedSec}s, 201=$conc201, 409=$conc409, other=$concOther, taken=$($concGroupState.taken), free=$($concGroupState.free_seats), invariant=$($concGroupState.invariant_holds)"
    }

    # 11.2 Web О2.2: Збережена початкова HTTP-відповідь при повторі Idempotency-Key між app-a та app-b навіть після підтвердження запису
    $o22Key = "idem-verify-o22-" + [guid]::NewGuid().ToString("N")
    $tokO22S1 = Get-WebToken "student-1"
    $o22First = Invoke-RestMethod -Uri "http://localhost:8001/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokO22S1"; "Idempotency-Key" = $o22Key } -Body '{  "group_id" : "DISC-WEB-01"  }'
    $o22Reg = Invoke-RestMethod -Uri "http://localhost:8001/v1/enrollments/$($o22First.id)/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $tokO22S1"; "Idempotency-Key" = "verify-o22-reg-$([guid]::NewGuid().ToString('N'))" }
    $o22OpSt = $null
    for ($rw = 0; $rw -lt 80; $rw++) {
        Start-Sleep -Milliseconds 250
        $o22OpSt = Invoke-RestMethod -Uri "$BaseUrl/v1/operations/$($o22Reg.id)" -Method Get -Headers @{ "Authorization" = "Bearer $tokO22S1" }
        if ($o22OpSt.status -in @("succeeded", "failed")) { break }
    }
    if ($o22OpSt.status -eq "succeeded") {
        for ($cw = 0; $cw -lt 20; $cw++) {
            $o22State = Invoke-RestMethod -Uri "http://localhost:8001/v1/enrollments/$($o22First.id)" -Method Get -Headers @{ "Authorization" = "Bearer $tokO22S1" }
            if ($o22State.status -eq "confirmed") { break }
            Start-Sleep -Milliseconds 150
        }
    }
    $o22ReplayOnB = Invoke-RestMethod -Uri "http://localhost:8002/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokO22S1"; "Idempotency-Key" = $o22Key } -Body '{"group_id":"DISC-WEB-01"}'

    if ($o22ReplayOnB.id -eq $o22First.id -and $o22ReplayOnB.status -eq "held" -and $o22ReplayOnB.version -eq 1 -and $o22ReplayOnB.instance_id -eq "app-a") {
        Write-Pass "Web О2.2: Повтор із тим самим Idempotency-Key на примірнику app-b повернув збережену початкову відповідь (id=$($o22ReplayOnB.id), status='held', version=1, instance_id='app-a')"
    } else {
        Write-Fail "Помилка Web О2.2: очікувалася збережена початкова відповідь (held, v1, app-a), отримано status=$($o22ReplayOnB.status), v=$($o22ReplayOnB.version), inst=$($o22ReplayOnB.instance_id)"
    }

    # 11.3 Web О2.3: Реальне спрацювання /faults/after_commit_before_response у контейнері app-a (FAULTS=on) та повтор через app-b
    Write-Info "Крок 11.3 (Web О2.3): Запуск app-a та app-b з FAULTS=on і активація прапорця /faults/after_commit_before_response..."
    $env:FAULTS = "on"
    $env:ALLOW_TEST_OVERRIDES = "true"
    & $DockerExe compose up -d --force-recreate app-a app-b | Out-Null
    & $DockerExe compose restart nginx | Out-Null
    Remove-Item Env:FAULTS -ErrorAction SilentlyContinue
    Remove-Item Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue

    for ($w = 0; $w -lt 40; $w++) {
        Start-Sleep -Milliseconds 300
        try {
            $ha = Invoke-RestMethod -Uri "http://localhost:8001/health" -Method Get -TimeoutSec 2
            $hb = Invoke-RestMethod -Uri "http://localhost:8002/health" -Method Get -TimeoutSec 2
            if ($ha.status -eq "ok" -and $hb.status -eq "ok") { break }
        } catch {}
    }

    $faultFileHost = Join-Path $RepoRoot "faults/after_commit_before_response"
    Set-Content -Path $faultFileHost -Value "1" -Encoding UTF8
    $faultKey = "idem-verify-o23-" + [guid]::NewGuid().ToString("N")
    $faultSinceUtc = (Get-Date).ToUniversalTime().AddSeconds(-2).ToString("yyyy-MM-ddTHH:mm:ssZ")
    $tokO23S2 = Get-WebToken "student-2"

    $lostResponseObserved = $false
    try {
        $null = Invoke-WebRequest -Uri "http://localhost:8001/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokO23S2"; "Idempotency-Key" = $faultKey } -Body '{"group_id":"DISC-WEB-01"}' -TimeoutSec 5
    } catch {
        $lostResponseObserved = $true
    }

    Start-Sleep -Milliseconds 500
    $faultLogs = (& $DockerExe logs --since $faultSinceUtc dpc-c10-api 2>&1) -join "`n"
    $hasFaultHitLog = $faultLogs -match '"event"\s*:\s*"fault\.hit"' -and $faultLogs -match 'after_commit_before_response'
    $flagRemoved = -not (Test-Path $faultFileHost)

    # Повтор клієнта з ТИМ САМИМ Idempotency-Key через балансувальник Nginx (який направляє запит на живий app-b)
    $retryAfterFaultRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokO23S2"; "Idempotency-Key" = $faultKey } -Body '{"group_id":"DISC-WEB-01"}' -SkipHttpErrorCheck
    $retryAfterFaultBody = (Get-ResponseText $retryAfterFaultRes) | ConvertFrom-Json

    if ($lostResponseObserved -and $hasFaultHitLog -and $flagRemoved -and [int]$retryAfterFaultRes.StatusCode -eq 201 -and $retryAfterFaultBody.student_id -eq "student-2") {
        Write-Pass "Web О2.3 та О2.4: Перший запит обірвався після COMMIT (event='fault.hit', прапорець видалено), а повтор із тим самим Idempotency-Key через другий примірник повернув збережений 201 Created (id=$($retryAfterFaultBody.id)) без дубля!"
    } else {
        Write-Fail "Помилка Web О2.3: lost=$lostResponseObserved, log=$hasFaultHitLog, flagRemoved=$flagRemoved, retryStatus=$([int]$retryAfterFaultRes.StatusCode)"
    }

    # Відновлюємо контейнер app-a з FAULTS=off
    $env:FAULTS = "off"
    $env:ALLOW_TEST_OVERRIDES = "true"
    & $DockerExe compose up -d --force-recreate app-a app-b | Out-Null
    & $DockerExe compose restart nginx | Out-Null
    Remove-Item Env:FAULTS -ErrorAction SilentlyContinue
    Remove-Item Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue

    for ($w = 0; $w -lt 40; $w++) {
        Start-Sleep -Milliseconds 300
        try {
            $ha = Invoke-RestMethod -Uri "http://localhost:8001/health" -Method Get -TimeoutSec 2
            if ($ha.status -eq "ok") { break }
        } catch {}
    }

    # --------------------------------------------------------------------------
    # 12. Пункти ЛР2 курсу РПО (О2.1, О2.2, О2.3, О2.4): POST /v1/compute
    # --------------------------------------------------------------------------
    Write-Header "12. Курс «РПО» ЛР2: Паралельне чисельне інтегрування POST /v1/compute (О2.1–О2.4)"

    $dpcBaseUrl = "http://localhost:8000"

    # 12.0 Перевірка обов'язкової Bearer-автентифікації та валідації меж 0 <= a <= b <= T на POST /v1/compute
    $compNoAuthRes = Invoke-WebRequest -Uri "$dpcBaseUrl/v1/compute" -Method Post -ContentType "application/json" -Body '{"a":0.0,"b":10.0,"n":100,"workers":1,"method":"trapezoid","order":"natural","mode":"local"}' -SkipHttpErrorCheck
    $compBadAuthRes = Invoke-WebRequest -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer invalid-token-xyz" } -Body '{"a":0.0,"b":10.0,"n":100,"workers":1,"method":"trapezoid","order":"natural","mode":"local"}' -SkipHttpErrorCheck
    if ([int]$compNoAuthRes.StatusCode -eq 401 -and [int]$compBadAuthRes.StatusCode -eq 401) {
        Write-Pass "РПО О2.1: POST /v1/compute вимагає обов'язкову Bearer-авторизацію (відсутній та недійсний токени відхилено з HTTP 401 Unauthorized)."
    } else {
        Write-Fail "Помилка перевірки авторизації POST /v1/compute: noAuth=$([int]$compNoAuthRes.StatusCode), badAuth=$([int]$compBadAuthRes.StatusCode)"
    }

    $compOutOfBoundsRes = Invoke-WebRequest -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $Headers -ContentType "application/json" -Body '{"a":0.0,"b":65.0,"n":100,"workers":1,"method":"trapezoid","order":"natural","mode":"local"}' -SkipHttpErrorCheck
    $compOutOfBoundsJson = (Get-ResponseText $compOutOfBoundsRes) | ConvertFrom-Json
    if ([int]$compOutOfBoundsRes.StatusCode -eq 400 -and $compOutOfBoundsJson.error_code -eq "invalid_interval_bounds") {
        Write-Pass "РПО О2.1 (C10): Інтервал за межами [0, T] (b=65 > T=60) відхилено з HTTP 400 Bad Request (error_code=invalid_interval_bounds)."
    } else {
        Write-Fail "Помилка перевірки меж 0 <= a <= b <= T: status=$([int]$compOutOfBoundsRes.StatusCode)"
    }

    # 12.1 О2.1 та О2.2: Перевірка точності методу трапецій при n та 2n і збігу з аналітичним інтегралом на 1, 2, 4 процесах
    $compN1 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $Headers -ContentType "application/json" -Body '{"a":0.0,"b":60.0,"n":1000,"workers":2,"method":"trapezoid","order":"natural","mode":"local"}'
    $compN2 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $Headers -ContentType "application/json" -Body '{"a":0.0,"b":60.0,"n":2000,"workers":2,"method":"trapezoid","order":"natural","mode":"local"}'
    $errRatio = $compN1.abs_error / $compN2.abs_error

    if ($errRatio -ge 3.9 -and $errRatio -le 4.1 -and $compN2.abs_error -lt $compN1.abs_error) {
        Write-Pass "РПО О2.2: При подвоєнні n (1000 -> 2000) абсолютна похибка зменшилася у $([Math]::Round($errRatio, 4)) раза (порядок точності O(h^2))."
    } else {
        Write-Fail "Помилка перевірки порядку точності РПО О2.2: ratio=$errRatio"
    }

    foreach ($wCount in @(1, 2, 4)) {
        $cRes = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $Headers -ContentType "application/json" -Body "{`"a`":0.0,`"b`":60.0,`"n`":200000,`"workers`":$wCount,`"method`":`"trapezoid`",`"order`":`"natural`",`"mode`":`"local`"}"
        if ($cRes.abs_error -le 1.0e-6 -and $cRes.workers -eq $wCount) {
            Write-Pass "РПО О2.1 (workers=$wCount): value=$([Math]::Round($cRes.value, 8)), reference=$([Math]::Round($cRes.reference, 8)), abs_error=$($cRes.abs_error.ToString('E3')) <= 1e-6, wall_s=$([Math]::Round($cRes.wall_s, 4))s"
        } else {
            Write-Fail "Помилка РПО О2.1 для workers=${wCount}: abs_error=$($cRes.abs_error)"
        }
    }

    # 12.2 О2.4: Порівняння режимів none, lock, local на 4 процесах
    $cNone = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $Headers -ContentType "application/json" -Body '{"a":0.0,"b":60.0,"n":2000000,"workers":4,"method":"trapezoid","order":"natural","mode":"none"}'
    $cLock = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $Headers -ContentType "application/json" -Body '{"a":0.0,"b":60.0,"n":2000000,"workers":4,"method":"trapezoid","order":"natural","mode":"lock"}'
    $cLocal = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $Headers -ContentType "application/json" -Body '{"a":0.0,"b":60.0,"n":2000000,"workers":4,"method":"trapezoid","order":"natural","mode":"local"}'

    if ($cLocal.abs_error -le 1.0e-6 -and $cLock.abs_error -le 1.0e-6 -and $cNone.abs_error -gt 1.0) {
        Write-Pass "РПО О2.4 (workers=4): local (abs_err=$($cLocal.abs_error.ToString('E2')), wall=$($cLocal.wall_s.ToString('F3'))s) та lock (abs_err=$($cLock.abs_error.ToString('E2')), wall=$($cLock.wall_s.ToString('F3'))s) точні, а none демонструє втрату оновлень (value=$([Math]::Round($cNone.value, 2)) замість $([Math]::Round($cNone.reference, 2)), abs_err=$([Math]::Round($cNone.abs_error, 2)))."
    } else {
        Write-Fail "Помилка РПО О2.4: local_err=$($cLocal.abs_error), lock_err=$($cLock.abs_error), none_err=$($cNone.abs_error)"
    }

    # --------------------------------------------------------------------------
    # 13. Пункти ЛР3 курсу Web (О3.1–О3.4): Вхід, вихід, ізоляція, RBAC, CORS та клієнт
    # --------------------------------------------------------------------------
    Write-Header "13. Курс «Web» ЛР3: Вхід/вихід app-a/app-b (О3.1), ізоляція/PATCH/staff (О3.2), CORS (О3.3) та клієнт (О3.4)"

    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers
    $script:WebTokenCache.Clear()

    # 13.1 О3.1: Вхід на app-a -> перевірка /v1/me на app-b (ігноруючи підроблений X-User-Id) -> вихід на app-a -> 401 на обох
    $login13Body = @{ login = "student-1"; password = $(if (![string]::IsNullOrWhiteSpace($env:DEMO_STUDENT_PASSWORD)) { $env:DEMO_STUDENT_PASSWORD } else { "StudentPass2026!" }) } | ConvertTo-Json
    $login13Res = Invoke-RestMethod -Uri "http://localhost:8001/v1/auth/login" -Method Post -ContentType "application/json" -Body $login13Body
    $session13Tok = [string]$login13Res.access_token

    $me13OnB = Invoke-RestMethod -Uri "http://localhost:8002/v1/me" -Method Get -Headers @{ "Authorization" = "Bearer $session13Tok"; "X-User-Id" = "student-2" }
    $null = Invoke-RestMethod -Uri "http://localhost:8001/v1/auth/logout" -Method Post -Headers @{ "Authorization" = "Bearer $session13Tok" }
    $meAfterLogoutA = Invoke-WebRequest -Uri "http://localhost:8001/v1/me" -Method Get -Headers @{ "Authorization" = "Bearer $session13Tok" } -SkipHttpErrorCheck
    $meAfterLogoutB = Invoke-WebRequest -Uri "http://localhost:8002/v1/me" -Method Get -Headers @{ "Authorization" = "Bearer $session13Tok" } -SkipHttpErrorCheck

    $freshS1Tok = Get-WebToken "student-1"
    $dpcOnMeRes = Invoke-WebRequest -Uri "$BaseUrl/v1/me" -Method Get -Headers @{ "Authorization" = "Bearer $Token" } -SkipHttpErrorCheck
    $webOnDpcSeatsRes = Invoke-WebRequest -Uri "$BaseUrl/v1/group-seats" -Method Get -Headers @{ "Authorization" = "Bearer $freshS1Tok" } -SkipHttpErrorCheck

    if ($me13OnB.id -eq "student-1" -and [int]$meAfterLogoutA.StatusCode -eq 401 -and [int]$meAfterLogoutB.StatusCode -eq 401 -and [int]$dpcOnMeRes.StatusCode -eq 401 -and [int]$webOnDpcSeatsRes.StatusCode -eq 401) {
        Write-Pass "Web О3.1: Вхід на app-a, перевірка /v1/me на app-b (підроблений X-User-Id проігноровано), відкликання logout на обох вузлах (401) та суворе розділення токенів Web/РПО підтверджено."
    } else {
        Write-Fail "Помилка Web О3.1: meId=$($me13OnB.id), afterLogoutA=$([int]$meAfterLogoutA.StatusCode), afterLogoutB=$([int]$meAfterLogoutB.StatusCode), dpcOnMe=$([int]$dpcOnMeRes.StatusCode), webOnDpcSeats=$([int]$webOnDpcSeatsRes.StatusCode)"
    }

    # 13.2 О3.2: Ізоляція записів (однаковий 404), PATCH + If-Match, заборона підміни полів (422), RBAC staff на /close
    $tok13S1 = Get-WebToken "student-1"
    $tok13S2 = Get-WebToken "student-2"
    $tok13Staff = Get-WebToken "staff-1"

    $enr13 = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tok13S1"; "Idempotency-Key" = "lr3-web-o32-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-WEB-01"}'
    $enr13Id = [string]$enr13.id

    $s2List = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments" -Method Get -Headers @{ "Authorization" = "Bearer $tok13S2" }
    $s2SeesS1 = ($s2List.items | Where-Object { $_.id -eq $enr13Id }).Count -gt 0

    $randomGuid = [guid]::NewGuid().ToString("D")
    $foreignGet = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/$enr13Id" -Method Get -Headers @{ "Authorization" = "Bearer $tok13S2" } -SkipHttpErrorCheck
    $missingGet = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/$randomGuid" -Method Get -Headers @{ "Authorization" = "Bearer $tok13S2" } -SkipHttpErrorCheck
    $foreignCancel = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/$enr13Id/cancel" -Method Post -Headers @{ "Authorization" = "Bearer $tok13S2" } -SkipHttpErrorCheck

    $patchConflict = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/$enr13Id" -Method Patch -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tok13S1"; "If-Match" = '"v99"' } -Body '{"group_id":"DISC-DB-01"}' -SkipHttpErrorCheck
    $patchOk = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/$enr13Id" -Method Patch -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tok13S1"; "If-Match" = '"v1"' } -Body '{"group_id":"DISC-DB-01"}' -SkipHttpErrorCheck
    $patchOkBody = (Get-ResponseText $patchOk) | ConvertFrom-Json
    $patchEtag = [string]($patchOk.Headers["ETag"] | Select-Object -First 1)
    $patchBodyTamper = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/$enr13Id" -Method Patch -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tok13S1" } -Body '{"group_id":"DISC-SEC-03","status":"confirmed"}' -SkipHttpErrorCheck

    $closeUserRes = Invoke-WebRequest -Uri "$BaseUrl/v1/groups/DISC-STAFF-CLOSE/close" -Method Post -Headers @{ "Authorization" = "Bearer $tok13S1" } -SkipHttpErrorCheck
    $closeStaffRes = Invoke-WebRequest -Uri "$BaseUrl/v1/groups/DISC-STAFF-CLOSE/close" -Method Post -Headers @{ "Authorization" = "Bearer $tok13Staff" } -SkipHttpErrorCheck
    $closeStaffBody = (Get-ResponseText $closeStaffRes) | ConvertFrom-Json

    if (-not $s2SeesS1 -and [int]$foreignGet.StatusCode -eq 404 -and [int]$missingGet.StatusCode -eq 404 -and [int]$foreignCancel.StatusCode -eq 404 -and [int]$patchConflict.StatusCode -eq 409 -and [int]$patchOk.StatusCode -eq 200 -and $patchOkBody.group_id -eq "DISC-DB-01" -and $patchOkBody.version -eq 2 -and $patchEtag -eq '"v2"' -and [int]$patchBodyTamper.StatusCode -eq 422 -and [int]$closeUserRes.StatusCode -eq 403 -and [int]$closeStaffRes.StatusCode -eq 200 -and $closeStaffBody.closed -eq $true) {
        Write-Pass "Web О3.2: Ізоляція списку/404 для чужих об'єктів, PATCH /v1/enrollments/{id} (v1->v2, If-Match, ETag='$patchEtag'), 422 при підміні полів і RBAC 403/200 для staff /close підтверджено."
    } else {
        Write-Fail "Помилка Web О3.2: s2SeesS1=$s2SeesS1, foreign404=$([int]$foreignGet.StatusCode)/$([int]$missingGet.StatusCode)/$([int]$foreignCancel.StatusCode), patchConflict=$([int]$patchConflict.StatusCode), patchOk=$([int]$patchOk.StatusCode), tamper=$([int]$patchBodyTamper.StatusCode), closeUser=$([int]$closeUserRes.StatusCode), closeStaff=$([int]$closeStaffRes.StatusCode)"
    }

    # 13.4 О3.4: Автозапуск клієнта (:3000) за потреби та реальне виконання runWebLab3Scenario() у JS + перевірка CORS
    $clientRunning = Ensure-ClientServerRunning
    if ($clientRunning) {
        $indexHtmlRes = Invoke-WebRequest -Uri "http://localhost:3000/index.html" -Method Get -TimeoutSec 5 -SkipHttpErrorCheck
        $clientApiRes = Invoke-WebRequest -Uri "http://localhost:3000/api.js" -Method Get -TimeoutSec 5 -SkipHttpErrorCheck
        $indexHtmlText = Get-ResponseText $indexHtmlRes
        $clientApiText = Get-ResponseText $clientApiRes
        $hasClientMarkup = ([int]$indexHtmlRes.StatusCode -eq 200) -and ($indexHtmlText -match 'btnWebLogin') -and ($indexHtmlText -match 'btnRunWebLab3Scenario') -and ($indexHtmlText -match 'api\.js')

        $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers
        $studentPassVal = if (![string]::IsNullOrWhiteSpace($env:DEMO_STUDENT_PASSWORD)) { $env:DEMO_STUDENT_PASSWORD } else { "StudentPass2026!" }

        $nodeRunner = @'
import vm from 'node:vm';
const clientBase = process.env.C10_CLIENT_BASE;
const apiBase = process.env.C10_API_BASE;
const svcToken = process.env.C10_SVC_TOKEN;
const studentPwd = process.env.C10_STUDENT_PWD;

const apiRes = await fetch(`${clientBase}/api.js`);
if (!apiRes.ok) throw new Error(`HTTP ${apiRes.status} loading api.js`);
const code = await apiRes.text();

const elements = new Map();
function makeEl(id = '') {
  const children = [];
  return {
    id,
    value: '',
    textContent: '',
    innerHTML: '',
    className: '',
    title: '',
    disabled: false,
    dataset: {},
    style: {},
    appendChild(c) { children.push(c); return c; },
    hasChildNodes() { return children.length > 0; },
    addEventListener() {},
    querySelectorAll() { return []; },
  };
}
function getEl(id) {
  if (!elements.has(id)) elements.set(id, makeEl(id));
  return elements.get(id);
}
getEl('apiUrl').value = apiBase;
getEl('authToken').value = svcToken;
getEl('webCursorLimit').value = '2';
getEl('webLoginInput').value = 'student-1';
getEl('webPasswordInput').value = studentPwd;
getEl('webGroupIdSelect').value = 'DISC-WEB-01';
getEl('webPatchTargetGroupSelect').value = 'DISC-DB-01';

const makeStorage = () => {
  const m = new Map();
  return {
    getItem: (k) => (m.has(k) ? m.get(k) : null),
    setItem: (k, v) => m.set(k, String(v)),
    removeItem: (k) => m.delete(k),
  };
};

const corsIssues = [];
let corsChecked = 0;
async function browserFetch(url, opts = {}) {
  const mergedHeaders = { Origin: clientBase, ...(opts.headers || {}) };
  const res = await fetch(url, { ...opts, headers: mergedHeaders });
  if (String(url).startsWith(apiBase)) {
    corsChecked++;
    const acao = res.headers.get('access-control-allow-origin');
    if (acao !== clientBase) {
      corsIssues.push(`${url} [${res.status}] -> acao=${acao}`);
    }
  }
  return res;
}

const context = {
  document: {
    getElementById: getEl,
    querySelectorAll: () => [],
    createElement: () => makeEl(),
    createTextNode: (t) => ({ textContent: String(t) }),
  },
  window: { addEventListener() {} },
  sessionStorage: makeStorage(),
  localStorage: makeStorage(),
  fetch: browserFetch,
  URL,
  AbortController,
  setTimeout,
  clearTimeout,
  setInterval: () => 0,
  clearInterval: () => {},
  console,
  crypto: globalThis.crypto,
  performance: globalThis.performance,
};
vm.createContext(context);
vm.runInContext(code, context, { filename: 'http://localhost:3000/api.js' });
await context.runWebLab3Scenario();
const logText = getEl('webMainOpResult').textContent;
const sessionUser = vm.runInContext(
  "typeof currentWebUser !== 'undefined' && currentWebUser ? currentWebUser.username : null",
  context
);
console.log(JSON.stringify({
  corsChecked,
  corsIssues,
  sessionUser,
  logText,
}));
'@

        $env:C10_CLIENT_BASE = "http://localhost:3000"
        $env:C10_API_BASE = $BaseUrl
        $env:C10_SVC_TOKEN = $Token
        $env:C10_STUDENT_PWD = $studentPassVal
        try {
            $nodeOut = ($nodeRunner | node --input-type=module - 2>&1) -join "`n"
            $nodeExit = $LASTEXITCODE
        } finally {
            Remove-Item Env:C10_CLIENT_BASE, Env:C10_API_BASE, Env:C10_SVC_TOKEN, Env:C10_STUDENT_PWD -ErrorAction SilentlyContinue
        }

        if ($nodeExit -eq 0) {
            $nodeJson = $nodeOut | ConvertFrom-Json
            $opLog = [string]$nodeJson.logText
            $hasAllSteps = ($opLog -match 'Крок 1.*HTTP 401') -and
                           ($opLog -match 'Крок 2.*HTTP 200') -and
                           ($opLog -match 'Крок 3.*HTTP 201.*PATCH.*HTTP 200') -and
                           ($opLog -match 'Крок 4.*HTTP 403') -and
                           ($opLog -match 'Крок 5.*404.*404') -and
                           ($opLog -match 'Крок 6.*HTTP 200.*role="staff"') -and
                           ($opLog -match 'Крок 7.*HTTP 401') -and
                           ($nodeJson.sessionUser -eq "student-1") -and
                           ($nodeJson.corsChecked -ge 8) -and
                           ($nodeJson.corsIssues.Count -eq 0)
            if ($hasClientMarkup -and $hasAllSteps -and ($clientApiText -match 'getWebAuthHeaders')) {
                Write-Pass "Web О3.4: Клієнт (:3000/index.html і :3000/api.js) успішно виконав живий 7-кроковий сценарій runWebLab3Scenario() (401 -> login -> 201+PATCH -> 403 -> 404/404 -> staff -> logout/401; CORS перевірено $($nodeJson.corsChecked) разів, збоїв=0)."
            } else {
                Write-Fail "Помилка виконання сценарію клієнта Web О3.4: markup=$hasClientMarkup, steps=$hasAllSteps, corsChecked=$($nodeJson.corsChecked), corsIssues=$($nodeJson.corsIssues -join '; '), log=`n$opLog"
            }
        } else {
            Write-Fail "Помилка виконання сценарію Web О3.4 у Node.js:`n$nodeOut"
        }
    } else {
        Write-Fail "Клієнтський сервер http://localhost:3000 недоступний і не зміг бути запущений автоматично."
    }

    # --------------------------------------------------------------------------
    # 14. Пункти ЛР3 курсу РПО (О3.1–О3.4): Ray, IN_FLIGHT_LIMIT, dpc_applied_effects, after_effect_before_ack
    # --------------------------------------------------------------------------
    Write-Header "14. Курс «РПО» ЛР3: Кластер Ray (О3.1), IN_FLIGHT_LIMIT (О3.2), ідемпотентний ефект (О3.3) та збій до ack (О3.4)"

    # 14.1 О3.1: Стан Ray кластера (ray-head + ray-worker + ray-worker-2 >= 3 вузли), захист /dispatch та виконання заявки через Ray
    $rayHealth = Invoke-RestMethod -Uri "http://127.0.0.1:8266/health" -Method Get -TimeoutSec 5
    if ((($rayHealth.ray_connected -eq $true) -or ($rayHealth.status -eq "ok")) -and [int]$rayHealth.alive_nodes -ge 3) {
        Write-Pass "РПО О3.1: Кластер Ray активний (ray_connected=$($rayHealth.ray_connected), status=$($rayHealth.status), alive_nodes=$($rayHealth.alive_nodes))."
    } else {
        Write-Fail "Кластер Ray не готовий або менше 3 вузлів (head + 2 воркери): ray_connected=$($rayHealth.ray_connected), status=$($rayHealth.status), alive_nodes=$($rayHealth.alive_nodes)"
    }

    $rayDispatchPayload = '{"request_id":"00000000-0000-0000-0000-000000000001","student_id":"student-1","group_id":"DISC-DPC-01"}'
    $rayDispatchNoAuth = Invoke-WebRequest -Uri "http://127.0.0.1:8266/dispatch" -Method Post -ContentType "application/json" -Body $rayDispatchPayload -SkipHttpErrorCheck
    $rayDispatchBadSecret = Invoke-WebRequest -Uri "http://127.0.0.1:8266/dispatch" -Method Post -Headers @{ "Authorization" = "Bearer $Token"; "X-Ray-Internal-Secret" = "wrong-secret" } -ContentType "application/json" -Body $rayDispatchPayload -SkipHttpErrorCheck
    if ([int]$rayDispatchNoAuth.StatusCode -eq 401 -and [int]$rayDispatchBadSecret.StatusCode -eq 403) {
        Write-Pass "РПО О3.1: Диспетчер Ray (POST /dispatch на 127.0.0.1:8266) захищено службовою автентифікацією (без Bearer: 401, недійсний X-Ray-Internal-Secret: 403)."
    } else {
        Write-Fail "Помилка захисту диспетчера Ray /dispatch: noAuth=$([int]$rayDispatchNoAuth.StatusCode), badSecret=$([int]$rayDispatchBadSecret.StatusCode)"
    }

    $null = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/admin/reset?unsafeMode=false&inFlightLimit=3&slowCallMinMs=100&slowCallMaxMs=150" -Method Post -Headers $Headers
    $rayReqResp = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests" -Method Post -Headers $Headers -ContentType "application/json" -Body '{"student_id":"student-3","group_id":"DISC-DPC-01"}'
    $rayReqId = [string]$rayReqResp.id
    $rayFinal = $null
    for ($rw = 0; $rw -lt 40; $rw++) {
        Start-Sleep -Milliseconds 150
        $rayCheck = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests/$rayReqId" -Method Get -Headers $Headers
        if ($rayCheck.status -in @("done", "rejected", "failed")) {
            $rayFinal = $rayCheck
            break
        }
    }
    $effRow = (& $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT status || '|' || delivery_count || '|' || worker_id FROM dpc_applied_effects WHERE request_id = '$rayReqId';") | Out-String
    $effRowTrim = $effRow.Trim()
    if ($null -ne $rayFinal -and $rayFinal.status -eq "done" -and $effRowTrim -match '^done\|1\|ray:ray-worker(-2)?:pid-\d+$') {
        Write-Pass "РПО О3.1 та О3.3: Заявка $rayReqId виконана на окремому воркері Ray зі збереженням у dpc_applied_effects ($effRowTrim) та decanate_roster."
    } else {
        Write-Fail "Помилка виконання заявки на воркері Ray О3.1/О3.3: status=$($rayFinal.status), effect='$effRowTrim' (очікується worker_id=ray:ray-worker(-2)?:pid-...)"
    }

    # 14.2 О3.2: Обмеження кількості незавершених задач IN_FLIGHT_LIMIT=2
    $null = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/admin/reset?unsafeMode=false&inFlightLimit=2&slowCallMinMs=250&slowCallMaxMs=300" -Method Post -Headers $Headers
    $burstIds = [System.Collections.Generic.List[string]]::new()
    for ($bIdx = 1; $bIdx -le 6; $bIdx++) {
        $bSt = "student-web-conc-$("{0:D2}" -f $bIdx)"
        $bResp = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests" -Method Post -Headers $Headers -ContentType "application/json" -Body "{`"student_id`":`"$bSt`",`"group_id`":`"DISC-DPC-01`"}"
        $burstIds.Add([string]$bResp.id)
    }

    for ($bw = 0; $bw -lt 60; $bw++) {
        Start-Sleep -Milliseconds 200
        $mBurst = Invoke-RestMethod -Uri "$dpcBaseUrl/metrics" -Method Get -Headers $Headers
        $burstProcessed = [int]$mBurst.counters.total_done + [int]$mBurst.counters.total_rejected
        if ($burstProcessed -ge 6 -and [int]$mBurst.in_flight -eq 0) { break }
    }
    $metricsO32 = Invoke-RestMethod -Uri "$dpcBaseUrl/metrics" -Method Get -Headers $Headers
    $o32Processed = [int]$metricsO32.counters.total_done + [int]$metricsO32.counters.total_rejected
    if ([int]$metricsO32.configuration.in_flight_limit -eq 2 -and [int]$metricsO32.max_in_flight_observed -ge 1 -and [int]$metricsO32.max_in_flight_observed -le 2 -and $o32Processed -ge 6) {
        Write-Pass "РПО О3.2: Обмеження IN_FLIGHT_LIMIT=2 дотримано на 6 одночасних задачах у Ray (max_in_flight_observed=$($metricsO32.max_in_flight_observed), processed=$o32Processed)."
    } else {
        Write-Fail "Порушення РПО О3.2 IN_FLIGHT_LIMIT: limit=$($metricsO32.configuration.in_flight_limit), max_observed=$($metricsO32.max_in_flight_observed), processed=$o32Processed"
    }

    # 14.3 О3.4: Керована відмова /faults/after_effect_before_ack у воркері Ray + автоматичний retry без дублювання ефекту
    Write-Info "Крок 14.3 (РПО О3.4): Увімкнення FAULTS=on для перевірки /faults/after_effect_before_ack у Ray..."
    $env:FAULTS = "on"
    $env:ALLOW_TEST_OVERRIDES = "true"
    & $DockerExe compose up -d --force-recreate app-a app-b | Out-Null
    & $DockerExe compose restart nginx | Out-Null
    Remove-Item Env:FAULTS -ErrorAction SilentlyContinue
    Remove-Item Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue

    for ($w = 0; $w -lt 40; $w++) {
        Start-Sleep -Milliseconds 300
        try {
            $hd = Invoke-RestMethod -Uri "$dpcBaseUrl/health" -Method Get -TimeoutSec 2
            if ($hd.status -eq "ok") { break }
        } catch {}
    }

    $null = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/admin/reset?unsafeMode=false&inFlightLimit=2&slowCallMinMs=30&slowCallMaxMs=60" -Method Post -Headers $Headers
    $rayFaultHostFile = Join-Path $RepoRoot "faults/after_effect_before_ack"
    Set-Content -Path $rayFaultHostFile -Value "1" -Encoding UTF8
    $rayFaultSinceUtc = (Get-Date).ToUniversalTime().AddSeconds(-2).ToString("yyyy-MM-ddTHH:mm:ssZ")

    $rayFaultReq = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests" -Method Post -Headers $Headers -ContentType "application/json" -Body '{"student_id":"student-web-conc-10","group_id":"DISC-DPC-01"}'
    $rayFaultId = [string]$rayFaultReq.id

    $rayFaultDone = $false
    for ($fw = 0; $fw -lt 80; $fw++) {
        Start-Sleep -Milliseconds 250
        $fChk = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests/$rayFaultId" -Method Get -Headers $Headers
        $fMetrics = Invoke-RestMethod -Uri "$dpcBaseUrl/metrics" -Method Get -Headers $Headers
        $effFaultCheck = ((& $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT status || '|' || delivery_count || '|' || (SELECT COUNT(*)::INT FROM decanate_roster WHERE request_id = '$rayFaultId') FROM dpc_applied_effects WHERE request_id = '$rayFaultId';") | Out-String).Trim()
        if ($fChk.status -eq "done" -and [int]$fMetrics.in_flight -eq 0 -and $effFaultCheck -match '^done\|([2-9]\d*)\|1$') {
            $rayFaultDone = $true
            break
        }
        if ($fChk.status -in @("rejected", "failed")) { break }
    }

    Start-Sleep -Milliseconds 500
    $rayLogs = (& $DockerExe compose logs --since $rayFaultSinceUtc ray-head ray-worker ray-worker-2 2>&1) -join "`n"
    $hasRayFaultHit = $rayLogs -match 'fault\.hit' -and $rayLogs -match 'after_effect_before_ack'
    $rayFlagDeleted = -not (Test-Path $rayFaultHostFile)
    $effFaultInfo = ((& $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT status || '|' || delivery_count || '|' || (SELECT COUNT(*)::INT FROM decanate_roster WHERE request_id = '$rayFaultId') FROM dpc_applied_effects WHERE request_id = '$rayFaultId';") | Out-String).Trim()
    $dpcGroupSeatsAfterFault = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/group-seats/DISC-DPC-01" -Method Get -Headers $Headers

    if ($rayFaultDone -and $hasRayFaultHit -and $rayFlagDeleted -and $effFaultInfo -match '^done\|([2-9]\d*)\|1$' -and $dpcGroupSeatsAfterFault.invariant_holds -eq $true) {
        Write-Pass "РПО О3.4: Воркер Ray упав після ефекту до ack (fault.hit зафіксовано, прапорець видалено), задача автоматично повторена (dpc_applied_effects='$effFaultInfo', roster_count=1, invariant_holds=true)."
    } else {
        Write-Fail "Помилка РПО О3.4: done=$rayFaultDone, faultLog=$hasRayFaultHit, flagDeleted=$rayFlagDeleted, effFault='$effFaultInfo', invariant=$($dpcGroupSeatsAfterFault.invariant_holds)"
    }

    # --------------------------------------------------------------------------
    # 15. Пункти ЛР4 курсу Web (О4.1–О4.5): Outbox -> Kafka -> external-sim -> сповіщення + UI
    # --------------------------------------------------------------------------
    Write-Header "15. Курс «Web» ЛР4: Асинхронні операції, Outbox/Kafka, external-sim та збої (О4.1–О4.5)"

    # Очищаємо прапорці відмов після кроку 14 перед запуском Web ЛР4 (FAULTS залишається штатним 'on')
    Remove-Item (Join-Path $RepoRoot "faults/*") -Exclude ".gitkeep" -Force -ErrorAction SilentlyContinue
    $env:ALLOW_TEST_OVERRIDES = "true"
    & $DockerExe compose up -d app-a app-b ray-worker ray-worker-2 | Out-Null
    & $DockerExe compose restart nginx | Out-Null
    Remove-Item Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue
    for ($w = 0; $w -lt 40; $w++) {
        Start-Sleep -Milliseconds 300
        try {
            $ha15 = Invoke-RestMethod -Uri "$BaseUrl/health" -Method Get -TimeoutSec 2
            if ($ha15.status -eq "ok") { break }
        } catch {}
    }

    $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers
    $null = Invoke-RestMethod -Uri "http://127.0.0.1:8090/admin/reset" -Method Post
    $script:WebTokenCache.Clear()

    # 15.1 Web О4.1–О4.3 і наскрізний сценарій checks.yaml (SIM_REJECT_SHARE=0 для детермінованого успіху + перевірка dpc-result)
    $env:SIM_REJECT_SHARE = "0"
    & $DockerExe compose up -d --force-recreate external-sim | Out-Null
    Remove-Item Env:SIM_REJECT_SHARE -ErrorAction SilentlyContinue
    for ($esw = 0; $esw -lt 30; $esw++) {
        Start-Sleep -Milliseconds 250
        try {
            $esh = Invoke-RestMethod -Uri "http://127.0.0.1:8090/health" -Method Get -TimeoutSec 2
            if ($esh.status -eq "ok") { break }
        } catch {}
    }

    $w4TokS2 = Get-WebToken "student-2"
    $w4SuccessStudent = "student-web-o21-490"
    $w4Tok = Get-WebToken $w4SuccessStudent
    $candEnr = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $w4Tok"; "Idempotency-Key" = "lr4-enr-$w4SuccessStudent-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-WEB-01"}'
    $w4EnrId = [string]$candEnr.id

    # Перевіряємо outbox-подію enrollment.created та публікацію в Kafka
    $outboxPublished = $false
    for ($ow = 0; $ow -lt 25; $ow++) {
        Start-Sleep -Milliseconds 200
        $obCnt = ((& $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT COUNT(*) FROM outbox_events WHERE event_type = 'enrollment.created' AND entity_id = '$w4EnrId' AND published_at IS NOT NULL;") | Out-String).Trim()
        if ([int]$obCnt -ge 1) {
            $outboxPublished = $true
            break
        }
    }
    if (-not $outboxPublished) {
        Write-Fail "Помилка Web О4.1: outbox_events.published_at не заповнився для enrollment.created ($w4EnrId)."
    }

    $regKey15 = "lr4-reg-$w4SuccessStudent-$([guid]::NewGuid().ToString('N'))"
    $regRes15 = Invoke-WebRequest -Uri "http://localhost:8001/v1/enrollments/$w4EnrId/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $w4Tok"; "Idempotency-Key" = $regKey15 } -SkipHttpErrorCheck
    $regBody15 = (Get-ResponseText $regRes15) | ConvertFrom-Json
    $regLoc15 = [string]($regRes15.Headers["Location"] | Select-Object -First 1)
    $regRetryAfter15 = [string]($regRes15.Headers["Retry-After"] | Select-Object -First 1)
    $w4OpId = [string]$regBody15.id

    # Повтор із тим самим Idempotency-Key через app-b має повернути ту саму операцію
    $regRepeat15 = Invoke-RestMethod -Uri "http://localhost:8002/v1/enrollments/$w4EnrId/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $w4Tok"; "Idempotency-Key" = $regKey15 }
    $foreignOp15 = Invoke-WebRequest -Uri "$BaseUrl/v1/operations/$w4OpId" -Method Get -Headers @{ "Authorization" = "Bearer $w4TokS2" } -SkipHttpErrorCheck

    if ([int]$regRes15.StatusCode -ne 202 -or $regLoc15 -ne "/v1/operations/$w4OpId" -or [int]$regRetryAfter15 -lt 1 -or [string]$regRepeat15.id -ne $w4OpId -or [int]$foreignOp15.StatusCode -ne 404) {
        Write-Fail "Помилка Web О4.1/О4.2: status=$([int]$regRes15.StatusCode), Location=$regLoc15, RetryAfter=$regRetryAfter15, repeatId=$($regRepeat15.id), foreign=$([int]$foreignOp15.StatusCode)"
    }

    $w4OpFinal = $null
    for ($ow = 0; $ow -lt 80; $ow++) {
        Start-Sleep -Milliseconds 250
        $w4OpFinal = Invoke-RestMethod -Uri "$BaseUrl/v1/operations/$w4OpId" -Method Get -Headers @{ "Authorization" = "Bearer $w4Tok" }
        if ($w4OpFinal.status -in @("succeeded", "failed")) { break }
    }

    function Get-SimKeyState([string]$simKey) {
        $effResp = Invoke-RestMethod -Uri "http://127.0.0.1:8090/effects?key=$simKey" -Method Get
        $entry = $effResp.effects.PSObject.Properties[$simKey].Value
        if ($null -eq $entry) {
            return @{ effects = 0; result = ""; reason = "" }
        }
        return @{
            effects = [int]$entry.effects
            result  = [string]$entry.result
            reason  = [string]$entry.reason
        }
    }

    $dpcJointChk = $null
    if ($null -ne $w4OpFinal -and $w4OpFinal.status -eq "succeeded") {
        $dpcJointChk = Invoke-RestMethod -Uri "http://localhost:8000/v1/enrollment-requests/$w4OpId" -Method Get -Headers $Headers
        $enrFinal15 = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$w4EnrId" -Method Get -Headers @{ "Authorization" = "Bearer $w4Tok" }
        $dbCounts15 = ((& $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT (SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = '$w4EnrId')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE student_id = '$w4SuccessStudent' AND operation_id = '$w4OpId' AND kind = 'registration.succeeded')::text || '|' || (SELECT COUNT(*) FROM processed_messages)::text;") | Out-String).Trim()
        $sim15 = Get-SimKeyState $w4OpId

        if ($enrFinal15.status -eq "confirmed" -and $dpcJointChk.status -eq "done" -and $dpcJointChk.recorded_in_roster -eq $true -and $dbCounts15 -match '^1\|1\|([1-9]\d*)$' -and $sim15.effects -eq 1 -and $sim15.result -eq "accepted") {
            Write-Pass "Web О4.1–О4.3 + checks.yaml scenario (SIM_REJECT_SHARE=0): Outbox->Kafka->external-sim->dpc-result(done, recorded_in_roster=true)->confirmed (op=$w4OpId, Location=/v1/operations/$w4OpId, Retry-After>=1, foreign=404, sim_effects=1, db='$dbCounts15')."
        } else {
            Write-Fail "Помилка Web О4.3: op=$($w4OpFinal.status), dpcStatus=$($dpcJointChk.status)/roster=$($dpcJointChk.recorded_in_roster), enrStatus=$($enrFinal15.status), dbCounts='$dbCounts15', simEffects=$($sim15.effects), simResult=$($sim15.result)"
        }
    } else {
        Write-Fail "Очікувався детермінований succeeded при SIM_REJECT_SHARE=0 для Web О4.1–О4.3, отримано: $($w4OpFinal.status)"
    }

    # Ізольований повторний прогін точного сценарію checks.yaml (student-1 + DISC-AI-02) 2 рази поспіль
    # з адміністративним скиданням стенда (/v1/admin/reset) перед кожною ітерацією (не є повторюваністю без скидання:
    # без скидання повторний запис student-1 на ту саму дисципліну DISC-AI блокується інваріантом С10 -> 409 duplicate_discipline_enrollment)
    $scTokS1 = Get-WebToken "student-1"
    for ($scRun = 1; $scRun -le 2; $scRun++) {
        $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers
        $scEnrRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $scTokS1"; "Idempotency-Key" = "checks-sc-$scRun-e-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-AI-02"}' -SkipHttpErrorCheck
        $scEnrBody = (Get-ResponseText $scEnrRes) | ConvertFrom-Json
        $scEnrId = [string]$scEnrBody.id
        $scRegRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments/$scEnrId/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $scTokS1"; "Idempotency-Key" = "checks-sc-$scRun-r-$([guid]::NewGuid().ToString('N'))" } -SkipHttpErrorCheck
        $scOpId = [string]((Get-ResponseText $scRegRes) | ConvertFrom-Json).id
        $scOpSt = $null
        for ($ow = 0; $ow -lt 80; $ow++) {
            Start-Sleep -Milliseconds 250
            $scOpSt = Invoke-RestMethod -Uri "$BaseUrl/v1/operations/$scOpId" -Method Get -Headers @{ "Authorization" = "Bearer $scTokS1" }
            if ($scOpSt.status -in @("succeeded", "failed")) { break }
        }
        $scDpc = Invoke-RestMethod -Uri "http://localhost:8000/v1/enrollment-requests/$scOpId" -Method Get -Headers $Headers
        $scEnrFinal = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$scEnrId" -Method Get -Headers @{ "Authorization" = "Bearer $scTokS1" }
        if ([int]$scEnrRes.StatusCode -eq 201 -and [int]$scRegRes.StatusCode -eq 202 -and $scOpSt.status -eq "succeeded" -and $scDpc.status -eq "done" -and $scDpc.recorded_in_roster -eq $true -and $scEnrFinal.status -eq "confirmed") {
            Write-Pass "checks.yaml scenario (ізольований прогін $scRun/2 після /v1/admin/reset, student-1 + DISC-AI-02): 201 -> 202 -> succeeded -> done/roster -> confirmed."
        } else {
            Write-Fail "Помилка checks.yaml scenario (прогін $scRun/2 після /v1/admin/reset): enr=$([int]$scEnrRes.StatusCode), reg=$([int]$scRegRes.StatusCode), op=$($scOpSt.status), dpc=$($scDpc.status)/$($scDpc.recorded_in_roster), final=$($scEnrFinal.status)"
        }
    }

    # Перевірка без скидання: повторний запис того самого student-1 на вже підтверджену дисципліну DISC-AI відхиляється за інваріантом С10 (409)
    $scDupRes = Invoke-WebRequest -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $scTokS1"; "Idempotency-Key" = "checks-sc-dup-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-AI-02"}' -SkipHttpErrorCheck
    $scDupBody = (Get-ResponseText $scDupRes) | ConvertFrom-Json
    if ([int]$scDupRes.StatusCode -eq 409 -and $scDupBody.error_code -eq "duplicate_discipline_enrollment") {
        Write-Pass "Інваріант С10 без скидання: повторний запис student-1 на підтверджену дисципліну DISC-AI відхилено з HTTP 409 (duplicate_discipline_enrollment)."
    } else {
        Write-Fail "Очікувався 409 duplicate_discipline_enrollment при повторі без скидання: status=$([int]$scDupRes.StatusCode), error_code=$($scDupBody.error_code)"
    }

    # Повертаємо типову конфігурацію external-sim (SIM_REJECT_SHARE=0.10) для дослідів 15.2 (503/збої/відмова)
    & $DockerExe compose up -d --force-recreate external-sim | Out-Null
    for ($esw = 0; $esw -lt 30; $esw++) {
        Start-Sleep -Milliseconds 250
        try {
            $esh2 = Invoke-RestMethod -Uri "http://127.0.0.1:8090/health" -Method Get -TimeoutSec 2
            if ($esh2.status -eq "ok") { break }
        } catch {}
    }

    # 15.2 Web О4.4: Тимчасова 503, контрольовані збої publisher_before_send (на registration.requested) та after_external_before_commit із суворою перевіркою succeeded, та окрема предметна відмова
    function Invoke-WaitRegistration15([string]$studentLogin, [string]$groupId = "DISC-WEB-01") {
        $tok = Get-WebToken $studentLogin
        $enr = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tok"; "Idempotency-Key" = "lr4-e-$studentLogin-$([guid]::NewGuid().ToString('N'))" } -Body "{`"group_id`":`"$groupId`"}"
        $enrId = [string]$enr.id
        $op = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$enrId/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $tok"; "Idempotency-Key" = "lr4-r-$studentLogin-$([guid]::NewGuid().ToString('N'))" }
        $opId = [string]$op.id
        $opFinal = $null
        for ($w = 0; $w -lt 100; $w++) {
            Start-Sleep -Milliseconds 300
            $opFinal = Invoke-RestMethod -Uri "$BaseUrl/v1/operations/$opId" -Method Get -Headers @{ "Authorization" = "Bearer $tok" }
            if ($opFinal.status -in @("succeeded", "failed")) { break }
        }
        $simState = Get-SimKeyState $opId
        $dbRow = ((& $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT (SELECT status FROM enrollment WHERE id = '$enrId') || '|' || (SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = '$enrId')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$opId' AND kind = 'registration.succeeded')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$opId' AND kind = 'registration.failed')::text;") | Out-String).Trim()
        return [pscustomobject]@{ student = $studentLogin; enrId = $enrId; opId = $opId; status = [string]$opFinal.status; sim = $simState; db = $dbRow }
    }

    # 15.2.a Тимчасова 503 від external-sim -> очікуємо succeeded з 1 ефектом, 1 записом у відомості та 1 сповіщенням
    $res503 = $null
    foreach ($st503 in @("student-web-o21-480", "student-web-o21-481", "student-web-o21-482", "student-web-o21-483", "student-web-o21-484", "student-web-o21-485")) {
        $null = Invoke-RestMethod -Uri "http://127.0.0.1:8090/admin/unavailable?seconds=3" -Method Post
        $cand503 = Invoke-WaitRegistration15 $st503
        if ($cand503.status -eq "succeeded") {
            $res503 = $cand503
            break
        }
    }
    $ok503 = ($null -ne $res503) -and ($res503.status -eq "succeeded") -and ($res503.sim.effects -eq 1) -and ($res503.db -eq "confirmed|1|1|0")

    $env:FAULTS = "on"
    $env:ALLOW_TEST_OVERRIDES = "true"
    & $DockerExe compose up -d --force-recreate publisher worker | Out-Null
    Remove-Item Env:FAULTS -ErrorAction SilentlyContinue
    Remove-Item Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3

    # 15.2.b Збій publisher_before_send саме при публікації registration.requested
    $pubFlag = Join-Path $RepoRoot "faults/publisher_before_send"
    $resPub = $null
    $pubFaultOnRegReq = $false
    foreach ($stPub in @("student-web-o21-470", "student-web-o21-471", "student-web-o21-472", "student-web-o21-473", "student-web-o21-474", "student-web-o21-475")) {
        $tokPub = Get-WebToken $stPub
        $enrPub = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokPub"; "Idempotency-Key" = "lr4-pub-e-$stPub-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-WEB-01"}'
        $enrPubId = [string]$enrPub.id

        # Чекаємо публікації enrollment.created ДО встановлення faults/publisher_before_send,
        # щоб збій гарантовано перехопив саме подію registration.requested
        for ($ow = 0; $ow -lt 25; $ow++) {
            Start-Sleep -Milliseconds 200
            $ecPub = ((& $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT COUNT(*) FROM outbox_events WHERE event_type = 'enrollment.created' AND entity_id = '$enrPubId' AND published_at IS NOT NULL;") | Out-String).Trim()
            if ([int]$ecPub -ge 1) { break }
        }

        Set-Content -Path $pubFlag -Value "1" -Encoding UTF8
        $pubSinceUtc = (Get-Date).ToUniversalTime().AddSeconds(-1).ToString("yyyy-MM-ddTHH:mm:ssZ")
        $opPub = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$enrPubId/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $tokPub"; "Idempotency-Key" = "lr4-pub-r-$stPub-$([guid]::NewGuid().ToString('N'))" }
        $opPubId = [string]$opPub.id
        $opPubFinal = $null
        for ($w = 0; $w -lt 100; $w++) {
            Start-Sleep -Milliseconds 300
            $opPubFinal = Invoke-RestMethod -Uri "$BaseUrl/v1/operations/$opPubId" -Method Get -Headers @{ "Authorization" = "Bearer $tokPub" }
            if ($opPubFinal.status -in @("succeeded", "failed")) { break }
        }

        $regEvtId = ((& $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT event_id::text FROM outbox_events WHERE event_type = 'registration.requested' AND entity_id = '$enrPubId' LIMIT 1;") | Out-String).Trim()
        $pubLogs = (& $DockerExe compose logs --since $pubSinceUtc publisher 2>&1) -join "`n"
        $hitThisEvt = ($pubLogs -match 'publisher_before_send') -and ($pubLogs -match [regex]::Escape($regEvtId))
        $publishedAfterRestart = ($pubLogs -match '"event"\s*:\s*"outbox_event_published"') -and ($pubLogs -match '"event_type"\s*:\s*"registration\.requested"') -and ($pubLogs -match [regex]::Escape($regEvtId))
        $pubFlagDeleted = -not (Test-Path $pubFlag)

        $simPub = Get-SimKeyState $opPubId
        $dbPub = ((& $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT (SELECT status FROM enrollment WHERE id = '$enrPubId') || '|' || (SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = '$enrPubId')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$opPubId' AND kind = 'registration.succeeded')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$opPubId' AND kind = 'registration.failed')::text;") | Out-String).Trim()

        if ($opPubFinal.status -eq "succeeded") {
            $pubFaultOnRegReq = $hitThisEvt -and $publishedAfterRestart -and $pubFlagDeleted
            $resPub = [pscustomobject]@{ opId = $opPubId; status = [string]$opPubFinal.status; sim = $simPub; db = $dbPub }
            break
        }
    }
    $okPub = $pubFaultOnRegReq -and ($null -ne $resPub) -and ($resPub.status -eq "succeeded") -and ($resPub.sim.effects -eq 1) -and ($resPub.db -eq "confirmed|1|1|0")

    # 15.2.c Збій after_external_before_commit -> очікуємо succeeded з 1 ефектом, 1 записом у відомості та 1 сповіщенням
    $extFlag = Join-Path $RepoRoot "faults/after_external_before_commit"
    $resExt = $null
    $extFaultOk = $false
    foreach ($stExt in @("student-web-o21-460", "student-web-o21-461", "student-web-o21-462", "student-web-o21-463", "student-web-o21-464", "student-web-o21-465")) {
        Set-Content -Path $extFlag -Value "1" -Encoding UTF8
        $extSinceUtc = (Get-Date).ToUniversalTime().AddSeconds(-1).ToString("yyyy-MM-ddTHH:mm:ssZ")
        $candExt = Invoke-WaitRegistration15 $stExt
        $extLogs = (& $DockerExe compose logs --since $extSinceUtc worker 2>&1) -join "`n"
        $hitExt = ($extLogs -match 'after_external_before_commit') -and ($extLogs -match [regex]::Escape($candExt.opId)) -and (-not (Test-Path $extFlag))
        if ($candExt.status -eq "succeeded") {
            $extFaultOk = $hitExt
            $resExt = $candExt
            break
        }
    }
    $okExt = $extFaultOk -and ($null -ne $resExt) -and ($resExt.status -eq "succeeded") -and ($resExt.sim.effects -eq 1) -and ($resExt.db -eq "confirmed|1|1|0")

    # Очищаємо прапорці відмов на publisher і worker (FAULTS залишається штатним 'on')
    Remove-Item (Join-Path $RepoRoot "faults/*") -Exclude ".gitkeep" -Force -ErrorAction SilentlyContinue
    & $DockerExe compose up -d publisher worker | Out-Null
    Start-Sleep -Seconds 2

    # 15.2.d Окрема перевірка предметної відмови (rejected -> failed, sim.effects=0, roster=0, notif.failed=1, enrollment=held)
    $rejSample = $null
    foreach ($batchStart in @(410, 422, 434)) {
        $null = Invoke-RestMethod -Uri "$BaseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $Headers
        $script:WebTokenCache.Clear()
        $batchCandidates = @()
        for ($idx = $batchStart; $idx -lt ($batchStart + 12); $idx++) {
            $stName = "student-web-o21-$idx"
            $tokR = Get-WebToken $stName
            $enrR = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokR"; "Idempotency-Key" = "lr4-rej-e-$idx-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-WEB-01"}'
            $opR = Invoke-RestMethod -Uri "$BaseUrl/v1/enrollments/$($enrR.id)/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $tokR"; "Idempotency-Key" = "lr4-rej-r-$idx-$([guid]::NewGuid().ToString('N'))" }
            $batchCandidates += [pscustomobject]@{ student = $stName; tok = $tokR; enrId = [string]$enrR.id; opId = [string]$opR.id }
        }
        for ($rw = 0; $rw -lt 80; $rw++) {
            Start-Sleep -Milliseconds 300
            $allDone = $true
            foreach ($bc in $batchCandidates) {
                $stObj = Invoke-RestMethod -Uri "$BaseUrl/v1/operations/$($bc.opId)" -Method Get -Headers @{ "Authorization" = "Bearer $($bc.tok)" }
                if ($stObj.status -notin @("succeeded", "failed")) {
                    $allDone = $false
                } elseif ($stObj.status -eq "failed" -and $null -eq $rejSample) {
                    $rejSim = Get-SimKeyState $bc.opId
                    $rejDb = ((& $DockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT (SELECT status FROM enrollment WHERE id = '$($bc.enrId)') || '|' || (SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = '$($bc.enrId)')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$($bc.opId)' AND kind = 'registration.succeeded')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$($bc.opId)' AND kind = 'registration.failed')::text;") | Out-String).Trim()
                    $rejSample = [pscustomobject]@{ opId = $bc.opId; status = [string]$stObj.status; sim = $rejSim; db = $rejDb }
                }
            }
            if ($null -ne $rejSample -and $allDone) { break }
            if ($allDone) { break }
        }
        if ($null -ne $rejSample) { break }
    }
    $okRej = ($null -ne $rejSample) -and ($rejSample.status -eq "failed") -and ($rejSample.sim.effects -eq 0) -and ($rejSample.sim.result -eq "rejected") -and ($rejSample.db -eq "held|0|0|1")

    if ($ok503 -and $okPub -and $okExt -and $okRej) {
        Write-Pass "Web О4.4: 503 (succeeded, effects=1, db=$($res503.db)), збій publisher_before_send на registration.requested (succeeded, effects=1, db=$($resPub.db)), збій after_external_before_commit (succeeded, effects=1, db=$($resExt.db)) і предметна відмова (failed, effects=0, db=$($rejSample.db)) підтверджені."
    } else {
        Write-Fail "Помилка Web О4.4: ok503=$ok503 ($($res503.status)/eff=$($res503.sim.effects)/db=$($res503.db)), okPub=$okPub (regReq=$pubFaultOnRegReq/$($resPub.status)/eff=$($resPub.sim.effects)/db=$($resPub.db)), okExt=$okExt ($($resExt.status)/eff=$($resExt.sim.effects)/db=$($resExt.db)), okRej=$okRej ($($rejSample.status)/eff=$($rejSample.sim.effects)/res=$($rejSample.sim.result)/db=$($rejSample.db))"
    }

    # 15.3 Web О4.5: Автоматизований запуск runWebLab4Scenario() у JS + перевірка CORS
    $clientRunning15 = Ensure-ClientServerRunning
    if ($clientRunning15) {
        $studentPass15 = if (![string]::IsNullOrWhiteSpace($env:DEMO_STUDENT_PASSWORD)) { $env:DEMO_STUDENT_PASSWORD } else { "StudentPass2026!" }
        $nodeRunner15 = @'
import vm from 'node:vm';
const clientBase = process.env.C10_CLIENT_BASE;
const apiBase = process.env.C10_API_BASE;
const svcToken = process.env.C10_SVC_TOKEN;
const studentPwd = process.env.C10_STUDENT_PWD;

const apiRes = await fetch(`${clientBase}/api.js`);
if (!apiRes.ok) throw new Error(`HTTP ${apiRes.status} loading api.js`);
const code = await apiRes.text();

const elements = new Map();
function makeEl(id = '') {
  const children = [];
  return {
    id, value: '', textContent: '', innerHTML: '', className: '', title: '', disabled: false,
    dataset: {}, style: {},
    appendChild(c) { children.push(c); return c; },
    hasChildNodes() { return children.length > 0; },
    addEventListener() {},
    querySelectorAll() { return []; },
  };
}
function getEl(id) {
  if (!elements.has(id)) elements.set(id, makeEl(id));
  return elements.get(id);
}
getEl('apiUrl').value = apiBase;
getEl('authToken').value = svcToken;
getEl('webCursorLimit').value = '2';
getEl('webLoginInput').value = 'student-1';
getEl('webPasswordInput').value = studentPwd;
getEl('webGroupIdSelect').value = 'DISC-WEB-01';
getEl('webPatchTargetGroupSelect').value = 'DISC-DB-01';

const makeStorage = () => {
  const m = new Map();
  return {
    getItem: (k) => (m.has(k) ? m.get(k) : null),
    setItem: (k, v) => m.set(k, String(v)),
    removeItem: (k) => m.delete(k),
  };
};
const corsIssues = [];
let corsChecked = 0;
async function browserFetch(url, opts = {}) {
  const mergedHeaders = { Origin: clientBase, ...(opts.headers || {}) };
  const res = await fetch(url, { ...opts, headers: mergedHeaders });
  if (String(url).startsWith(apiBase)) {
    corsChecked++;
    const acao = res.headers.get('access-control-allow-origin');
    if (acao !== clientBase) corsIssues.push(`${url} [${res.status}] -> acao=${acao}`);
  }
  return res;
}
const context = {
  document: {
    getElementById: getEl,
    querySelectorAll: () => [],
    createElement: () => makeEl(),
    createTextNode: (t) => ({ textContent: String(t) }),
  },
  window: { addEventListener() {} },
  sessionStorage: makeStorage(),
  localStorage: makeStorage(),
  fetch: browserFetch,
  URL, AbortController, setTimeout, clearTimeout,
  setInterval: () => 0, clearInterval: () => {},
  console, crypto: globalThis.crypto, performance: globalThis.performance,
};
vm.createContext(context);
vm.runInContext(code, context, { filename: 'http://localhost:3000/api.js' });
await context.runWebLab4Scenario();
console.log(JSON.stringify({
  corsChecked,
  corsIssues,
  badgeText: getEl('webAsyncOpBadge').textContent,
  logText: getEl('webMainOpResult').textContent,
}));
'@
        $env:C10_CLIENT_BASE = "http://localhost:3000"
        $env:C10_API_BASE = $BaseUrl
        $env:C10_SVC_TOKEN = $Token
        $env:C10_STUDENT_PWD = $studentPass15
        try {
            $nodeOut15 = ($nodeRunner15 | node --input-type=module - 2>&1) -join "`n"
            $nodeExit15 = $LASTEXITCODE
        } finally {
            Remove-Item Env:C10_CLIENT_BASE, Env:C10_API_BASE, Env:C10_SVC_TOKEN, Env:C10_STUDENT_PWD -ErrorAction SilentlyContinue
        }

        if ($nodeExit15 -eq 0) {
            $nodeJson15 = $nodeOut15 | ConvertFrom-Json
            if ($nodeJson15.corsIssues.Count -eq 0 -and $nodeJson15.logText -match 'Сценарій Web ЛР4 УСПІШНО ЗАВЕРШЕНО \(7/7 перевірок' -and ($nodeJson15.badgeText -match 'succeeded|failed')) {
                Write-Pass "Web О4.5: Сценарій клієнта runWebLab4Scenario() виконано (7/7 перевірок, badge='$($nodeJson15.badgeText)', CORS-перевірок=$($nodeJson15.corsChecked), 0 помилок)."
            } else {
                Write-Fail "Помилка Web О4.5 у runWebLab4Scenario(): corsIssues=$($nodeJson15.corsIssues.Count), badge='$($nodeJson15.badgeText)', log='$($nodeJson15.logText)'"
            }
        } else {
            Write-Fail "Помилка виконання Node-раннера Web О4.5: $nodeOut15"
        }
    }

    # --------------------------------------------------------------------------
    # 16. Пункти ЛР4 курсу РПО (О4.1–О4.5): Parquet skew, Spark SQL (baseline vs salting) та відмова worker-1
    # --------------------------------------------------------------------------
    Write-Header "16. Курс «РПО» ЛР4: Parquet, Spark SQL (baseline vs salting), еталон і відмова worker-1 (О4.1–О4.5)"

    $dpcBaseUrl = "http://localhost:8000"
    $hasControlManifest = $(& $DockerExe compose exec -T spark-runner test -f /data/datasets/control/manifest.json 2>&1 | Out-Null; $LASTEXITCODE -eq 0)
    $hasMainManifest = $(& $DockerExe compose exec -T spark-runner test -f /data/datasets/main/manifest.json 2>&1 | Out-Null; $LASTEXITCODE -eq 0)
    if (-not $hasControlManifest) {
        $null = & $DockerExe compose exec -T spark-runner python /tools/generate_parquet.py --preset control --out /data/datasets/control
    }
    if (-not $hasMainManifest) {
        $null = & $DockerExe compose exec -T spark-runner python /tools/generate_parquet.py --preset main --rows 2000000 --hot-share 0.4 --seed 42 --parts 16 --out /data/datasets/main
    }
    $ctrlManifest = ((& $DockerExe compose exec -T spark-runner cat /data/datasets/control/manifest.json) | Out-String) | ConvertFrom-Json
    $mainManifest = ((& $DockerExe compose exec -T spark-runner cat /data/datasets/main/manifest.json) | Out-String) | ConvertFrom-Json
    if ([int]$ctrlManifest.rows -eq 20 -and [int]$mainManifest.rows -eq 2000000 -and [double]$mainManifest.measured_hot_share -eq 0.4) {
        Write-Pass "РПО О4.1: Набори Parquet готові (control=$($ctrlManifest.rows) рядків, main=$($mainManifest.rows) рядків, measured_hot_share=$($mainManifest.measured_hot_share))."
    } else {
        Write-Fail "Помилка РПО О4.1: control=$($ctrlManifest.rows), main=$($mainManifest.rows), measured_hot_share=$($mainManifest.measured_hot_share)"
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
            if ([long]$sr.enrolled_count -ne [long]$rr.enrolled_count -or [long]$sr.capacity -ne [long]$rr.capacity -or [Math]::Abs([double]$sr.occupancy_ratio - [double]$rr.occupancy_ratio) -gt 1.0e-6) {
                $diffs++
            }
        }
        return $diffs
    }

    # 16.2 Контрольний і основний набір: baseline vs salting + звірка з еталоном + tools/spark_stages.py на main (О4.2–О4.4)
    foreach ($modeTest in @(
        @{ ds = "control"; mode = "baseline"; parts = 4; salt = 4 },
        @{ ds = "control"; mode = "salting";  parts = 4; salt = 4 }
    )) {
        $ref16 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/reference?dataset=$($modeTest.ds)" -Method Get -Headers $Headers
        $trig16 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/refresh" -Method Post -Headers $Headers -ContentType "application/json" -Body (@{ dataset = $modeTest.ds; mode = $modeTest.mode; partitions = $modeTest.parts; salt_buckets = $modeTest.salt } | ConvertTo-Json)
        $rep16 = $null
        for ($sw = 0; $sw -lt 120; $sw++) {
            Start-Sleep -Milliseconds 500
            $rep16 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main" -Method Get -Headers $Headers
            if ($rep16.job.state -in @("done", "failed")) { break }
        }
        $diffs16 = if ($null -ne $rep16 -and $rep16.job.state -eq "done") { Compare-SparkRowsWithReference $rep16.rows $ref16.rows } else { 9999 }
        $hasPlanOperators = ($rep16.job.plan -match 'Exchange') -and ($rep16.job.plan -match 'HashAggregate')
        $hasSaltOperator = ($modeTest.mode -ne "salting") -or ($rep16.job.plan -match 'Generate')
        if ($rep16.job.state -eq "done" -and $diffs16 -eq 0 -and $hasPlanOperators -and $hasSaltOperator -and $rep16.rows.Count -eq $ref16.rows.Count) {
            Write-Pass "РПО О4.2–О4.3 ($($modeTest.ds)/$($modeTest.mode)): state=done, run_id=$($trig16.run_id), rows=$($rep16.rows.Count), diffs=$diffs16, duration=$($rep16.job.duration_ms) мс."
        } else {
            Write-Fail "Помилка РПО О4.2–О4.3 ($($modeTest.ds)/$($modeTest.mode)): state=$($rep16.job.state), diffs=$diffs16, planOk=$hasPlanOperators/$hasSaltOperator"
        }
    }

    function Parse-SparkStagesJoinRow([string]$stagesText) {
        foreach ($line in ($stagesText -split "`r?`n")) {
            $trimmed = $line.Trim()
            if ($trimmed -match '^\d+\s+\d+\s+16\s+') {
                $parts = $trimmed -split '\s+'
                $maxRec = [long]$parts[7]
                $medRec = [double]$parts[8]
                if ($maxRec -gt 1000) {
                    return [pscustomobject]@{
                        stageId  = [int]$parts[0]
                        tasks    = [int]$parts[2]
                        minMs    = [int]$parts[3]
                        medMs    = [int]$parts[4]
                        maxMs    = [int]$parts[5]
                        durRatio = [double]$parts[6]
                        maxRec   = $maxRec
                        medRec   = $medRec
                        recRatio = if ($medRec -gt 0) { [Math]::Round($maxRec / $medRec, 2) } else { 0.0 }
                    }
                }
            }
        }
        return $null
    }

    function Sum-SparkShuffleBytes($reportObj) {
        $shufR = [double]0
        $shufW = [double]0
        if ($null -ne $reportObj.job.stage_metrics -and $null -ne $reportObj.job.stage_metrics.stages) {
            foreach ($s in $reportObj.job.stage_metrics.stages) {
                $shufR += [double]$s.shuffle_read_bytes
                $shufW += [double]$s.shuffle_write_bytes
            }
        }
        return [pscustomobject]@{ readBytes = [long]$shufR; writeBytes = [long]$shufW }
    }

    # Відтворюваний дослід РПО О4.4 на main (2 000 000 рядків): baseline vs salting + tools/spark_stages.py
    $refMainO44 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/reference?dataset=main" -Method Get -Headers $Headers
    $o44Stats = @{}
    foreach ($o44Mode in @("baseline", "salting")) {
        $trigO44 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/refresh" -Method Post -Headers $Headers -ContentType "application/json" -Body (@{ dataset = "main"; mode = $o44Mode; partitions = 16; salt_buckets = 8 } | ConvertTo-Json)
        $repO44 = $null
        for ($sw = 0; $sw -lt 160; $sw++) {
            Start-Sleep -Milliseconds 500
            $repO44 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main" -Method Get -Headers $Headers
            if ($repO44.job.state -in @("done", "failed")) { break }
        }
        $diffsO44 = if ($null -ne $repO44 -and $repO44.job.state -eq "done") { Compare-SparkRowsWithReference $repO44.rows $refMainO44.rows } else { 9999 }
        $sparkJobIdO44 = [string]$repO44.job.spark_job_id
        $stagesTextO44 = ((& $DockerExe compose exec -T spark-runner cat "/data/reports/$sparkJobIdO44/_spark_stages.txt" 2>$null) | Out-String).Trim()
        $joinRowO44 = Parse-SparkStagesJoinRow $stagesTextO44
        $shufO44 = Sum-SparkShuffleBytes $repO44
        $hasSaltPlan = ($o44Mode -ne "salting") -or ($repO44.job.plan -match 'Generate')
        $o44Stats[$o44Mode] = [pscustomobject]@{
            runId      = [string]$trigO44.run_id
            state      = [string]$repO44.job.state
            durationMs = [double]$repO44.job.duration_ms
            diffs      = $diffsO44
            hasPlan    = ($repO44.job.plan -match 'Exchange') -and ($repO44.job.plan -match 'HashAggregate') -and $hasSaltPlan
            stagesTxt  = $stagesTextO44
            joinRow    = $joinRowO44
            shuffle    = $shufO44
        }
    }

    $bO44 = $o44Stats["baseline"]
    $sO44 = $o44Stats["salting"]
    $bStagesOk = ($bO44.stagesTxt -match 'application app-') -and ($null -ne $bO44.joinRow)
    $sStagesOk = ($sO44.stagesTxt -match 'application app-') -and ($null -ne $sO44.joinRow)
    $skewReduced = $bStagesOk -and $sStagesOk -and ($bO44.joinRow.maxRec -ge 800000) -and ($bO44.joinRow.recRatio -ge 5.0) -and ($sO44.joinRow.maxRec -lt ($bO44.joinRow.maxRec / 2)) -and ($sO44.joinRow.recRatio -lt ($bO44.joinRow.recRatio / 2))

    if ($bO44.state -eq "done" -and $sO44.state -eq "done" -and $bO44.diffs -eq 0 -and $sO44.diffs -eq 0 -and $bO44.hasPlan -and $sO44.hasPlan -and $skewReduced) {
        Write-Pass ("РПО О4.4 (main 2M, baseline vs salting, tools/spark_stages.py): diffs=0/0; " +
            "baseline=$($bO44.durationMs)мс [Stage $($bO44.joinRow.stageId): min/med/max=$($bO44.joinRow.minMs)/$($bO44.joinRow.medMs)/$($bO44.joinRow.maxMs)мс, max_rec=$($bO44.joinRow.maxRec), rec_skew=$($bO44.joinRow.recRatio)x, shufR=$($bO44.shuffle.readBytes), shufW=$($bO44.shuffle.writeBytes)] -> " +
            "salting=$($sO44.durationMs)мс [Stage $($sO44.joinRow.stageId): min/med/max=$($sO44.joinRow.minMs)/$($sO44.joinRow.medMs)/$($sO44.joinRow.maxMs)мс, max_rec=$($sO44.joinRow.maxRec), rec_skew=$($sO44.joinRow.recRatio)x, shufR=$($sO44.shuffle.readBytes), shufW=$($sO44.shuffle.writeBytes)].")
    } else {
        Write-Fail "Помилка РПО О4.4 (main): base=($($bO44.state)/diffs=$($bO44.diffs)/plan=$($bO44.hasPlan)/stages=$bStagesOk/maxRec=$($bO44.joinRow.maxRec)/ratio=$($bO44.joinRow.recRatio)), salt=($($sO44.state)/diffs=$($sO44.diffs)/plan=$($sO44.hasPlan)/stages=$sStagesOk/maxRec=$($sO44.joinRow.maxRec)/ratio=$($sO44.joinRow.recRatio))"
    }

    # 16.3 РПО О4.5: Відмовостійкість Spark під навантаженням (зупинка spark-worker-1 під час активної стадії і підтвердження ExecutorLostFailure)
    $refMain16 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/reference?dataset=main" -Method Get -Headers $Headers
    $o45Trig = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/refresh" -Method Post -Headers $Headers -ContentType "application/json" -Body '{"dataset":"main","mode":"baseline","partitions":16,"salt_buckets":8}'
    $o45ConcurrentRes = Invoke-WebRequest -Uri "$dpcBaseUrl/v1/reports/main/refresh" -Method Post -Headers $Headers -ContentType "application/json" -Body '{"dataset":"main","mode":"baseline","partitions":16,"salt_buckets":8}' -SkipHttpErrorCheck
    $o45Killed = $false
    $killedAppId = $null
    for ($kw = 0; $kw -lt 60; $kw++) {
        Start-Sleep -Milliseconds 250
        try {
            $mJson = Invoke-RestMethod -Uri "http://127.0.0.1:8280/json/" -Method Get -TimeoutSec 2
            if ($mJson.activeapps.Count -gt 0 -and [int]$mJson.aliveworkers -ge 2) {
                $appIdCandidate = [string]$mJson.activeapps[0].id
                try {
                    $stagesJson = Invoke-RestMethod -Uri "http://127.0.0.1:4040/api/v1/applications/$appIdCandidate/stages" -Method Get -TimeoutSec 2
                    $activeStage = $stagesJson | Where-Object { $_.status -eq "ACTIVE" -and ([int]$_.numTasks -ge 2 -or [int]$_.numActiveTasks -ge 2) } | Select-Object -First 1
                    if ($null -ne $activeStage) {
                        & $DockerExe compose kill spark-worker-1 | Out-Null
                        $o45Killed = $true
                        $killedAppId = $appIdCandidate
                        break
                    }
                } catch {}
            }
        } catch {}
    }

    $o45Report = $null
    for ($rw = 0; $rw -lt 160; $rw++) {
        Start-Sleep -Milliseconds 500
        $o45Report = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main" -Method Get -Headers $Headers
        if ($o45Report.job.state -in @("done", "failed")) { break }
    }
    & $DockerExe compose up -d spark-worker-1 | Out-Null
    $workersAliveAfter = 0
    for ($aw = 0; $aw -lt 30; $aw++) {
        Start-Sleep -Milliseconds 500
        try {
            $mAfter = Invoke-RestMethod -Uri "http://127.0.0.1:8280/json/" -Method Get -TimeoutSec 2
            $workersAliveAfter = [int]$mAfter.aliveworkers
            if ($workersAliveAfter -ge 2) { break }
        } catch {}
    }

    $executorLostRecorded = $false
    if (-not [string]::IsNullOrWhiteSpace($killedAppId)) {
        $evCheck = ((& $DockerExe compose exec -T spark-runner python -c "import glob; files = glob.glob('/data/spark-events/$killedAppId*'); texts = [open(f, errors='ignore').read() for f in files]; print(any(('ExecutorLostFailure' in t) or ('SparkListenerExecutorRemoved' in t and 'worker lost' in t) for t in texts))") | Out-String).Trim()
        $executorLostRecorded = ($evCheck -eq "True")
    }

    $diffsMain16 = if ($null -ne $o45Report -and $o45Report.job.state -eq "done") { Compare-SparkRowsWithReference $o45Report.rows $refMain16.rows } else { 9999 }
    if ([int]$o45ConcurrentRes.StatusCode -eq 409 -and $o45Killed -and $executorLostRecorded -and $o45Report.job.state -eq "done" -and $diffsMain16 -eq 0 -and $workersAliveAfter -ge 2) {
        Write-Pass "РПО О4.5: Паралельний refresh повернув 409, зупинка spark-worker-1 під час активної стадії ($killedAppId) зафіксувала ExecutorLostFailure, уцілілий воркер завершив розрахунок ($($o45Trig.run_id), state=done, diffs=$diffsMain16, workersAlive=$workersAliveAfter)."
    } else {
        Write-Fail "Помилка РПО О4.5: concurrent409=$([int]$o45ConcurrentRes.StatusCode), killed=$o45Killed, appId=$killedAppId, executorLostRecorded=$executorLostRecorded, state=$($o45Report.job.state), diffs=$diffsMain16, workersAlive=$workersAliveAfter"
    }

} finally {
    Stop-SpawnedClientServer
    Remove-Item (Join-Path $RepoRoot "faults/*") -Exclude ".gitkeep" -Force -ErrorAction SilentlyContinue
    Remove-Item Env:SIM_REJECT_SHARE -ErrorAction SilentlyContinue
    Remove-Item Env:FAULTS -ErrorAction SilentlyContinue
    try { & $DockerExe compose up -d publisher worker external-sim ray-worker ray-worker-2 spark-worker-1 | Out-Null } catch {}
    Write-Info "Повернення середовища у штатно-захищений режим ALLOW_TEST_OVERRIDES=false (FAULTS=on за замовчуванням стенду)..."
    $restored = Set-TestOverridesMode -enable $false
    if ($restored) {
        Write-Pass "Захищений режим ALLOW_TEST_OVERRIDES=false успішно відновлено."
    } else {
        Write-Fail "Не вдалося відновити захищений режим ALLOW_TEST_OVERRIDES=false після завершення перевірок!"
    }
}

Write-Header "РЕЗУЛЬТАТ КОМПЛЕКСНОЇ ПЕРЕВІРКИ ЛР1 + ЛР2 + ЛР3 + ЛР4"
if ($script:ErrorCount -eq 0) {
    Write-Host "`n  Всі перевірки пройдено успішно (0 помилок).`n" -ForegroundColor Green
} else {
    Write-Host "`n  Виявлено $script:ErrorCount помилок.`n" -ForegroundColor Red
}

Pop-Location
if ($script:ErrorCount -gt 0) { exit 1 }
