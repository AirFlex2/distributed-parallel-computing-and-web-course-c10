function Invoke-DpcLab2To4Checks($Ctx) {
    $dpcBaseUrl = $Ctx.DpcBaseUrl
    $headers = $Ctx.Headers
    $dockerExe = $Ctx.DockerExe
    $token = $Ctx.Token
    $repoRoot = $Ctx.RepoRoot

    # 12. РПО ЛР2 (О2.1–О2.4)
    Write-Header "12. Курс «РПО» ЛР2: Паралельне чисельне інтегрування POST /v1/compute (О2.1–О2.4)"
    $compNoAuthRes = Invoke-WebRequest -Uri "$dpcBaseUrl/v1/compute" -Method Post -ContentType "application/json" -Body '{"a":0.0,"b":10.0,"n":100,"workers":1,"method":"trapezoid","order":"natural","mode":"local"}' -SkipHttpErrorCheck
    $compBadAuthRes = Invoke-WebRequest -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer invalid-token-xyz" } -Body '{"a":0.0,"b":10.0,"n":100,"workers":1,"method":"trapezoid","order":"natural","mode":"local"}' -SkipHttpErrorCheck
    $compOutOfBoundsRes = Invoke-WebRequest -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $headers -ContentType "application/json" -Body '{"a":0.0,"b":65.0,"n":100,"workers":1,"method":"trapezoid","order":"natural","mode":"local"}' -SkipHttpErrorCheck
    if ([int]$compNoAuthRes.StatusCode -eq 401 -and [int]$compBadAuthRes.StatusCode -eq 401 -and [int]$compOutOfBoundsRes.StatusCode -eq 400) {
        Write-Pass "РПО О2.1: Авторизація Bearer (401) та межі інтервалу [0, T] (400)"
    } else { Write-Fail $Ctx "Помилка перевірки валідації /v1/compute" }

    $compN1 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $headers -ContentType "application/json" -Body '{"a":0.0,"b":60.0,"n":1000,"workers":2,"method":"trapezoid","order":"natural","mode":"local"}'
    $compN2 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $headers -ContentType "application/json" -Body '{"a":0.0,"b":60.0,"n":2000,"workers":2,"method":"trapezoid","order":"natural","mode":"local"}'
    $errRatio = $compN1.abs_error / $compN2.abs_error
    if ($errRatio -ge 3.9 -and $errRatio -le 4.1) {
        Write-Pass "РПО О2.2: При подвоєнні n похибка зменшилась у $([Math]::Round($errRatio, 3)) раза (O(h^2))"
    } else { Write-Fail $Ctx "Помилка порядку точності О2.2: ratio=$errRatio" }

    foreach ($wCount in @(1, 2, 4)) {
        $cRes = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $headers -ContentType "application/json" -Body "{`"a`":0.0,`"b`":60.0,`"n`":200000,`"workers`":$wCount,`"method`":`"trapezoid`",`"order`":`"natural`",`"mode`":`"local`"}"
        if ($cRes.abs_error -le 1.0e-6 -and $cRes.workers -eq $wCount) {
            Write-Pass "РПО О2.1 (workers=$wCount): abs_error=$($cRes.abs_error.ToString('E2')) <= 1e-6, wall_s=$($cRes.wall_s.ToString('F4'))s"
        } else { Write-Fail $Ctx "Помилка О2.1 workers=$wCount" }
    }

    $cNone = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $headers -ContentType "application/json" -Body '{"a":0.0,"b":60.0,"n":2000000,"workers":4,"method":"trapezoid","order":"natural","mode":"none"}'
    $cLock = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $headers -ContentType "application/json" -Body '{"a":0.0,"b":60.0,"n":2000000,"workers":4,"method":"trapezoid","order":"natural","mode":"lock"}'
    $cLocal = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/compute" -Method Post -Headers $headers -ContentType "application/json" -Body '{"a":0.0,"b":60.0,"n":2000000,"workers":4,"method":"trapezoid","order":"natural","mode":"local"}'
    if ($cLocal.abs_error -le 1.0e-6 -and $cLock.abs_error -le 1.0e-6 -and $cNone.abs_error -gt 1.0) {
        Write-Pass "РПО О2.4 (workers=4): local/lock точні (<=1e-6), none має втрату оновлень (err=$([Math]::Round($cNone.abs_error, 2)))"
    } else { Write-Fail $Ctx "Помилка РПО О2.4" }

    # 14. РПО ЛР3 (О3.1–О3.4)
    Write-Header "14. Курс «РПО» ЛР3: Кластер Ray (О3.1), IN_FLIGHT_LIMIT (О3.2), dpc_applied_effects (О3.3) та збій до ack (О3.4)"
    $rayHealth = Invoke-RestMethod -Uri "http://127.0.0.1:8266/health" -Method Get -TimeoutSec 5
    if ((($rayHealth.ray_connected -eq $true) -or ($rayHealth.status -eq "ok")) -and [int]$rayHealth.alive_nodes -ge 3) {
        Write-Pass "РПО О3.1: Кластер Ray активний (alive_nodes=$($rayHealth.alive_nodes))"
    } else { Write-Fail $Ctx "Кластер Ray не готовий: alive_nodes=$($rayHealth.alive_nodes)" }

    $rayDispatchPayload = '{"request_id":"00000000-0000-0000-0000-000000000001","student_id":"student-1","group_id":"DISC-DPC-01"}'
    $rayNoAuth = Invoke-WebRequest -Uri "http://127.0.0.1:8266/dispatch" -Method Post -ContentType "application/json" -Body $rayDispatchPayload -SkipHttpErrorCheck
    $rayBadSec = Invoke-WebRequest -Uri "http://127.0.0.1:8266/dispatch" -Method Post -Headers @{ "Authorization" = "Bearer $token"; "X-Ray-Internal-Secret" = "wrong-secret" } -ContentType "application/json" -Body $rayDispatchPayload -SkipHttpErrorCheck
    if ([int]$rayNoAuth.StatusCode -eq 401 -and [int]$rayBadSec.StatusCode -eq 403) {
        Write-Pass "РПО О3.1: Диспетчер Ray /dispatch захищено (401/403)"
    } else { Write-Fail $Ctx "Помилка захисту Ray /dispatch" }

    $null = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/admin/reset?unsafeMode=false&inFlightLimit=3&slowCallMinMs=100&slowCallMaxMs=150" -Method Post -Headers $headers
    $rayReq = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests" -Method Post -Headers $headers -ContentType "application/json" -Body '{"student_id":"student-3","group_id":"DISC-DPC-01"}'
    $rayFinal = $null
    for ($rw = 0; $rw -lt 40; $rw++) {
        Start-Sleep -Milliseconds 150
        $rayCheck = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests/$($rayReq.id)" -Method Get -Headers $headers
        if ($rayCheck.state -in @("done", "rejected", "failed")) { $rayFinal = $rayCheck; break }
    }
    $effRowTrim = ((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT status || '|' || delivery_count || '|' || worker_id FROM dpc_applied_effects WHERE request_id = '$($rayReq.id)';") | Out-String).Trim()
    if ($null -ne $rayFinal -and $rayFinal.state -eq "done" -and $effRowTrim -match '^done\|1\|ray:ray-worker(-2)?:pid-\d+$') {
        Write-Pass "РПО О3.1/О3.3: Заявка виконана на воркері Ray ($effRowTrim)"
    } else { Write-Fail $Ctx "Помилка Ray О3.1/О3.3: '$effRowTrim'" }

    $null = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/admin/reset?unsafeMode=false&inFlightLimit=2&slowCallMinMs=250&slowCallMaxMs=300" -Method Post -Headers $headers
    for ($bIdx = 1; $bIdx -le 6; $bIdx++) {
        $null = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests" -Method Post -Headers $headers -ContentType "application/json" -Body "{`"student_id`":`"student-web-conc-$("{0:D2}" -f $bIdx)`",`"group_id`":`"DISC-DPC-01`"}"
    }
    Invoke-DrainWait $Ctx 6
    $metricsO32 = Invoke-RestMethod -Uri "$dpcBaseUrl/metrics" -Method Get -Headers $headers
    if ([int]$metricsO32.configuration.in_flight_limit -eq 2 -and [int]$metricsO32.max_in_flight_observed -le 2 -and ([int]$metricsO32.counters.total_done + [int]$metricsO32.counters.total_rejected) -ge 6) {
        Write-Pass "РПО О3.2: IN_FLIGHT_LIMIT=2 дотримано (max_in_flight_observed=$($metricsO32.max_in_flight_observed))"
    } else { Write-Fail $Ctx "Порушення РПО О3.2 IN_FLIGHT_LIMIT" }

    $null = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/admin/reset?unsafeMode=false&inFlightLimit=2&slowCallMinMs=30&slowCallMaxMs=60" -Method Post -Headers $headers
    $rayFaultHostFile = Join-Path $repoRoot "faults/after_effect_before_ack"
    Set-Content -Path $rayFaultHostFile -Value "1" -Encoding UTF8
    $rayFaultSinceUtc = (Get-Date).ToUniversalTime().AddSeconds(-2).ToString("yyyy-MM-ddTHH:mm:ssZ")
    $rayFaultReq = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests" -Method Post -Headers $headers -ContentType "application/json" -Body '{"student_id":"student-web-conc-10","group_id":"DISC-DPC-01"}'
    $rayFaultDone = $false
    for ($fw = 0; $fw -lt 80; $fw++) {
        Start-Sleep -Milliseconds 250
        $fChk = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests/$($rayFaultReq.id)" -Method Get -Headers $headers
        $fMetrics = Invoke-RestMethod -Uri "$dpcBaseUrl/metrics" -Method Get -Headers $headers
        $effFault = ((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT status || '|' || delivery_count || '|' || (SELECT COUNT(*)::INT FROM decanate_roster WHERE request_id = '$($rayFaultReq.id)') FROM dpc_applied_effects WHERE request_id = '$($rayFaultReq.id)';") | Out-String).Trim()
        if ($fChk.state -eq "done" -and [int]$fMetrics.in_flight -eq 0 -and $effFault -match '^done\|([2-9]\d*)\|1$') { $rayFaultDone = $true; break }
        if ($fChk.state -in @("rejected", "failed")) { break }
    }
    $rayLogs = (& $dockerExe compose logs --since $rayFaultSinceUtc ray-head ray-worker ray-worker-2 2>&1) -join "`n"
    $dpcSeatsAfter = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/group-seats/DISC-DPC-01" -Method Get -Headers $headers
    if ($rayFaultDone -and ($rayLogs -match 'after_effect_before_ack') -and (-not (Test-Path $rayFaultHostFile)) -and $dpcSeatsAfter.invariant_holds -eq $true) {
        Write-Pass "РПО О3.4: Збій after_effect_before_ack перехоплено та безпечно повторено без дублювання"
    } else { Write-Fail $Ctx "Помилка РПО О3.4" }

    # 16. РПО ЛР4 (О4.1–О4.5) + перевірка співіснування з активним stream
    Write-Header "16. Курс «РПО» ЛР4: Parquet, Spark SQL (baseline vs salting), еталон і відмова worker-1 (О4.1–О4.5)"
    $streamRunningBefore = ((& $dockerExe inspect -f "{{.State.Running}}" dpc-c10-stream 2>$null) | Out-String).Trim()

    $hasControlManifest = $(& $dockerExe compose exec -T spark-runner test -f /data/datasets/control/manifest.json 2>&1 | Out-Null; $LASTEXITCODE -eq 0)
    $hasMainManifest = $(& $dockerExe compose exec -T spark-runner test -f /data/datasets/main/manifest.json 2>&1 | Out-Null; $LASTEXITCODE -eq 0)
    if (-not $hasControlManifest) {
        $null = & $dockerExe compose exec -T spark-runner python /tools/generate_parquet.py --preset control --out /data/datasets/control
    }
    if (-not $hasMainManifest) {
        $null = & $dockerExe compose exec -T spark-runner python /tools/generate_parquet.py --preset main --rows 2000000 --hot-share 0.4 --seed 42 --parts 16 --out /data/datasets/main
    }
    $ctrlManifest = ((& $dockerExe compose exec -T spark-runner cat /data/datasets/control/manifest.json) | Out-String) | ConvertFrom-Json
    $mainManifest = ((& $dockerExe compose exec -T spark-runner cat /data/datasets/main/manifest.json) | Out-String) | ConvertFrom-Json
    if ([int]$ctrlManifest.rows -eq 20 -and [int]$mainManifest.rows -eq 2000000 -and [double]$mainManifest.measured_hot_share -eq 0.4) {
        Write-Pass "РПО О4.1: Parquet-набори готові (control=20, main=2000000, hot_share=0.4)"
    } else { Write-Fail $Ctx "Помилка РПО О4.1 Parquet" }

    foreach ($modeTest in @(@{ ds = "control"; mode = "baseline"; parts = 4; salt = 4 }, @{ ds = "control"; mode = "salting"; parts = 4; salt = 4 })) {
        $ref16 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/reference?dataset=$($modeTest.ds)" -Method Get -Headers $headers
        $trig16 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/refresh" -Method Post -Headers $headers -ContentType "application/json" -Body (@{ dataset = $modeTest.ds; mode = $modeTest.mode; partitions = $modeTest.parts; salt_buckets = $modeTest.salt } | ConvertTo-Json)
        for ($sw = 0; $sw -lt 120; $sw++) {
            Start-Sleep -Milliseconds 500
            $rep16 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main" -Method Get -Headers $headers
            if ($rep16.job.state -in @("done", "failed")) { break }
        }
        $diffs16 = if ($rep16.job.state -eq "done") { Compare-SparkRowsWithReference $rep16.rows $ref16.rows } else { 9999 }
        $hasSalt = ($modeTest.mode -ne "salting") -or ($rep16.job.plan -match 'Generate')
        if ($rep16.job.state -eq "done" -and $diffs16 -eq 0 -and ($rep16.job.plan -match 'Exchange') -and $hasSalt) {
            Write-Pass "РПО О4.2–О4.3 ($($modeTest.ds)/$($modeTest.mode)): state=done, diffs=0, run=$($trig16.run_id)"
        } else { Write-Fail $Ctx "Помилка РПО О4.2–О4.3 ($($modeTest.mode))" }
    }

    function Parse-SparkStagesJoinRow([string]$stagesText) {
        foreach ($line in ($stagesText -split "`r?`n")) {
            $trimmed = $line.Trim()
            if ($trimmed -match '^\d+\s+\d+\s+16\s+') {
                $parts = $trimmed -split '\s+'
                $maxRec = [long]$parts[7]; $medRec = [double]$parts[8]
                if ($maxRec -gt 1000) {
                    return [pscustomobject]@{
                        stageId = [int]$parts[0]; minMs = [int]$parts[3]; medMs = [int]$parts[4]; maxMs = [int]$parts[5]
                        maxRec = $maxRec; recRatio = if ($medRec -gt 0) { [Math]::Round($maxRec / $medRec, 2) } else { 0.0 }
                    }
                }
            }
        }
        return $null
    }

    $refMainO44 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/reference?dataset=main" -Method Get -Headers $headers
    $o44Stats = @{}
    foreach ($o44Mode in @("baseline", "salting")) {
        $null = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/refresh" -Method Post -Headers $headers -ContentType "application/json" -Body (@{ dataset = "main"; mode = $o44Mode; partitions = 16; salt_buckets = 8 } | ConvertTo-Json)
        for ($sw = 0; $sw -lt 160; $sw++) {
            Start-Sleep -Milliseconds 500
            $repO44 = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main" -Method Get -Headers $headers
            if ($repO44.job.state -in @("done", "failed")) { break }
        }
        $diffsO44 = if ($repO44.job.state -eq "done") { Compare-SparkRowsWithReference $repO44.rows $refMainO44.rows } else { 9999 }
        $stagesTxt = ((& $dockerExe compose exec -T spark-runner cat "/data/reports/$($repO44.job.spark_job_id)/_spark_stages.txt" 2>$null) | Out-String).Trim()
        $o44Stats[$o44Mode] = [pscustomobject]@{ state = $repO44.job.state; durationMs = $repO44.job.duration_ms; diffs = $diffsO44; stagesTxt = $stagesTxt; joinRow = (Parse-SparkStagesJoinRow $stagesTxt) }
    }
    $bO44 = $o44Stats["baseline"]; $sO44 = $o44Stats["salting"]
    $skewReduced = ($null -ne $bO44.joinRow) -and ($null -ne $sO44.joinRow) -and ($bO44.joinRow.maxRec -ge 800000) -and ($sO44.joinRow.maxRec -lt ($bO44.joinRow.maxRec / 2))
    if ($bO44.state -eq "done" -and $sO44.state -eq "done" -and $bO44.diffs -eq 0 -and $sO44.diffs -eq 0 -and $skewReduced) {
        Write-Pass "РПО О4.4 (main 2M): diffs=0/0, skew зменшено (max_rec: $($bO44.joinRow.maxRec) -> $($sO44.joinRow.maxRec), rec_skew: $($bO44.joinRow.recRatio)x -> $($sO44.joinRow.recRatio)x)"
    } else { Write-Fail $Ctx "Помилка РПО О4.4 (main 2M)" }

    $o45Trig = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main/refresh" -Method Post -Headers $headers -ContentType "application/json" -Body '{"dataset":"main","mode":"baseline","partitions":16,"salt_buckets":8}'
    $o45ConcurrentRes = Invoke-WebRequest -Uri "$dpcBaseUrl/v1/reports/main/refresh" -Method Post -Headers $headers -ContentType "application/json" -Body '{"dataset":"main","mode":"baseline","partitions":16,"salt_buckets":8}' -SkipHttpErrorCheck
    $o45Killed = $false; $killedAppId = $null
    for ($kw = 0; $kw -lt 60; $kw++) {
        Start-Sleep -Milliseconds 250
        try {
            $mJson = Invoke-RestMethod -Uri "http://127.0.0.1:8280/json/" -Method Get -TimeoutSec 2
            $batchApp = $mJson.activeapps | Where-Object { $_.name -notmatch '^c10-stream' } | Select-Object -First 1
            if ($null -ne $batchApp -and [int]$mJson.aliveworkers -ge 2) {
                $stagesJson = Invoke-RestMethod -Uri "http://127.0.0.1:4040/api/v1/applications/$($batchApp.id)/stages" -Method Get -TimeoutSec 2
                if ($stagesJson | Where-Object { $_.status -eq "ACTIVE" -and ([int]$_.numTasks -ge 2 -or [int]$_.numActiveTasks -ge 2) } | Select-Object -First 1) {
                    & $dockerExe compose kill spark-worker-1 | Out-Null
                    $o45Killed = $true; $killedAppId = [string]$batchApp.id; break
                }
            }
        } catch {}
    }
    for ($rw = 0; $rw -lt 160; $rw++) {
        Start-Sleep -Milliseconds 500
        $o45Report = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/reports/main" -Method Get -Headers $headers
        if ($o45Report.job.state -in @("done", "failed")) { break }
    }
    & $dockerExe compose up -d spark-worker-1 | Out-Null
    $workersAliveAfter = 0
    for ($aw = 0; $aw -lt 30; $aw++) {
        Start-Sleep -Milliseconds 500
        try { $workersAliveAfter = [int](Invoke-RestMethod -Uri "http://127.0.0.1:8280/json/" -Method Get -TimeoutSec 2).aliveworkers; if ($workersAliveAfter -ge 2) { break } } catch {}
    }
    $evCheck = if (-not [string]::IsNullOrWhiteSpace($killedAppId)) { ((& $dockerExe compose exec -T spark-runner python -c "import glob; files = glob.glob('/data/spark-events/$killedAppId*'); texts = [open(f, errors='ignore').read() for f in files]; print(any(('ExecutorLostFailure' in t) or ('SparkListenerExecutorRemoved' in t and 'worker lost' in t) for t in texts))") | Out-String).Trim() } else { "False" }
    $diffsMain16 = if ($o45Report.job.state -eq "done") { Compare-SparkRowsWithReference $o45Report.rows $refMainO44.rows } else { 9999 }
    $streamRunningAfter = ((& $dockerExe inspect -f "{{.State.Running}}" dpc-c10-stream 2>$null) | Out-String).Trim()
    if ([int]$o45ConcurrentRes.StatusCode -eq 409 -and $o45Killed -and $evCheck -eq "True" -and $o45Report.job.state -eq "done" -and $diffsMain16 -eq 0 -and $workersAliveAfter -ge 2 -and $streamRunningBefore -eq "true" -and $streamRunningAfter -eq "true") {
        Write-Pass "РПО О4.5: Воркер-1 зупинено ($killedAppId, ExecutorLostFailure), задача завершилась (diffs=0), dpc-c10-stream залишився активним"
    } else { Write-Fail $Ctx "Помилка РПО О4.5: killed=$o45Killed, evCheck=$evCheck, stream=$streamRunningBefore->$streamRunningAfter" }
}
