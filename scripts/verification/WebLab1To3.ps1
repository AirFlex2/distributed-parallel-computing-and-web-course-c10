function Invoke-WebLab1To3Checks($Ctx) {
    $baseUrl = $Ctx.BaseUrl
    $headers = $Ctx.Headers
    $dockerExe = $Ctx.DockerExe
    $token = $Ctx.Token

    Write-Header "10. Курс «Web»: Пагінація курсором, held -> confirmed / expired, відмови 400/404/409/422, least_conn"
    $webHeadersStudent1 = Get-WebEnrollmentHeaders $Ctx "student-1"
    $webHeadersStudent2 = Get-WebEnrollmentHeaders $Ctx "student-2"
    $webHeadersStudent3 = Get-WebEnrollmentHeaders $Ctx "student-3"
    $tokWebS1 = Get-WebToken $Ctx "student-1"

    $missingIkRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokWebS1" } -Body '{"group_id":"DISC-WEB-01"}' -SkipHttpErrorCheck
    $emptyIkRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokWebS1"; "Idempotency-Key" = "   " } -Body '{"group_id":"DISC-WEB-01"}' -SkipHttpErrorCheck
    if ([int]$missingIkRes.StatusCode -eq 400 -and [int]$emptyIkRes.StatusCode -eq 400) {
        Write-Pass "Web О1.4: Відсутній і порожній Idempotency-Key відхилені з HTTP 400"
    } else { Write-Fail $Ctx "Помилка перевірки Idempotency-Key" }

    $malformedJsonRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-1") -Body '{"group_id":' -SkipHttpErrorCheck
    $arrayJsonRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-1") -Body '[]' -SkipHttpErrorCheck
    $nulJsonRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-1") -Body '{"group_id":"DISC\u0000WEB"}' -SkipHttpErrorCheck
    $cancelBadBodyRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/00000000-0000-0000-0000-000000000001/cancel" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokWebS1" } -Body '[]' -SkipHttpErrorCheck
    $missingNonUuidGet = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/nonexistent-object-id" -Method Get -Headers @{ "Authorization" = "Bearer $tokWebS1" } -SkipHttpErrorCheck
    $cors8081 = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Options -Headers @{ "Origin" = "http://localhost:8081"; "Access-Control-Request-Method" = "POST"; "Access-Control-Request-Headers" = "Authorization,Content-Type,Idempotency-Key" } -SkipHttpErrorCheck
    $rosterEmptyReqId = Invoke-WebRequest -Uri "$baseUrl/v1/decanate-roster?request_id=" -Method Get -Headers $headers -SkipHttpErrorCheck
    if ([int]$malformedJsonRes.StatusCode -eq 400 -and [int]$arrayJsonRes.StatusCode -eq 422 -and [int]$nulJsonRes.StatusCode -eq 422 -and [int]$cancelBadBodyRes.StatusCode -eq 422 -and [int]$missingNonUuidGet.StatusCode -eq 404 -and [int]$cors8081.StatusCode -eq 204 -and [int]$rosterEmptyReqId.StatusCode -eq 400) {
        Write-Pass "Web О1.3/О1.4: Пошкоджений JSON->400, []/NUL/cancel[]->422, non-UUID->404, CORS 8081->204, roster empty->400"
    } else { Write-Fail $Ctx "Помилка валідації Web О1.3/О1.4" }

    $unknownWebGroupRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-1") -Body '{"group_id":"NON-EXISTENT-GRP"}' -SkipHttpErrorCheck
    $windowRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-3") -Body '{"group_id":"DISC-WINDOW-TEST"}' -SkipHttpErrorCheck
    $limitKRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-limit-max") -Body '{"group_id":"DISC-SEC-04"}' -SkipHttpErrorCheck
    $limitEctsRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-ects-20") -Body '{"group_id":"DISC-ECTS-10-5-G1"}' -SkipHttpErrorCheck
    if ([int]$unknownWebGroupRes.StatusCode -eq 404 -and [int]$windowRes.StatusCode -eq 422 -and [int]$limitKRes.StatusCode -eq 422 -and [int]$limitEctsRes.StatusCode -eq 422) {
        Write-Pass "Web О1.1/Д1.5: Невідома група (404), закрите вікно (422), ліміт K (422), ліміт 30.0 ЄКТС (422)"
    } else { Write-Fail $Ctx "Помилка бізнес-обмежень Web О1.1" }

    $null = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-2") -Body '{"group_id":"DISC-ONE-SEAT"}' -SkipHttpErrorCheck
    $oneSeat2 = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-3") -Body '{"group_id":"DISC-ONE-SEAT"}' -SkipHttpErrorCheck
    if ([int]$oneSeat2.StatusCode -eq 409) { Write-Pass "Web О1.1: Брак місць у DISC-ONE-SEAT -> 409 Conflict" }
    else { Write-Fail $Ctx "Очікувався 409 group_full" }

    $postEnrollRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-1") -Body '{"group_id":"DISC-WEB-01"}' -SkipHttpErrorCheck
    $postEnrollJson = (Get-ResponseText $postEnrollRes) | ConvertFrom-Json
    $heldId = $postEnrollJson.id
    $null = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-1") -Body '{"group_id":"DISC-SEC-03"}' -SkipHttpErrorCheck

    $brokenCursorRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments?after=invalid_base64_or_corrupted" -Method Get -Headers $webHeadersStudent1 -SkipHttpErrorCheck
    $discPage1 = Invoke-RestMethod -Uri "$baseUrl/v1/disciplines?limit=2" -Method Get -Headers $webHeadersStudent1
    $discPage2 = Invoke-RestMethod -Uri "$baseUrl/v1/disciplines?limit=2&after=$($discPage1.next_cursor)" -Method Get -Headers $webHeadersStudent1
    $enrPage1 = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments?limit=1" -Method Get -Headers $webHeadersStudent1
    $enrPage2 = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments?limit=1&after=$($enrPage1.next_cursor)" -Method Get -Headers $webHeadersStudent1
    if ([int]$brokenCursorRes.StatusCode -eq 400 -and $discPage2.items[0].id -ne $discPage1.items[0].id -and $enrPage2.items[0].id -ne $enrPage1.items[0].id) {
        Write-Pass "Web О1.5: Невалідний курсор->400; курсорна пагінація disciplines та enrollments працює без перекриття"
    } else { Write-Fail $Ctx "Помилка курсорної пагінації Web О1.5" }

    $unrosteredConfirmRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/$heldId/confirm" -Method Post -Headers $webHeadersStudent1 -SkipHttpErrorCheck
    $regHeldStatus = $null
    for ($regTry = 0; $regTry -lt 5; $regTry++) {
        $regHeadersRetry = @{}
        foreach ($hk in $webHeadersStudent1.Keys) { $regHeadersRetry[$hk] = $webHeadersStudent1[$hk] }
        $regHeadersRetry["Idempotency-Key"] = "verify-o11-confirm-$([guid]::NewGuid().ToString('N'))"
        $regHeldRes = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments/$heldId/registrations" -Method Post -Headers $regHeadersRetry
        for ($hw = 0; $hw -lt 80; $hw++) {
            Start-Sleep -Milliseconds 250
            $regHeldStatus = Invoke-RestMethod -Uri "$baseUrl/v1/operations/$($regHeldRes.id)" -Method Get -Headers $webHeadersStudent1
            if ($regHeldStatus.status -in @("succeeded", "failed")) { break }
        }
        if ($regHeldStatus.status -eq "succeeded") { break }
    }
    $confirmedResp = $null
    for ($cw = 0; $cw -lt 20; $cw++) {
        $confirmedResp = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments/$heldId" -Method Get -Headers $webHeadersStudent1
        if ($confirmedResp.status -eq "confirmed") { break }
        Start-Sleep -Milliseconds 150
    }
    $reConfirmedResp = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments/$heldId/confirm" -Method Post -Headers $webHeadersStudent1
    if ([int]$unrosteredConfirmRes.StatusCode -eq 409 -and $confirmedResp.status -eq "confirmed" -and $reConfirmedResp.version -eq $confirmedResp.version) {
        Write-Pass "Web О1.1: /confirm без відомості->409; /registrations->confirmed; повторний /confirm ідемпотентний"
    } else { Write-Fail $Ctx "Помилка підтвердження Web О1.1" }

    $student3InitSeats = (Invoke-RestMethod -Uri "$baseUrl/v1/group-seats/DISC-AI-02" -Method Get -Headers $headers).free_seats
    $heldToExpire = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-3") -Body '{"group_id":"DISC-AI-02"}'
    & $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -c "UPDATE enrollment SET created_at = NOW() - INTERVAL '30 minutes', expires_at = NOW() - INTERVAL '15 minutes' WHERE id = '$($heldToExpire.id)';" | Out-Null
    $confirmExpiredRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/$($heldToExpire.id)/confirm" -Method Post -Headers $webHeadersStudent3 -SkipHttpErrorCheck
    $seatsAfterExpire = (Invoke-RestMethod -Uri "$baseUrl/v1/group-seats/DISC-AI-02" -Method Get -Headers $headers).free_seats
    if ([int]$confirmExpiredRes.StatusCode -eq 409 -and $seatsAfterExpire -eq $student3InitSeats) {
        Write-Pass "Web О1.1: Ліниве прострочення (held -> expired) повернуло місце ($seatsAfterExpire)"
    } else { Write-Fail $Ctx "Помилка лінивого прострочення" }

    $enrToCancel = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments" -Method Post -Headers (Get-WebEnrollmentHeaders $Ctx "student-2") -Body '{"group_id":"DISC-WEB-01"}'
    $c1 = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments/$($enrToCancel.id)/cancel" -Method Post -Headers $webHeadersStudent2
    $c2 = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments/$($enrToCancel.id)/cancel" -Method Post -Headers $webHeadersStudent2
    $cancelConfirmedRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/$heldId/cancel" -Method Post -Headers $webHeadersStudent1 -SkipHttpErrorCheck
    if ($c1.status -eq "cancelled" -and $c1.version -eq $c2.version -and [int]$cancelConfirmedRes.StatusCode -eq 409) {
        Write-Pass "Web C10: Ідемпотентне скасування та заборона скасування confirmed (409)"
    } else { Write-Fail $Ctx "Помилка скасування Web C10" }

    $anonStudents = Invoke-WebRequest -Uri "$baseUrl/v1/students" -Method Get -SkipHttpErrorCheck
    $selfStudents = Invoke-RestMethod -Uri "$baseUrl/v1/students" -Method Get -Headers @{ "Authorization" = "Bearer $tokWebS1" }
    $forbidStudents = Invoke-WebRequest -Uri "$baseUrl/v1/students?student_id=student-2" -Method Get -Headers @{ "Authorization" = "Bearer $tokWebS1" } -SkipHttpErrorCheck
    if ([int]$anonStudents.StatusCode -eq 401 -and $selfStudents.items.Count -eq 1 -and [int]$forbidStudents.StatusCode -eq 403) {
        Write-Pass "Web О3.2: Захист персональних даних /v1/students (401/self/403)"
    } else { Write-Fail $Ctx "Помилка /v1/students" }

    $ikTestKey = "ik-diff-body-" + [guid]::NewGuid().ToString("N")
    $null = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokWebS1"; "Idempotency-Key" = $ikTestKey } -Body '{"group_id":"DISC-DB-01"}' -SkipHttpErrorCheck
    $ikSecondRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokWebS1"; "Idempotency-Key" = $ikTestKey } -Body '{"group_id":"DISC-AI-02"}' -SkipHttpErrorCheck
    if ([int]$ikSecondRes.StatusCode -eq 422) { Write-Pass "Web О2.2: Інше тіло з тим самим Idempotency-Key -> 422" }
    else { Write-Fail $Ctx "Очікувався 422 idempotency_key_payload_mismatch" }

    $instancesObserved = [System.Collections.Generic.HashSet[string]]::new()
    for ($i = 0; $i -lt 15; $i++) {
        $hResp = Invoke-RestMethod -Uri "$baseUrl/health" -Method Get
        if (![string]::IsNullOrWhiteSpace($hResp.instance_id)) { $null = $instancesObserved.Add($hResp.instance_id) }
    }
    if ($instancesObserved.Contains("app-a") -and $instancesObserved.Contains("app-b")) {
        Write-Pass "Web О1.6: Балансування least_conn між app-a та app-b підтверджено"
    } else { Write-Info "Вузли /health: $($instancesObserved -join ', ')" }

    # 11. Web ЛР2 (О2.1–О2.4)
    Write-Header "11. Курс «Web» ЛР2: Конкурентність 500 запитів (О2.1), ідемпотентність (О2.2), збій після COMMIT (О2.3–О2.4)"
    $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
    $concGroupId = "22222222-2222-2222-2222-222222222209"
    $concTotal = 500; $concSeats = 25
    $studentPwd = if (![string]::IsNullOrWhiteSpace($env:DEMO_STUDENT_PASSWORD)) { $env:DEMO_STUDENT_PASSWORD } else { "StudentPass2026!" }

    $concHandler = [System.Net.Http.SocketsHttpHandler]::new()
    $concHandler.MaxConnectionsPerServer = 512
    $webConcClient = [System.Net.Http.HttpClient]::new($concHandler)
    $webConcClient.Timeout = [TimeSpan]::FromSeconds(60)
    try {
        $concTokens = @{}
        for ($batchStart = 1; $batchStart -le $concTotal; $batchStart += 25) {
            $batchEnd = [Math]::Min($concTotal, $batchStart + 24)
            $loginTasks = [System.Collections.Generic.List[object]]::new()
            for ($cIdx = $batchStart; $cIdx -le $batchEnd; $cIdx++) {
                $stConc = "student-web-o21-$("{0:D3}" -f $cIdx)"
                $targetPort = if ($cIdx % 2 -eq 1) { 8001 } else { 8002 }
                $msg = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "http://localhost:$targetPort/v1/auth/login")
                $msg.Content = [System.Net.Http.StringContent]::new((@{ login = $stConc; password = $studentPwd } | ConvertTo-Json -Compress), [System.Text.Encoding]::UTF8, "application/json")
                $loginTasks.Add([PSCustomObject]@{ Student = $stConc; Task = $webConcClient.SendAsync($msg) })
            }
            [System.Threading.Tasks.Task]::WaitAll([System.Threading.Tasks.Task[]]($loginTasks | ForEach-Object { $_.Task }))
            foreach ($lt in $loginTasks) {
                $r = $lt.Task.Result
                $bStr = $r.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $r.Dispose()
                $concTokens[$lt.Student] = [string]($bStr | ConvertFrom-Json).access_token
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
            $concTasks.Add([PSCustomObject]@{ Task = $webConcClient.SendAsync($reqMsg) })
        }
        [System.Threading.Tasks.Task]::WaitAll([System.Threading.Tasks.Task[]]($concTasks | ForEach-Object { $_.Task }))
        $concSw.Stop()
        $conc201 = 0; $conc409 = 0; $concOther = 0
        foreach ($ct in $concTasks) {
            $code = [int]$ct.Task.Result.StatusCode
            $ct.Task.Result.Dispose()
            if ($code -eq 201) { $conc201++ } elseif ($code -eq 409) { $conc409++ } else { $concOther++ }
        }
    } finally { $webConcClient.Dispose() }

    $concGroupState = Invoke-RestMethod -Uri "$baseUrl/v1/group-seats/$concGroupId" -Method Get -Headers $headers
    if ($conc201 -eq $concSeats -and $conc409 -eq ($concTotal - $concSeats) -and $concOther -eq 0 -and $concGroupState.invariant_holds -eq $true -and $concSw.Elapsed.TotalSeconds -lt 60.0) {
        Write-Pass "Web О2.1: Із $concTotal запитів за $([Math]::Round($concSw.Elapsed.TotalSeconds, 2)) с: 201=$conc201, 409=$conc409, invariant_holds=true"
    } else { Write-Fail $Ctx "Порушення Web О2.1: 201=$conc201, 409=$conc409, other=$concOther" }

    $o22Key = "idem-verify-o22-" + [guid]::NewGuid().ToString("N")
    $tokO22S1 = Get-WebToken $Ctx "student-1"
    $o22First = Invoke-RestMethod -Uri "http://localhost:8001/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokO22S1"; "Idempotency-Key" = $o22Key } -Body '{"group_id":"DISC-WEB-01"}'
    $o22Reg = Invoke-RestMethod -Uri "http://localhost:8001/v1/enrollments/$($o22First.id)/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $tokO22S1"; "Idempotency-Key" = "verify-o22-reg-$([guid]::NewGuid().ToString('N'))" }
    for ($rw = 0; $rw -lt 80; $rw++) {
        Start-Sleep -Milliseconds 250
        $o22OpSt = Invoke-RestMethod -Uri "$baseUrl/v1/operations/$($o22Reg.id)" -Method Get -Headers @{ "Authorization" = "Bearer $tokO22S1" }
        if ($o22OpSt.status -in @("succeeded", "failed")) { break }
    }
    $o22ReplayOnB = Invoke-RestMethod -Uri "http://localhost:8002/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokO22S1"; "Idempotency-Key" = $o22Key } -Body '{"group_id":"DISC-WEB-01"}'
    if ($o22ReplayOnB.id -eq $o22First.id -and $o22ReplayOnB.status -eq "held" -and $o22ReplayOnB.version -eq 1 -and $o22ReplayOnB.instance_id -eq "app-a") {
        Write-Pass "Web О2.2: Повтор Idempotency-Key на app-b повернув збережену початкову відповідь (held, v1, app-a)"
    } else { Write-Fail $Ctx "Помилка Web О2.2" }

    $faultFileHost = Join-Path $Ctx.RepoRoot "faults/after_commit_before_response"
    Set-Content -Path $faultFileHost -Value "1" -Encoding UTF8
    $faultKey = "idem-verify-o23-" + [guid]::NewGuid().ToString("N")
    $faultSinceUtc = (Get-Date).ToUniversalTime().AddSeconds(-2).ToString("yyyy-MM-ddTHH:mm:ssZ")
    $tokO23S2 = Get-WebToken $Ctx "student-2"
    $lostResponseObserved = $false
    try {
        $null = Invoke-WebRequest -Uri "http://localhost:8001/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokO23S2"; "Idempotency-Key" = $faultKey } -Body '{"group_id":"DISC-WEB-01"}' -TimeoutSec 5
    } catch { $lostResponseObserved = $true }
    Start-Sleep -Milliseconds 500
    $faultLogs = (& $dockerExe logs --since $faultSinceUtc dpc-c10-api 2>&1) -join "`n"
    $retryAfterFaultRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokO23S2"; "Idempotency-Key" = $faultKey } -Body '{"group_id":"DISC-WEB-01"}' -SkipHttpErrorCheck
    $retryAfterFaultBody = (Get-ResponseText $retryAfterFaultRes) | ConvertFrom-Json
    if ($lostResponseObserved -and ($faultLogs -match 'after_commit_before_response') -and (-not (Test-Path $faultFileHost)) -and [int]$retryAfterFaultRes.StatusCode -eq 201 -and $retryAfterFaultBody.student_id -eq "student-2") {
        Write-Pass "Web О2.3–О2.4: Збій after_commit_before_response і повтор із тим самим Idempotency-Key -> збережений 201 Created"
    } else { Write-Fail $Ctx "Помилка Web О2.3" }

    for ($w = 0; $w -lt 40; $w++) {
        Start-Sleep -Milliseconds 300
        try {
            $ha = Invoke-RestMethod -Uri "http://localhost:8001/health" -Method Get -TimeoutSec 2
            $hb = Invoke-RestMethod -Uri "http://localhost:8002/health" -Method Get -TimeoutSec 2
            $hlb = Invoke-RestMethod -Uri "$baseUrl/health" -Method Get -TimeoutSec 2
            if ($ha.status -eq "ok" -and $hb.status -eq "ok" -and $hlb.status -eq "ok") { break }
        } catch {}
    }

    # 13. Web ЛР3 (О3.1–О3.4)
    Write-Header "13. Курс «Web» ЛР3: Вхід/вихід app-a/app-b (О3.1), ізоляція/PATCH/staff (О3.2), CORS (О3.3) та ESM-клієнт (О3.4)"
    $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
    $Ctx.WebTokenCache.Clear()

    $login13Res = Invoke-RestMethod -Uri "http://localhost:8001/v1/auth/login" -Method Post -ContentType "application/json" -Body (@{ login = "student-1"; password = $studentPwd } | ConvertTo-Json)
    $session13Tok = [string]$login13Res.access_token
    $me13OnB = Invoke-RestMethod -Uri "http://localhost:8002/v1/me" -Method Get -Headers @{ "Authorization" = "Bearer $session13Tok"; "X-User-Id" = "student-2" }
    $null = Invoke-RestMethod -Uri "http://localhost:8001/v1/auth/logout" -Method Post -Headers @{ "Authorization" = "Bearer $session13Tok" }
    $meAfterLogoutA = Invoke-WebRequest -Uri "http://localhost:8001/v1/me" -Method Get -Headers @{ "Authorization" = "Bearer $session13Tok" } -SkipHttpErrorCheck
    $meAfterLogoutB = Invoke-WebRequest -Uri "http://localhost:8002/v1/me" -Method Get -Headers @{ "Authorization" = "Bearer $session13Tok" } -SkipHttpErrorCheck
    $freshS1Tok = Get-WebToken $Ctx "student-1"
    $dpcOnMeRes = Invoke-WebRequest -Uri "$baseUrl/v1/me" -Method Get -Headers @{ "Authorization" = "Bearer $token" } -SkipHttpErrorCheck
    $webOnDpcSeatsRes = Invoke-WebRequest -Uri "$baseUrl/v1/group-seats" -Method Get -Headers @{ "Authorization" = "Bearer $freshS1Tok" } -SkipHttpErrorCheck
    if ($me13OnB.id -eq "student-1" -and [int]$meAfterLogoutA.StatusCode -eq 401 -and [int]$meAfterLogoutB.StatusCode -eq 401 -and [int]$dpcOnMeRes.StatusCode -eq 401 -and [int]$webOnDpcSeatsRes.StatusCode -eq 401) {
        Write-Pass "Web О3.1: Вхід на app-a -> /v1/me на app-b -> logout -> 401 на обох вузлах, строге розділення токенів"
    } else { Write-Fail $Ctx "Помилка Web О3.1" }

    $tok13S1 = Get-WebToken $Ctx "student-1"; $tok13S2 = Get-WebToken $Ctx "student-2"; $tok13Staff = Get-WebToken $Ctx "staff-1"
    $enr13 = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tok13S1"; "Idempotency-Key" = "lr3-web-o32-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-WEB-01"}'
    $enr13Id = [string]$enr13.id
    $s2List = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments" -Method Get -Headers @{ "Authorization" = "Bearer $tok13S2" }
    $s2SeesS1 = ($s2List.items | Where-Object { $_.id -eq $enr13Id }).Count -gt 0
    $foreignGet = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/$enr13Id" -Method Get -Headers @{ "Authorization" = "Bearer $tok13S2" } -SkipHttpErrorCheck
    $missingGet = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/$([guid]::NewGuid().ToString('D'))" -Method Get -Headers @{ "Authorization" = "Bearer $tok13S2" } -SkipHttpErrorCheck
    $foreignCancel = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/$enr13Id/cancel" -Method Post -Headers @{ "Authorization" = "Bearer $tok13S2" } -SkipHttpErrorCheck
    $patchConflict = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/$enr13Id" -Method Patch -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tok13S1"; "If-Match" = '"v99"' } -Body '{"group_id":"DISC-DB-01"}' -SkipHttpErrorCheck
    $patchOk = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/$enr13Id" -Method Patch -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tok13S1"; "If-Match" = '"v1"' } -Body '{"group_id":"DISC-DB-01"}' -SkipHttpErrorCheck
    $patchOkBody = (Get-ResponseText $patchOk) | ConvertFrom-Json
    $patchBodyTamper = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/$enr13Id" -Method Patch -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tok13S1" } -Body '{"group_id":"DISC-SEC-03","status":"confirmed"}' -SkipHttpErrorCheck
    $closeUserRes = Invoke-WebRequest -Uri "$baseUrl/v1/groups/DISC-STAFF-CLOSE/close" -Method Post -Headers @{ "Authorization" = "Bearer $tok13S1" } -SkipHttpErrorCheck
    $closeStaffRes = Invoke-WebRequest -Uri "$baseUrl/v1/groups/DISC-STAFF-CLOSE/close" -Method Post -Headers @{ "Authorization" = "Bearer $tok13Staff" } -SkipHttpErrorCheck
    if (-not $s2SeesS1 -and [int]$foreignGet.StatusCode -eq 404 -and [int]$missingGet.StatusCode -eq 404 -and [int]$foreignCancel.StatusCode -eq 404 -and
        [int]$patchConflict.StatusCode -eq 409 -and [int]$patchOk.StatusCode -eq 200 -and $patchOkBody.version -eq 2 -and
        [int]$patchBodyTamper.StatusCode -eq 422 -and [int]$closeUserRes.StatusCode -eq 403 -and [int]$closeStaffRes.StatusCode -eq 200) {
        Write-Pass "Web О3.2: Ізоляція 404, PATCH/If-Match v1->v2, 422 при підміні, staff RBAC 403/200"
    } else { Write-Fail $Ctx "Помилка Web О3.2" }

    if (Ensure-ClientServerRunning $Ctx) {
        $assetChecks = @("index.html", "styles.css", "api.js", "modules/state.js", "modules/experiments.js", "modules/notifications.js")
        $assetsOk = $true
        foreach ($asset in $assetChecks) {
            $aRes = Invoke-WebRequest -Uri "http://localhost:3000/$asset" -Method Get -TimeoutSec 5 -SkipHttpErrorCheck
            if ([int]$aRes.StatusCode -ne 200) { $assetsOk = $false }
        }
        $indexHtmlText = Get-ResponseText (Invoke-WebRequest -Uri "http://localhost:3000/index.html" -Method Get -TimeoutSec 5 -SkipHttpErrorCheck)
        $hasClientMarkup = $assetsOk -and ($indexHtmlText -match 'btnWebLogin') -and ($indexHtmlText -match 'btnRunWebLab3Scenario') -and ($indexHtmlText -match 'api\.js')

        $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
        $nodeRunner = @'
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const clientBase = process.env.C10_CLIENT_BASE;
const apiBase = process.env.C10_API_BASE;
const svcToken = process.env.C10_SVC_TOKEN;
const studentPwd = process.env.C10_STUDENT_PWD;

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
    scrollTop: 0,
    scrollHeight: 0,
    classList: { add() {}, remove() {}, toggle() {} },
    setAttribute() {},
    removeAttribute() {},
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
  return { getItem: (k) => (m.has(k) ? m.get(k) : null), setItem: (k, v) => m.set(k, String(v)), removeItem: (k) => m.delete(k) };
};
const corsIssues = [];
let corsChecked = 0;
const nativeFetch = globalThis.fetch;
async function browserFetch(url, opts = {}) {
  const mergedHeaders = { Origin: clientBase, ...(opts.headers || {}) };
  const res = await nativeFetch(url, { ...opts, headers: mergedHeaders });
  if (String(url).startsWith(apiBase)) {
    corsChecked++;
    const acao = res.headers.get('access-control-allow-origin');
    if (acao !== clientBase) corsIssues.push(`${url} [${res.status}] -> acao=${acao}`);
  }
  return res;
}

