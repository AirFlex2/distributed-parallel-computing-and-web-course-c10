function Invoke-DpcLab1Checks($Ctx) {
    $baseUrl = $Ctx.BaseUrl
    $headers = $Ctx.Headers
    $httpClient = $Ctx.HttpClient
    $dockerExe = $Ctx.DockerExe
    $token = $Ctx.Token

    # 3. РПО О1.1 та §3.12: Обробка заявок, state/status, відомість деканату, ідемпотентність
    Write-Header "3. ПУНКТ О1.1 (РПО) та С10 §3.12: Обробка заявок, state/status, відомість деканату за request_id, ліміти"
    $fixedId = [guid]::NewGuid().ToString()
    $bodyReq1 = @{ request_id = $fixedId; student_id = "student-1"; group_id = "DISC-DPC-01" } | ConvertTo-Json
    $postRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollment-requests" -Method Post -Headers $headers -Body $bodyReq1 -SkipHttpErrorCheck
    if ([int]$postRes.StatusCode -eq 202) {
        Write-Pass "Запит РПО прийнято: отримано HTTP 202 Accepted"
    } else {
        Write-Fail $Ctx "Очікувався HTTP 202, отримано $([int]$postRes.StatusCode)"
    }

    $acceptedData = (Get-ResponseText $postRes) | ConvertFrom-Json
    $reqId = $acceptedData.id
    $finalStatus = ""
    $statusRes = $null
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Milliseconds 150
        $statusRes = Invoke-RestMethod -Uri "$baseUrl/v1/enrollment-requests/$reqId" -Method Get -Headers $headers
        $finalStatus = $statusRes.state
        if ($finalStatus -in @("done", "rejected", "failed")) { break }
    }

    if ($finalStatus -eq "done" -and $statusRes.status -eq "done" -and $statusRes.recorded_in_roster -eq $true) {
        Write-Pass "Заявка $reqId перейшла у state/status='done' і зафіксована у відомості деканату (QueueWait=$($statusRes.queue_wait_ms) мс)"
    } else {
        Write-Fail $Ctx "Помилка переходу в кінцевий стан: state=$($statusRes.state), status=$($statusRes.status), recorded=$($statusRes.recorded_in_roster)"
    }

    $conflictRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollment-requests" -Method Post -Headers $headers -Body (@{ request_id = $fixedId; student_id = "student-2"; group_id = "DISC-WEB-01" } | ConvertTo-Json) -SkipHttpErrorCheck
    if ([int]$conflictRes.StatusCode -eq 409) {
        Write-Pass "Ідемпотентний конфлікт за фіксованим requestId виявлено: HTTP 409 Conflict"
    } else {
        Write-Fail $Ctx "Очікувався HTTP 409, отримано $([int]$conflictRes.StatusCode)"
    }

    $globalIk = "ik-global-" + [guid]::NewGuid().ToString("N")
    $ikHeaders1 = @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $token"; "Idempotency-Key" = $globalIk }
    $ikPost1 = Invoke-WebRequest -Uri "$baseUrl/v1/enrollment-requests" -Method Post -Headers $ikHeaders1 -Body (@{ student_id = "student-2"; group_id = "DISC-DPC-01" } | ConvertTo-Json) -SkipHttpErrorCheck
    $ikPost2 = Invoke-WebRequest -Uri "$baseUrl/v1/enrollment-requests" -Method Post -Headers $ikHeaders1 -Body (@{ student_id = "student-3"; group_id = "DISC-DPC-01" } | ConvertTo-Json) -SkipHttpErrorCheck
    $ikConflictJson = (Get-ResponseText $ikPost2) | ConvertFrom-Json
    if ([int]$ikPost1.StatusCode -eq 202 -and [int]$ikPost2.StatusCode -eq 409 -and $ikConflictJson.error_code -eq "idempotency_conflict") {
        Write-Pass "Глобальний індекс Idempotency-Key захищає від використання одного ключа різними студентами (409)"
    } else {
        Write-Fail $Ctx "Помилка перевірки глобального Idempotency-Key: post1=$([int]$ikPost1.StatusCode), post2=$([int]$ikPost2.StatusCode)"
    }

    # 4. РПО О1.2: Обмежена черга QUEUE_CAPACITY=100, 429 Backpressure та замір /health
    Write-Header "4. ПУНКТ О1.2 (РПО): Обмежена черга QUEUE_CAPACITY=100, перевантаження 429 та p95 /health під навантаженням"
    $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers

    $concurrentClients = 50
    $loadDurationSec = 8
    $loadJob = 1..$concurrentClients | ForEach-Object -Parallel {
        $cIndex = $_
        $clientHttp = [System.Net.Http.HttpClient]::new()
        $clientHttp.DefaultRequestHeaders.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new("Bearer", $using:token)
        $studentId = "student-safe-$("{0:D2}" -f (($cIndex % 20) + 1))"
        $bodyJson = "{`"student_id`":`"$studentId`",`"group_id`":`"DISC-DPC-01`"}"
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $acc = 0; $thr = 0; $ret = 0
        while ($sw.Elapsed.TotalSeconds -lt $using:loadDurationSec) {
            try {
                $content = [System.Net.Http.StringContent]::new($bodyJson, [System.Text.Encoding]::UTF8, "application/json")
                $resp = $clientHttp.PostAsync("$using:baseUrl/v1/enrollment-requests", $content).GetAwaiter().GetResult()
                $code = [int]$resp.StatusCode
                if ($code -eq 202) { $acc++ }
                elseif ($code -eq 429) {
                    $thr++
                    if ($resp.Headers.Contains("Retry-After")) { $ret++ }
                }
            } catch { }
            [System.Threading.Thread]::Sleep(30)
        }
        [PSCustomObject]@{ Accepted = $acc; Throttled = $thr; HasRetryAfter = $ret }
    } -ThrottleLimit $concurrentClients -AsJob

    $healthLatencies = [System.Collections.Generic.List[double]]::new()
    $healthAppALatencies = [System.Collections.Generic.List[double]]::new()
    $healthSw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($healthLatencies.Count -lt 150 -and $healthSw.Elapsed.TotalSeconds -lt ($loadDurationSec + 2)) {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        try {
            $hResp = $httpClient.GetAsync("$baseUrl/health").GetAwaiter().GetResult()
            $sw.Stop()
            if ($hResp.IsSuccessStatusCode) { $healthLatencies.Add($sw.Elapsed.TotalMilliseconds) }
        } catch { }
        $swA = [System.Diagnostics.Stopwatch]::StartNew()
        try {
            $hRespA = $httpClient.GetAsync("$baseUrl/health-app-a").GetAwaiter().GetResult()
            $swA.Stop()
            if ($hRespA.IsSuccessStatusCode) { $healthAppALatencies.Add($swA.Elapsed.TotalMilliseconds) }
        } catch { }
        [System.Threading.Thread]::Sleep(15)
    }

    $null = Wait-Job $loadJob
    $clientResults = Receive-Job $loadJob
    Remove-Job $loadJob

    $mLoad = Invoke-RestMethod -Uri "$baseUrl/metrics" -Method Get -Headers $headers
    $total429Load = [int](($clientResults | Measure-Object -Property Throttled -Sum).Sum)
    $hasRetryAfterCount = [int](($clientResults | Measure-Object -Property HasRetryAfter -Sum).Sum)
    $sortedHealth = $healthLatencies | Sort-Object
    $p95Health = [Math]::Round($sortedHealth[[Math]::Max(0, [Math]::Ceiling($sortedHealth.Count * 0.95) - 1)], 2)
    $sortedHealthA = $healthAppALatencies | Sort-Object
    $p95HealthA = [Math]::Round($sortedHealthA[[Math]::Max(0, [Math]::Ceiling($sortedHealthA.Count * 0.95) - 1)], 2)

    if ($total429Load -gt 0 -and $hasRetryAfterCount -eq $total429Load -and $mLoad.littles_law.max_queue_length_observed -ge 95 -and $mLoad.littles_law.queue_is_bounded -eq $true) {
        Write-Pass "Обмежену чергу захищено: 429=$total429Load (усі з Retry-After), пікова черга=$($mLoad.littles_law.max_queue_length_observed)/100"
    } else {
        Write-Fail $Ctx "Помилка переповнення: 429=$total429Load, Retry-After=$hasRetryAfterCount, max_queue=$($mLoad.littles_law.max_queue_length_observed)"
    }
    if ($p95Health -le 100.0 -and $p95HealthA -le 100.0) {
        Write-Pass "Затримка /health ($p95Health мс) та /health-app-a ($p95HealthA мс) під навантаженням <= 100 мс"
    } else {
        Write-Fail $Ctx "Перевищено 100 мс на /health: lb=$p95Health мс, app-a=$p95HealthA мс"
    }

    # 5. РПО О1.4: SAFE vs UNSAFE
    Write-Header "5. ПУНКТ О1.4 (РПО): Захист спільного ресурсу discipline_group (порівняння SAFE vs UNSAFE)"
    $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
    $safeTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($s = 1; $s -le 20; $s++) {
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"student-safe-$("{0:D2}" -f $s)`",`"group_id`":`"DISC-TEST-SAFE`"}", [System.Text.Encoding]::UTF8, "application/json")
        $safeTasks.Add($httpClient.PostAsync("$baseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($safeTasks.ToArray())
    Invoke-DrainWait $Ctx 20
    $safeGroup = Invoke-RestMethod -Uri "$baseUrl/v1/group-seats/DISC-TEST-SAFE" -Method Get -Headers $headers
    if ($safeGroup.taken -eq 5 -and $safeGroup.seats -eq 5 -and $safeGroup.roster_count -eq 5 -and $safeGroup.invariant_holds -eq $true) {
        Write-Pass "SAFE (FOR UPDATE): Інваріант дотримано (taken=$($safeGroup.taken)/$($safeGroup.seats), roster=$($safeGroup.roster_count))"
    } else {
        Write-Fail $Ctx "Порушення SAFE: taken=$($safeGroup.taken), roster=$($safeGroup.roster_count)"
    }

    $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=true" -Method Post -Headers $headers
    $unsafeTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($u = 1; $u -le 20; $u++) {
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"student-unsafe-$("{0:D2}" -f $u)`",`"group_id`":`"DISC-TEST-SAFE`"}", [System.Text.Encoding]::UTF8, "application/json")
        $unsafeTasks.Add($httpClient.PostAsync("$baseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($unsafeTasks.ToArray())
    Invoke-DrainWait $Ctx 20
    $unsafeGroup = Invoke-RestMethod -Uri "$baseUrl/v1/group-seats/DISC-TEST-SAFE" -Method Get -Headers $headers
    if ($unsafeGroup.roster_count -gt $unsafeGroup.seats -and $unsafeGroup.taken -gt $unsafeGroup.seats -and $unsafeGroup.invariant_holds -eq $false) {
        Write-Pass "UNSAFE_MODE=true: Стан гонитви продемонстровано (taken=$($unsafeGroup.taken) > seats=$($unsafeGroup.seats))"
    } else {
        Write-Fail $Ctx "Не вдалося продемонструвати гонитву в UNSAFE_MODE"
    }
    $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers

    # 6. РПО О1.5 та Д1.2
    Write-Header "6. ПУНКТ О1.5 та Д1.2 (РПО): Монотонні позначки часу та перевірка закону Літтла"
    $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
    $resO15 = Invoke-RestMethod -Uri "$baseUrl/v1/enrollment-requests" -Method Post -Headers $headers -Body (@{ student_id = "student-1"; group_id = "DISC-DPC-01" } | ConvertTo-Json)
    Invoke-DrainWait $Ctx 1
    $firstRead1 = Invoke-RestMethod -Uri "$baseUrl/v1/enrollment-requests/$($resO15.id)" -Method Get -Headers $headers
    Start-Sleep -Milliseconds 200
    $firstRead2 = Invoke-RestMethod -Uri "$baseUrl/v1/enrollment-requests/$($resO15.id)" -Method Get -Headers $headers
    if ($null -ne $firstRead1.delivery_wait_ms -and $firstRead1.delivery_wait_ms -eq $firstRead2.delivery_wait_ms -and $firstRead1.first_read_at -eq $firstRead2.first_read_at) {
        Write-Pass "О1.5: FirstRead зафіксовано одноразово (deliveryWaitMs=$($firstRead1.delivery_wait_ms) мс)"
    } else {
        Write-Fail $Ctx "Помилка фіксації FirstRead"
    }

    $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
    $llTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($i = 1; $i -le 30; $i++) {
        $stId = if ($i -le 20) { "student-safe-$("{0:D2}" -f $i)" } else { "student-unsafe-$("{0:D2}" -f ($i - 20))" }
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"$stId`",`"group_id`":`"DISC-DPC-01`"}", [System.Text.Encoding]::UTF8, "application/json")
        $llTasks.Add($httpClient.PostAsync("$baseUrl/v1/enrollment-requests", $c))
    }
    [System.Threading.Tasks.Task]::WaitAll($llTasks.ToArray())
    Invoke-DrainWait $Ctx 30
    $mFinal = Invoke-RestMethod -Uri "$baseUrl/metrics" -Method Get -Headers $headers
    $ll = $mFinal.littles_law
    if ($null -ne $ll -and $ll.window_arrivals_count -eq 30 -and $ll.l_observed_avg_queue_length -gt 0 -and $ll.relative_discrepancy_pct -le 10.0 -and $ll.independent_discrepancy_pct -le 15.0 -and $mFinal.counters.monotonic_order_violations -eq 0) {
        Write-Pass "Д1.2: Закон Літтла підтверджено (arrivals=30, похибка=$($ll.relative_discrepancy_pct)%, порушень монотонності=0)"
    } else {
        Write-Fail $Ctx "Помилка закону Літтла: arrivals=$($ll.window_arrivals_count), disc=$($ll.relative_discrepancy_pct)%"
    }

    # 7 & 8. РПО Д1.3 та Д1.1: рушії черги та моделі виконання
    Write-Header "7–8. ПУНКТИ Д1.3 та Д1.1 (РПО): Рушії черги (custom_monitor vs system_channel) та моделі виконання"
    $engineResults = @{}
    foreach ($cfg in @(
        @{ label = "custom_monitor"; engine = "custom_monitor"; model = "async_tasks" },
        @{ label = "system_channel"; engine = "system_channel"; model = "async_tasks" },
        @{ label = "dedicated_threads"; engine = "system_channel"; model = "dedicated_threads" }
    )) {
        if (-not (Restart-AppWithConfig $Ctx $cfg.engine $cfg.model)) {
            Write-Fail $Ctx "Не вдалося запустити app-a з $($cfg.label)"
        }
        $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
        $batch = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
        for ($i = 1; $i -le 20; $i++) {
            $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"student-safe-$("{0:D2}" -f $i)`",`"group_id`":`"DISC-DPC-01`"}", [System.Text.Encoding]::UTF8, "application/json")
            $batch.Add($httpClient.PostAsync("$baseUrl/v1/enrollment-requests", $c))
        }
        [System.Threading.Tasks.Task]::WaitAll($batch.ToArray())
        Invoke-DrainWait $Ctx 20
        $engineResults[$cfg.label] = Invoke-RestMethod -Uri "$baseUrl/metrics" -Method Get -Headers $headers
    }
    if ($engineResults["custom_monitor"].counters.total_done -eq 20 -and
        $engineResults["system_channel"].counters.total_done -eq 20 -and
        $engineResults["dedicated_threads"].counters.total_done -eq 20) {
        Write-Pass "Д1.3 & Д1.1: Усі комбінації (custom_monitor, system_channel, async_tasks, dedicated_threads) обробили 20/20 заявок"
    } else {
        Write-Fail $Ctx "Помилка порівняння рушіїв/моделей виконання"
    }
    $null = Restart-AppWithConfig $Ctx "system_channel" "async_tasks"

    # 9. РПО Д1.4: SIGTERM, 503, резервне читання через app-b, JSON-журнал
    Write-Header "9. ПУНКТ Д1.4 (РПО): SIGTERM, 503 для нових запитів, резервний GET та вивантаження черги"
    $sigtermBatchCount = 10
    $sigtermTasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]]::new()
    for ($s = 1; $s -le $sigtermBatchCount; $s++) {
        $c = [System.Net.Http.StringContent]::new("{`"student_id`":`"student-sigterm-$("{0:D2}" -f $s)`",`"group_id`":`"DISC-DPC-01`"}", [System.Text.Encoding]::UTF8, "application/json")
        $sigtermTasks.Add($httpClient.PostAsync("$baseUrl/v1/enrollment-requests", $c))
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
    $swDrain = [System.Diagnostics.Stopwatch]::StartNew()
    & $dockerExe kill --signal=SIGTERM dpc-c10-api | Out-Null

    Start-Sleep -Milliseconds 150
    $post503Received = $false
    try {
        $postDuringStop = Invoke-WebRequest -Uri "$baseUrl/v1/enrollment-requests" -Method Post -Headers $headers -Body '{"student_id":"student-1","group_id":"DISC-DPC-01"}' -SkipHttpErrorCheck -TimeoutSec 3
        if ([int]$postDuringStop.StatusCode -eq 503) {
            $post503Received = $true
            Write-Pass "Д1.4: Новий запит під час зупинки отримав HTTP 503 Service Unavailable"
        } else {
            Write-Fail $Ctx "Очікувався HTTP 503 під час зупинки, отримано: $([int]$postDuringStop.StatusCode)"
        }
    } catch { Write-Fail $Ctx "Запит під час SIGTERM перервано тайм-аутом" }
    if (-not $post503Received) { Write-Fail $Ctx "Сервіс не повернув 503 під час SIGTERM" }

    for ($w = 0; $w -lt 60; $w++) {
        $running = (& $dockerExe inspect -f "{{.State.Running}}" dpc-c10-api 2>$null).Trim()
        $drainLogsNow = ((& $dockerExe logs --since $sigtermSinceUtc dpc-c10-api 2>&1) -join "`n")
        if ($running -eq "false" -or ($drainLogsNow -match '"event":"graceful_shutdown_completed"')) { break }
        Start-Sleep -Milliseconds 250
    }
    $swDrain.Stop()

    $logsAfterStop = (& $dockerExe logs --since $sigtermSinceUtc dpc-c10-api 2>&1) -join "`n"
    if (($logsAfterStop -match '"event":"sigterm_received"') -and ($logsAfterStop -match '"event":"graceful_shutdown_completed"')) {
        Write-Pass "У stdout dpc-c10-api зафіксовано 'sigterm_received' та 'graceful_shutdown_completed' ($([Math]::Round($swDrain.Elapsed.TotalSeconds, 2)) с)"
    } else {
        Write-Fail $Ctx "Відсутні події SIGTERM у stdout"
    }

    # Перевірка доступності GET через app-b ще ДО перезапуску app-a
    $doneDuringDown = 0
    foreach ($id in $acceptedSigtermIds) {
        $stDown = Invoke-RestMethod -Uri "$baseUrl/v1/enrollment-requests/$id" -Method Get -Headers $headers
        if ($stDown.state -in @("done", "rejected")) { $doneDuringDown++ }
    }
    if ($doneDuringDown -eq $sigtermBatchCount) {
        Write-Pass "Д1.4 (резервний GET на app-b): Усі $doneDuringDown/$sigtermBatchCount заявок доступні у стані 'done'/'rejected' поки app-a зупинено"
    } else {
        Write-Fail $Ctx "Резервний GET при зупиненому app-a повернув $doneDuringDown/$sigtermBatchCount"
    }

    # Регресійна перевірка РПО ЛР2: /v1/compute залишається доступним через Nginx (app-b) до відновлення app-a
    $computeWhileDownRes = Invoke-WebRequest -Uri "$baseUrl/v1/compute" -Method Post -Headers $headers -Body '{"a":0.0,"b":60.0,"n":100000,"workers":2,"method":"trapezoid","order":"natural","mode":"local"}' -SkipHttpErrorCheck
    $computeWhileDown = if ([int]$computeWhileDownRes.StatusCode -eq 200) { (Get-ResponseText $computeWhileDownRes) | ConvertFrom-Json } else { $null }
    if ([int]$computeWhileDownRes.StatusCode -eq 200 -and $null -ne $computeWhileDown.value -and $null -ne $computeWhileDown.reference -and $null -ne $computeWhileDown.error -and $null -ne $computeWhileDown.wall_s -and [int]$computeWhileDown.workers -eq 2 -and [string]$computeWhileDown.instance_id -eq "app-b") {
        Write-Pass "Д1.4 -> ЛР2: POST /v1/compute через Nginx при повністю зупиненому app-a -> 200 OK (instance=$($computeWhileDown.instance_id), workers=$($computeWhileDown.workers), wall_s=$($computeWhileDown.wall_s))"
    } else {
        Write-Fail $Ctx "Помилка доступності /v1/compute при зупиненому app-a: HTTP $([int]$computeWhileDownRes.StatusCode)"
    }

    & $dockerExe compose restart app-a | Out-Null
    for ($w = 0; $w -lt 40; $w++) {
        Start-Sleep -Milliseconds 300
        try {
            $mCheck = Invoke-RestMethod -Uri "$baseUrl/metrics" -Method Get -Headers $headers -TimeoutSec 2
            if ($mCheck.instance_id -eq "app-a") { break }
        } catch {}
    }
}
