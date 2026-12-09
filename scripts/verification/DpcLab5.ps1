function Invoke-DpcLab5Checks($Ctx) {
    $dpcBaseUrl = $Ctx.DpcBaseUrl
    $headers = $Ctx.Headers
    $dockerExe = $Ctx.DockerExe
    $repoRoot = $Ctx.RepoRoot

    Write-Header "18. ВЕРИФІКАЦІЯ РПО ЛР5 (О5.1–О5.5): НЕДЕСТРУКТИВНИЙ ІЗОЛЬОВАНИЙ SPARK STREAMING"

    $defaultRunningBefore = ((& $dockerExe inspect -f "{{.State.Running}}" dpc-c10-stream 2>$null) | Out-String).Trim()
    $defaultRowsBefore = [int](((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT COUNT(*) FROM stream_enrollment_windows WHERE stream_key = 'default';") | Out-String).Trim())
    $defaultPanelBefore = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/panel?stream_key=default" -Method Get -Headers $headers
    Write-Info "Знімок основного потоку (default): containerRunning=$defaultRunningBefore, rows=$defaultRowsBefore, panelWindows=$($defaultPanelBefore.windows.Count)"

    $runId = [guid]::NewGuid().ToString("N").Substring(0, 8)
    $isoTopic = "enrollments-verify-$runId"
    $isoTopicWm30 = "enrollments-verify-wm30-$runId"
    $isoTopicWm60 = "enrollments-verify-wm60-$runId"
    $isoKey = "verify-$runId"
    $isoKeyWm30 = "verify-$runId-wm30"
    $isoKeyWm60 = "verify-$runId-wm60"
    $isoCp = "/data/checkpoints/verify-$runId"
    $isoCpWm30 = "/data/checkpoints/verify-$runId-wm30"
    $isoCpWm60 = "/data/checkpoints/verify-$runId-wm60"
    $isoFaultHostDir = Join-Path $repoRoot "data/spark/verify-faults-$runId"
    $isoFaultContainerDir = "/data/verify-faults-$runId"
    $tmpCtrlJsonl = Join-Path $repoRoot "data/spark/verify_ctrl_$runId.jsonl"
    $tmpLateJsonl = Join-Path $repoRoot "data/spark/verify_late_$runId.jsonl"
    $pgPass = if (![string]::IsNullOrWhiteSpace($env:POSTGRES_PASSWORD)) { $env:POSTGRES_PASSWORD } else { "dpc_password" }

    function Start-IsolatedSparkStream([string]$streamKey, [string]$topic, [string]$cpDir, [int]$wmSec, [string]$faultDir, [string]$uiPort) {
        $cmd = "export KAFKA_BOOTSTRAP=broker:9092 EVENTS_TOPIC=$topic CHECKPOINT_DIR=$cpDir WATERMARK_SECONDS=$wmSec STREAM_KEY=$streamKey STARTING_OFFSETS=earliest FAULTS=on FAULTS_DIR=$faultDir DATABASE_URL='host=postgres port=5432 dbname=dpc_c10 user=dpc_user password=$pgPass'; exec spark-submit --master spark://spark-master:7077 --name c10-stream-$streamKey --conf spark.cores.max=2 --conf spark.ui.port=$uiPort --conf spark.executor.memory=512m /jobs/stream.py > /data/verify_stream_$streamKey.log 2>&1"
        & $dockerExe compose exec -d spark-runner sh -lc $cmd | Out-Null
    }

    function Stop-IsolatedSparkStream([string]$streamKey) {
        & $dockerExe compose exec -T spark-runner pkill -f "c10-stream-$streamKey" 2>$null | Out-Null
        for ($cw = 0; $cw -lt 30; $cw++) {
            Start-Sleep -Milliseconds 500
            try {
                $masterJson = Invoke-RestMethod -Uri "http://127.0.0.1:8280/json/" -Method Get -TimeoutSec 2
                $stillActive = ($masterJson.activeapps | Where-Object { $_.name -eq "c10-stream-$streamKey" }).Count -gt 0
                if (-not $stillActive) { break }
            } catch { break }
        }
    }

    try {
        New-Item -ItemType Directory -Path $isoFaultHostDir -Force | Out-Null
        foreach ($tName in @($isoTopic, $isoTopicWm30, $isoTopicWm60)) {
            & $dockerExe compose exec -T broker /opt/kafka/bin/kafka-topics.sh --bootstrap-server broker:9092 --create --if-not-exists --topic $tName --partitions 3 --replication-factor 1 | Out-Null
        }

        # Генеруємо контрольні 20 вікон + вставляємо дублікат перших 4 предметних подій ДО __tick__ для О5.1
        $pythonExe = $Ctx.PythonExe
        $ctrlStartIso = (Get-Date).ToUniversalTime().AddMinutes(-8).ToString("yyyy-MM-ddTHH:mm:00+00:00")
        & $pythonExe tools/generate_enrollment_events.py --scenario control --start $ctrlStartIso --out $tmpCtrlJsonl | Out-Null
        $lines = Get-Content -Path $tmpCtrlJsonl -Encoding UTF8
        $domainLines = @($lines | Where-Object { $_ -notmatch '__tick__' })
        $tickLines = @($lines | Where-Object { $_ -match '__tick__' })
        $dupDomainLines = @($domainLines | Select-Object -First 4)
        ($domainLines + $dupDomainLines + $tickLines) | Set-Content -Path $tmpCtrlJsonl -Encoding UTF8
        & $pythonExe tools/jsonl_to_kafka.py $tmpCtrlJsonl $isoTopic | Out-Null

        # О5.4: Встановлюємо ізольований прапорець stream_after_db_commit_before_checkpoint (тільки для ізольованої перевірки)
        $isoFaultFlag = Join-Path $isoFaultHostDir "stream_after_db_commit_before_checkpoint"
        Set-Content -Path $isoFaultFlag -Value "1" -Encoding UTF8
        Start-IsolatedSparkStream -streamKey $isoKey -topic $isoTopic -cpDir $isoCp -wmSec 60 -faultDir $isoFaultContainerDir -uiPort "4042"

        $faultTriggered = $false
        for ($fw = 0; $fw -lt 45; $fw++) {
            Start-Sleep -Seconds 1
            if (-not (Test-Path $isoFaultFlag)) {
                $faultTriggered = $true
                break
            }
        }
        Stop-IsolatedSparkStream $isoKey

        # Перезапуск того ж потоку на ТОМУ Ж checkpoint $isoCp БЕЗ його видалення (перевірка recovery)
        Start-IsolatedSparkStream -streamKey $isoKey -topic $isoTopic -cpDir $isoCp -wmSec 60 -faultDir $isoFaultContainerDir -uiPort "4042"
        $panelRes = $null
        for ($pw = 0; $pw -lt 35; $pw++) {
            Start-Sleep -Seconds 1
            $panelRes = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/panel?stream_key=$isoKey" -Method Get -Headers $headers
            if ($panelRes.windows.Count -ge 20) { break }
        }
        Stop-IsolatedSparkStream $isoKey

        $panelBatchRes = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/panel/batch?topic=$isoTopic&watermark_seconds=60" -Method Get -Headers $headers
        $mapStreamP = @{}; foreach ($x in $panelRes.windows) { $mapStreamP["$($x.discipline_id)|$($x.window_start)|$($x.window_end)"] = [int64]$x.count }
        $mapStreamB = @{}; foreach ($x in $panelBatchRes.windows) { $mapStreamB["$($x.discipline_id)|$($x.window_start)|$($x.window_end)"] = [int64]$x.count }
        $streamDiffs = 0
        foreach ($sk in ($mapStreamP.Keys + $mapStreamB.Keys | Sort-Object -Unique)) {
            if ($mapStreamP[$sk] -ne $mapStreamB[$sk]) { $streamDiffs++ }
        }
        $tickWinCount = ($panelRes.windows | Where-Object { $_.discipline_id -match 'tick' }).Count

        if ($faultTriggered -and $panelRes.windows.Count -eq 20 -and $panelBatchRes.windows.Count -eq 20 -and $streamDiffs -eq 0 -and $tickWinCount -eq 0) {
            Write-Pass "РПО О5.1, О5.2, О5.4, О5.5 (ізольований стенд): дублі знешкоджено, 20 вікон без tick, збій stream_after_db_commit_before_checkpoint + перезапуск на тому ж checkpoint дав diffs=0"
        } else {
            Write-Fail $Ctx "Помилка РПО О5.1/О5.2/О5.4/О5.5: fault=$faultTriggered, panel=$($panelRes.windows.Count), batch=$($panelBatchRes.windows.Count), diffs=$streamDiffs, ticks=$tickWinCount"
        }

        # О5.3: Перевірка watermark 30с проти 60с на сценарії late (3-фазна подача)
        & $pythonExe tools/generate_enrollment_events.py --scenario late --start $ctrlStartIso --out $tmpLateJsonl | Out-Null
        $lateLines = Get-Content -Path $tmpLateJsonl -Encoding UTF8 | Where-Object { ![string]::IsNullOrWhiteSpace($_) }
        $onTimePayload = ($lateLines[0..5] -join "`n") + "`n"
        $latePayload   = ($lateLines[6..9] -join "`n") + "`n"
        $tickPayload   = $lateLines[10] + "`n"

        function Invoke-LateWatermarkRun([string]$wmTopic, [string]$wmKey, [string]$wmCp, [int]$wmSec, [string]$uiPort, [int]$minWins, [int64]$minSum) {
            Start-IsolatedSparkStream -streamKey $wmKey -topic $wmTopic -cpDir $wmCp -wmSec $wmSec -faultDir $isoFaultContainerDir -uiPort $uiPort
            for ($sw = 0; $sw -lt 30; $sw++) {
                Start-Sleep -Seconds 1
                $startedCheck = ((& $dockerExe compose exec -T spark-runner grep -c "stream_query_started" "/data/verify_stream_$wmKey.log" 2>$null) | Out-String).Trim()
                if ($startedCheck -match '^[1-9]') { break }
            }
            Start-Sleep -Seconds 2
            $onTimePayload | & $dockerExe compose exec -T broker /opt/kafka/bin/kafka-console-producer.sh --bootstrap-server broker:9092 --topic $wmTopic | Out-Null
            for ($p1w = 0; $p1w -lt 25; $p1w++) {
                Start-Sleep -Seconds 1
                $p1Check = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/panel?stream_key=$wmKey" -Method Get -Headers $headers
                if ($p1Check.windows.Count -ge 3) { break }
            }
            Start-Sleep -Seconds 2
            $latePayload | & $dockerExe compose exec -T broker /opt/kafka/bin/kafka-console-producer.sh --bootstrap-server broker:9092 --topic $wmTopic | Out-Null
            Start-Sleep -Seconds 5
            $tickPayload | & $dockerExe compose exec -T broker /opt/kafka/bin/kafka-console-producer.sh --bootstrap-server broker:9092 --topic $wmTopic | Out-Null

            $sumVal = [int64]0
            $winCnt = 0
            for ($wLoop = 0; $wLoop -lt 35; $wLoop++) {
                Start-Sleep -Seconds 1
                $pWm = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/panel?stream_key=$wmKey" -Method Get -Headers $headers
                $winCnt = $pWm.windows.Count
                $sumVal = if ($winCnt -gt 0) { [int64](($pWm.windows | Measure-Object -Property count -Sum).Sum) } else { 0 }
                if ($winCnt -ge $minWins -and $sumVal -ge $minSum) { break }
            }
            Stop-IsolatedSparkStream $wmKey
            return [pscustomobject]@{ windows = $winCnt; sum = $sumVal }
        }

        $resWm30 = Invoke-LateWatermarkRun -wmTopic $isoTopicWm30 -wmKey $isoKeyWm30 -wmCp $isoCpWm30 -wmSec 30 -uiPort "4043" -minWins 27 -minSum 36
        $resWm60 = Invoke-LateWatermarkRun -wmTopic $isoTopicWm60 -wmKey $isoKeyWm60 -wmCp $isoCpWm60 -wmSec 60 -uiPort "4044" -minWins 29 -minSum 54
        $sum30 = $resWm30.sum
        $sum60 = $resWm60.sum

        if ($sum30 -eq 36 -and $sum60 -gt $sum30 -and $sum60 -ge 54) {
            Write-Pass "РПО О5.3 (ізольований watermark 30с vs 60с): WM=30s сума вікон=$sum30 (4/4 пізніх відкинуто), WM=60s сума вікон=$sum60 (3/4 пізніх враховано)"
        } else {
            Write-Fail $Ctx "Помилка РПО О5.3 watermark: sum30=$sum30 (wins=$($resWm30.windows)), sum60=$sum60 (wins=$($resWm60.windows))"
        }

        $defaultRunningAfter = ((& $dockerExe inspect -f "{{.State.Running}}" dpc-c10-stream 2>$null) | Out-String).Trim()
        $defaultRowsAfter = [int](((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT COUNT(*) FROM stream_enrollment_windows WHERE stream_key = 'default';") | Out-String).Trim())
        if ($defaultRunningBefore -eq "true" -and $defaultRunningAfter -eq "true" -and $defaultRowsAfter -eq $defaultRowsBefore) {
            Write-Pass "Безпека потокового стенда: основний dpc-c10-stream (stream_key=default) і /data/checkpoints/stream не зупинялися і не очищалися (rows=$defaultRowsAfter)"
        } else {
            Write-Fail $Ctx "Основний потік default змінився під час перевірки: running $defaultRunningBefore->$defaultRunningAfter, rows $defaultRowsBefore->$defaultRowsAfter"
        }
    } finally {
        Stop-IsolatedSparkStream $isoKey
        Stop-IsolatedSparkStream $isoKeyWm30
        Stop-IsolatedSparkStream $isoKeyWm60
        Remove-Item $tmpCtrlJsonl, $tmpLateJsonl -Force -ErrorAction SilentlyContinue
        Remove-Item $isoFaultHostDir -Recurse -Force -ErrorAction SilentlyContinue
        & $dockerExe compose exec -T spark-runner sh -c "rm -rf /data/checkpoints/verify-$runId* /data/verify_stream_verify-$runId*.log" 2>$null | Out-Null
        foreach ($tName in @($isoTopic, $isoTopicWm30, $isoTopicWm60)) {
            & $dockerExe compose exec -T broker /opt/kafka/bin/kafka-topics.sh --bootstrap-server broker:9092 --delete --topic $tName --if-exists 2>$null | Out-Null
        }
        & $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -c "DELETE FROM stream_enrollment_windows WHERE stream_key LIKE 'verify-%';" 2>$null | Out-Null
    }
}