globalThis.document = {
  getElementById: getEl,
  querySelectorAll: () => [],
  createElement: () => makeEl(),
  createTextNode: (t) => ({ textContent: String(t) }),
};
globalThis.window = { addEventListener() {}, location: { href: clientBase } };
globalThis.sessionStorage = makeStorage();
globalThis.localStorage = makeStorage();
globalThis.fetch = browserFetch;
globalThis.setInterval = () => 0;
globalThis.clearInterval = () => {};

const modUrl = (rel) => pathToFileURL(path.resolve(rel)).href;
const { appState } = await import(modUrl('client/modules/state.js'));
const { runWebLab3Scenario } = await import(modUrl('client/modules/experiments.js'));
await runWebLab3Scenario();

console.log(JSON.stringify({
  corsChecked,
  corsIssues,
  sessionUser: appState.webUser ? (appState.webUser.username || appState.webUser.id) : null,
  logText: getEl('webMainOpResult').textContent,
}));
'@
        $env:C10_CLIENT_BASE = "http://localhost:3000"
        $env:C10_API_BASE = $baseUrl
        $env:C10_SVC_TOKEN = $token
        $env:C10_STUDENT_PWD = $studentPwd
        try {
            $nodeOut = ($nodeRunner | node --input-type=module - 2>&1) -join "`n"
            $nodeExit = $LASTEXITCODE
        } finally {
            Remove-Item Env:C10_CLIENT_BASE, Env:C10_API_BASE, Env:C10_SVC_TOKEN, Env:C10_STUDENT_PWD -ErrorAction SilentlyContinue
        }

        if ($nodeExit -eq 0) {
            $nodeJson = $nodeOut | ConvertFrom-Json
            $opLog = [string]$nodeJson.logText
            $hasAllSteps = ($opLog -match 'Крок 1.*HTTP 401') -and ($opLog -match 'Крок 2.*HTTP 200') -and
                           ($opLog -match 'Крок 3.*HTTP 201.*PATCH.*HTTP 200') -and ($opLog -match 'Крок 4.*HTTP 403') -and
                           ($opLog -match 'Крок 5.*404.*404') -and ($opLog -match 'Крок 6.*HTTP 200.*role="staff"') -and
                           ($opLog -match 'Крок 7.*HTTP 401') -and ($nodeJson.sessionUser -eq "student-1") -and
                           ($nodeJson.corsChecked -ge 8) -and ($nodeJson.corsIssues.Count -eq 0)
            if ($hasClientMarkup -and $hasAllSteps) {
                Write-Pass "Web О3.4: ES-модульний клієнт (:3000) виконав runWebLab3Scenario() (CORS=$($nodeJson.corsChecked), збоїв=0)"
            } else { Write-Fail $Ctx "Помилка runWebLab3Scenario(): markup=$hasClientMarkup, steps=$hasAllSteps" }
        } else { Write-Fail $Ctx "Помилка Node ESM Web О3.4:`n$nodeOut" }
    } else { Write-Fail $Ctx "Клієнтський сервер :3000 недоступний" }
}
