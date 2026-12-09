function Invoke-PreflightChecks($Ctx) {
    $dockerExe = $Ctx.DockerExe
    $baseUrl = $Ctx.BaseUrl
    $headers = $Ctx.Headers
    $token = $Ctx.Token
    $repoRoot = $Ctx.RepoRoot

    $dockerInfo = (& $dockerExe info 2>&1) -join "`n"
    if ($LASTEXITCODE -ne 0) {
        Write-Fail $Ctx "Docker daemon не запущений! Запустіть Docker Desktop та перезапустіть скрипт.`nПомилка: $dockerInfo"
        return $false
    }

    Write-Info "Підготовка бази даних та залежностей для xUnit-тестів..."
    & $dockerExe compose up -d postgres broker broker-init external-sim spark-master spark-worker-1 spark-worker-2 spark-runner etcd coordinator-a coordinator-b 2>&1 | Out-Null
    for ($waitPg = 0; $waitPg -lt 45; $waitPg++) {
        Start-Sleep -Milliseconds 500
        try {
            $null = & $dockerExe compose exec -T postgres pg_isready -U dpc_user -d dpc_c10 2>&1
            $pgOk = ($LASTEXITCODE -eq 0)
            $simOk = $false
            $sprkOk = $false
            try { $simOk = ((Invoke-RestMethod -Uri "http://127.0.0.1:8090/health" -TimeoutSec 2).status -eq "ok") } catch {}
            try { $sprkOk = ((Invoke-RestMethod -Uri "http://127.0.0.1:8095/health" -TimeoutSec 2).status -eq "ok") } catch {}
            if ($pgOk -and $simOk -and $sprkOk) { break }
        } catch { }
    }

    Write-Header "0. Контракт OpenAPI 3.1 (Spectral), xUnit-тести (dotnet test), JS-тести (node --test) та міграції БД"

    if (Get-Command "npx" -ErrorAction SilentlyContinue) {
        $lintOut = (& npx --yes @stoplight/spectral-cli lint openapi.yaml --fail-severity=warn 2>&1) -join "`n"
        if ($LASTEXITCODE -eq 0) {
            Write-Pass "Лінтер Spectral: 0 помилок і 0 попереджень у openapi.yaml"
        } else {
            Write-Fail $Ctx "Помилки лінтування OpenAPI:`n$lintOut"
        }
    } else {
        Write-Fail $Ctx "CLI 'npx' не знайдено в PATH. Потрібен Node.js 18+ для перевірки Spectral."
    }

    if (Get-Command "node" -ErrorAction SilentlyContinue) {
        $jsTestOut = (& node --test tests/client/notifications.test.mjs 2>&1) -join "`n"
        if ($LASTEXITCODE -eq 0) {
            Write-Pass "Модульні тести клієнтського рушія сповіщень (node --test tests/client/notifications.test.mjs): УСІ ПРОЙДЕНО"
        } else {
            Write-Fail $Ctx "Помилка JS-тестів клієнта:`n$jsTestOut"
        }
    } else {
        Write-Fail $Ctx "CLI 'node' не знайдено в PATH для запуску tests/client/notifications.test.mjs."
    }

    if (-not (Get-Command "dotnet" -ErrorAction SilentlyContinue)) {
        Write-Fail $Ctx "CLI 'dotnet' не знайдено в PATH. Потрібен .NET 8 SDK."
        return $false
    }

    $trxFile = Join-Path $repoRoot "tests/EnrollmentService.Tests/TestResults/verify_test_results.trx"
    if (Test-Path $trxFile) { Remove-Item $trxFile -Force -ErrorAction SilentlyContinue }

    $testOut = (& dotnet test tests/EnrollmentService.Tests/EnrollmentService.Tests.csproj -c Release --logger "trx;LogFileName=verify_test_results.trx" 2>&1) -join "`n"
    $testExit = $LASTEXITCODE

    $passed = 0; $failed = 0; $skipped = 0; $total = 0
    if (Test-Path $trxFile) {
        try {
            [xml]$trx = Get-Content $trxFile
            $counters = $trx.TestRun.ResultSummary.Counters
            $passed = [int]$counters.passed
            $failed = [int]$counters.failed
            $total = [int]$counters.total
            $executed = [int]$counters.executed
            $nonPassed = ($trx.TestRun.Results.UnitTestResult | Where-Object { $_.outcome -eq "NotExecuted" -or $_.outcome -eq "Ignored" -or $_.outcome -eq "Inconclusive" })
            if ($null -ne $nonPassed) { $skipped = @($nonPassed).Count }
            elseif ($total -gt $executed) { $skipped = $total - $executed }
        } catch { }
    }
    if ($total -eq 0) {
        if ($testOut -match '(?i)(?:пройдено|Passed)\s*[:=]\s*(\d+)') { $passed = [int]$Matches[1] }
        if ($testOut -match '(?i)(?:не пройдено|Failed)\s*[:=]\s*(\d+)') { $failed = [int]$Matches[1] }
        if ($testOut -match '(?i)(?:пропущено|Skipped)\s*[:=]\s*(\d+)') { $skipped = [int]$Matches[1] }
        if ($testOut -match '(?i)(?:всього|Total)\s*[:=]\s*(\d+)') { $total = [int]$Matches[1] }
    }

    if ($testExit -eq 0 -and $failed -eq 0 -and $skipped -eq 0 -and $passed -ge 250 -and $total -ge 250) {
        Write-Pass "Модульні, інтеграційні та E2E-тести xUnit: УСІ ПРОЙДЕНО (Passed=$passed, Failed=$failed, Skipped=$skipped, Total=$total)"
    } else {
        Write-Fail $Ctx "Помилка тестування xUnit (Passed=$passed, Failed=$failed, Skipped=$skipped, Total=$total):`n$testOut"
    }

    Write-Header "1. Розгортання та перевірка контейнерів Docker Compose"
    & $dockerExe compose up -d --build | Out-Null
    & $dockerExe compose restart nginx | Out-Null

    $isReady = $false
    for ($i = 0; $i -lt 45; $i++) {
        Start-Sleep -Milliseconds 500
        try {
            $health = Invoke-RestMethod -Uri "$baseUrl/health" -Method Get -TimeoutSec 2
            if ($health.status -eq "ok") { $isReady = $true; break }
        } catch { }
    }

    if ($isReady) {
        Write-Pass "Балансувальник Nginx та бекенд успішно відповідають на GET /health (status=ok)"
    } else {
        Write-Fail $Ctx "Сервіс не вийшов у стан готовності за 22 секунди."
        return $false
    }

    Write-Header "2. Безпека API у робочому режимі: Bearer (401), ігнорування X-User-Id, заборона полів у тілі (422), CORS (О3.3)"

    $healthBRes = Invoke-WebRequest -Uri "$baseUrl/health-app-b" -Method Get -TimeoutSec 2 -SkipHttpErrorCheck
    $healthBJson = (Get-ResponseText $healthBRes) | ConvertFrom-Json
    if ([int]$healthBRes.StatusCode -eq 200 -and $healthBJson.status -eq "ok" -and $healthBJson.instance_id -eq "app-b") {
        Write-Pass "Прямий маршрут /health-app-b успішно повертає стан вузла app-b (instance_id=app-b)"
    } else {
        Write-Fail $Ctx "Помилка перевірки /health-app-b: Status=$([int]$healthBRes.StatusCode), Instance=$($healthBJson.instance_id)"
    }

    $corsOptHeaders = @{
        "Origin"                         = "http://localhost:3000"
        "Access-Control-Request-Method"  = "POST"
        "Access-Control-Request-Headers" = "content-type,authorization,idempotency-key"
    }
    $corsOptRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Options -Headers $corsOptHeaders -SkipHttpErrorCheck
    $corsOptReqId = [string]($corsOptRes.Headers["X-Request-ID"] | Select-Object -First 1)
    $corsOptAllowOrigin = [string]($corsOptRes.Headers["Access-Control-Allow-Origin"] | Select-Object -First 1)
    $corsLogs = (& $dockerExe compose logs app-a app-b --tail 50 2>&1)
    $hasCorsLog = $corsLogs | Where-Object { $_ -match '"event"\s*:\s*"http_request"' -and $_ -match '"method"\s*:\s*"OPTIONS"' -and $_ -match [regex]::Escape($corsOptReqId) }

    if ([int]$corsOptRes.StatusCode -eq 204 -and $corsOptAllowOrigin -eq "http://localhost:3000" -and !([string]::IsNullOrWhiteSpace($corsOptReqId)) -and $hasCorsLog) {
        Write-Pass "О1.6 / О3.3 (Web): CORS preflight (OPTIONS) містить X-Request-ID ($corsOptReqId), Access-Control-Allow-Origin=http://localhost:3000"
    } else {
        Write-Fail $Ctx "Помилка перевірки CORS preflight: Status=$([int]$corsOptRes.StatusCode), X-Request-ID=$corsOptReqId, AllowOrigin=$corsOptAllowOrigin"
    }

    $evilCorsRes = Invoke-WebRequest -Uri "$baseUrl/v1/disciplines" -Method Get -Headers @{ "Origin" = "http://evil.example" } -SkipHttpErrorCheck
    $evilAllowOrigin = [string]($evilCorsRes.Headers["Access-Control-Allow-Origin"] | Select-Object -First 1)
    if ([string]::IsNullOrEmpty($evilAllowOrigin)) {
        Write-Pass "Web О3.3: Сторонній Origin http://evil.example не отримує Access-Control-Allow-Origin"
    } else {
        Write-Fail $Ctx "Помилка CORS захисту: для http://evil.example повернуто Allow-Origin='$evilAllowOrigin'"
    }

    $unauthRes = Invoke-WebRequest -Uri "$baseUrl/v1/group-seats" -Method Get -SkipHttpErrorCheck
    $unauthCt = [string]($unauthRes.Headers["Content-Type"] | Select-Object -First 1)
    if ([int]$unauthRes.StatusCode -eq 401 -and $unauthCt -match "application/problem\+json") {
        Write-Pass "Запит GET /v1/group-seats без Bearer-токена відхилено з HTTP 401 Unauthorized"
    } else {
        Write-Fail $Ctx "Очікувався HTTP 401 problem+json, отримано: $([int]$unauthRes.StatusCode)"
    }

    $tokStudent1 = Get-WebToken $Ctx "student-1"
    $unauthGroupClose = Invoke-WebRequest -Uri "$baseUrl/v1/groups/DISC-WEB-01/close" -Method Post -SkipHttpErrorCheck
    $invalidAuthGroupClose = Invoke-WebRequest -Uri "$baseUrl/v1/groups/DISC-WEB-01/close" -Method Post -Headers @{ "Authorization" = "Bearer invalid-token-12345" } -SkipHttpErrorCheck
    $dpcTokenGroupClose = Invoke-WebRequest -Uri "$baseUrl/v1/groups/DISC-WEB-01/close" -Method Post -Headers @{ "Authorization" = "Bearer $token" } -SkipHttpErrorCheck
    $userRoleGroupClose = Invoke-WebRequest -Uri "$baseUrl/v1/groups/DISC-WEB-01/close" -Method Post -Headers @{ "Authorization" = "Bearer $tokStudent1" } -SkipHttpErrorCheck
    if ([int]$unauthGroupClose.StatusCode -eq 401 -and [int]$invalidAuthGroupClose.StatusCode -eq 401 -and [int]$dpcTokenGroupClose.StatusCode -eq 401 -and [int]$userRoleGroupClose.StatusCode -eq 403) {
        Write-Pass "Маршрут POST /v1/groups/{id}/close надійно захищено (анон/недійсний/DPC: 401, роль student 'user': 403)"
    } else {
        Write-Fail $Ctx "Помилка автентифікації POST /v1/groups/{id}/close"
    }

    $unauthMetrics = Invoke-WebRequest -Uri "$baseUrl/metrics" -Method Get -SkipHttpErrorCheck
    $unauthMetricsJson = if ([int]$unauthMetrics.StatusCode -eq 200) { (Get-ResponseText $unauthMetrics) | ConvertFrom-Json } else { $null }
    if ([int]$unauthMetrics.StatusCode -eq 200 -and $null -ne $unauthMetricsJson -and $null -ne $unauthMetricsJson.queue_length -and $null -ne $unauthMetricsJson.in_flight -and $null -ne $unauthMetricsJson.rejected) {
        Write-Pass "РПО О1.5: Публічний службовий маршрут GET /metrics доступний без Bearer (200 OK)"
    } else {
        Write-Fail $Ctx "Помилка перевірки публічного GET /metrics: status=$([int]$unauthMetrics.StatusCode)"
    }

    $noUserPost = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "X-User-Id" = "student-1" } -Body '{"group_id":"DISC-WEB-01"}' -SkipHttpErrorCheck
    $noUserGet  = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Get -Headers @{ "X-User-Id" = "student-1" } -SkipHttpErrorCheck
    if ([int]$noUserPost.StatusCode -eq 401 -and [int]$noUserGet.StatusCode -eq 401) {
        Write-Pass "Web О3.1: Запити без дійсного Bearer-токена (навіть з X-User-Id) відхилено з HTTP 401"
    } else {
        Write-Fail $Ctx "Помилка перевірки обов'язковості Web Bearer-токена"
    }

    $ownerInBodyRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokStudent1"; "Idempotency-Key" = "owner-test-idem" } -Body '{"group_id":"DISC-WEB-01","student_id":"student-2"}' -SkipHttpErrorCheck
    $ownerInBodyJson = (Get-ResponseText $ownerInBodyRes) | ConvertFrom-Json
    if ([int]$ownerInBodyRes.StatusCode -eq 422 -and $ownerInBodyJson.error_code -eq "owner_in_body_forbidden") {
        Write-Pass "Спробу передати власника student_id у тілі POST /v1/enrollments відхилено з HTTP 422"
    } else {
        Write-Fail $Ctx "Помилка перевірки заборони student_id у тілі: status=$([int]$ownerInBodyRes.StatusCode)"
    }

    $resetProdRes = Invoke-WebRequest -Uri "$baseUrl/v1/admin/reset" -Method Post -Headers $headers -SkipHttpErrorCheck
    if ([int]$resetProdRes.StatusCode -eq 403) {
        Write-Pass "У робочому режимі (ALLOW_TEST_OVERRIDES=false) маршрут /v1/admin/reset заблоковано (403 Forbidden)"
    } else {
        Write-Fail $Ctx "Очікувався 403 для /v1/admin/reset, отримано: $([int]$resetProdRes.StatusCode)"
    }

    $unknownGroupRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollment-requests" -Method Post -Headers $headers -Body (@{ student_id = "student-1"; group_id = "NON-EXISTENT-GROUP" } | ConvertTo-Json) -SkipHttpErrorCheck
    $unknownStudentRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollment-requests" -Method Post -Headers $headers -Body (@{ student_id = "non-existent-student"; group_id = "DISC-DPC-01" } | ConvertTo-Json) -SkipHttpErrorCheck
    if ([int]$unknownGroupRes.StatusCode -eq 404 -and [int]$unknownStudentRes.StatusCode -eq 404) {
        Write-Pass "Невідомі група та студент негайно відхиляються на прийомі з HTTP 404 Not Found"
    } else {
        Write-Fail $Ctx "Очікувались 404 для невідомої групи/студента: grp=$([int]$unknownGroupRes.StatusCode), std=$([int]$unknownStudentRes.StatusCode)"
    }

    $testTraceId = "4bf92f3577b34da6a3ce929d0e0e4736"
    $traceRes = Invoke-WebRequest -Uri "$baseUrl/health" -Method Get -Headers @{ "traceparent" = "00-$testTraceId-00f067aa0ba902b7-01" } -SkipHttpErrorCheck
    $retTraceId = [string]($traceRes.Headers["X-Trace-Id"] | Select-Object -First 1)
    $retReqId   = [string]($traceRes.Headers["X-Request-ID"] | Select-Object -First 1)
    $appLogs = (& $dockerExe compose logs app-a app-b --tail 100 2>&1)
    $hasLogEntry = $appLogs | Where-Object { $_ -match '"event"\s*:\s*"http_request"' -and $_ -match $testTraceId }
    if ($retTraceId -eq $testTraceId -and !([string]::IsNullOrWhiteSpace($retReqId)) -and $hasLogEntry) {
        Write-Pass "Д1.4 (Web): Валідний traceparent -> X-Trace-Id ($retTraceId), X-Request-ID, JSON-лог http_request"
    } else {
        Write-Fail $Ctx "Помилка перевірки W3C traceparent / структурованого логу"
    }

    $invalidGuidReq = Invoke-WebRequest -Uri "$baseUrl/v1/enrollment-requests/not-a-valid-guid" -Method Get -Headers $headers -SkipHttpErrorCheck
    $invalidGuidJson = (Get-ResponseText $invalidGuidReq) | ConvertFrom-Json
    $unknownRouteRes = Invoke-WebRequest -Uri "$baseUrl/v1/non-existent-path-for-testing-404" -Method Get -Headers $headers -SkipHttpErrorCheck
    $unknownRouteJson = (Get-ResponseText $unknownRouteRes) | ConvertFrom-Json
    $unsupportedMethodRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollment-requests" -Method Patch -Headers $headers -SkipHttpErrorCheck
    $unsupportedMethodJson = (Get-ResponseText $unsupportedMethodRes) | ConvertFrom-Json
    if ([int]$invalidGuidReq.StatusCode -eq 400 -and $invalidGuidJson.error_code -eq "invalid_request_id_format" -and
        [int]$unknownRouteRes.StatusCode -eq 404 -and $unknownRouteJson.error_code -eq "route_not_found" -and
        [int]$unsupportedMethodRes.StatusCode -eq 405 -and $unsupportedMethodJson.error_code -eq "method_not_allowed") {
        Write-Pass "О1.3 / О1.4: RFC 9457 Problem Details (400 invalid_request_id_format, 404 route_not_found, 405 method_not_allowed)"
    } else {
        Write-Fail $Ctx "Помилка перевірки Problem Details (400/404/405)"
    }

    return $true
}
