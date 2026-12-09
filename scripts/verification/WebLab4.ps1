function Invoke-WebLab4Checks($Ctx) {
    $baseUrl = $Ctx.BaseUrl
    $headers = $Ctx.Headers
    $dockerExe = $Ctx.DockerExe
    $token = $Ctx.Token
    $repoRoot = $Ctx.RepoRoot

    Write-Header "15. Курс «Web» ЛР4: Асинхронні операції, Outbox/Kafka, external-sim та збої (О4.1–О4.5)"
    Remove-Item (Join-Path $repoRoot "faults/*") -Exclude ".gitkeep" -Force -ErrorAction SilentlyContinue
    $env:ALLOW_TEST_OVERRIDES = "true"
    & $dockerExe compose up -d app-a app-b ray-worker ray-worker-2 | Out-Null
    & $dockerExe compose restart nginx | Out-Null
    Remove-Item Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue
    for ($w = 0; $w -lt 40; $w++) {
        Start-Sleep -Milliseconds 300
        try { if ((Invoke-RestMethod -Uri "$baseUrl/health" -Method Get -TimeoutSec 2).status -eq "ok") { break } } catch {}
    }

    $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
    $null = Invoke-RestMethod -Uri "http://127.0.0.1:8090/admin/reset" -Method Post
    $Ctx.WebTokenCache.Clear()

    function Get-SimKeyState([string]$simKey) {
        $effResp = Invoke-RestMethod -Uri "http://127.0.0.1:8090/effects?key=$simKey" -Method Get
        $entry = $effResp.effects.PSObject.Properties[$simKey].Value
        if ($null -eq $entry) { return @{ effects = 0; result = ""; reason = "" } }
        return @{ effects = [int]$entry.effects; result = [string]$entry.result; reason = [string]$entry.reason }
    }

    # 15.1 Web О4.1–О4.3 (детермінований успіх при SIM_REJECT_SHARE=0)
    $env:SIM_REJECT_SHARE = "0"
    & $dockerExe compose up -d --force-recreate external-sim | Out-Null
    Remove-Item Env:SIM_REJECT_SHARE -ErrorAction SilentlyContinue
    for ($esw = 0; $esw -lt 30; $esw++) {
        Start-Sleep -Milliseconds 250
        try { if ((Invoke-RestMethod -Uri "http://127.0.0.1:8090/health" -Method Get -TimeoutSec 2).status -eq "ok") { break } } catch {}
    }

    $w4TokS2 = Get-WebToken $Ctx "student-2"
    $w4SuccessStudent = "student-web-o21-490"
    $w4Tok = Get-WebToken $Ctx $w4SuccessStudent
    $candEnr = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $w4Tok"; "Idempotency-Key" = "lr4-enr-$w4SuccessStudent-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-WEB-01"}'
    $w4EnrId = [string]$candEnr.id

    $outboxPublished = $false
    for ($ow = 0; $ow -lt 25; $ow++) {
        Start-Sleep -Milliseconds 200
        $obCnt = ((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT COUNT(*) FROM outbox_events WHERE event_type = 'enrollment.created' AND entity_id = '$w4EnrId' AND published_at IS NOT NULL;") | Out-String).Trim()
        if ([int]$obCnt -ge 1) { $outboxPublished = $true; break }
    }
    if (-not $outboxPublished) { Write-Fail $Ctx "Web О4.1: outbox_events.published_at не заповнився" }

    $regKey15 = "lr4-reg-$w4SuccessStudent-$([guid]::NewGuid().ToString('N'))"
    $regRes15 = Invoke-WebRequest -Uri "http://localhost:8001/v1/enrollments/$w4EnrId/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $w4Tok"; "Idempotency-Key" = $regKey15 } -SkipHttpErrorCheck
    $regBody15 = (Get-ResponseText $regRes15) | ConvertFrom-Json
    $regLoc15 = [string]($regRes15.Headers["Location"] | Select-Object -First 1)
    $regRetryAfter15 = [string]($regRes15.Headers["Retry-After"] | Select-Object -First 1)
    $w4OpId = [string]$regBody15.id
    $regRepeat15 = Invoke-RestMethod -Uri "http://localhost:8002/v1/enrollments/$w4EnrId/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $w4Tok"; "Idempotency-Key" = $regKey15 }
    $foreignOp15 = Invoke-WebRequest -Uri "$baseUrl/v1/operations/$w4OpId" -Method Get -Headers @{ "Authorization" = "Bearer $w4TokS2" } -SkipHttpErrorCheck
    if ([int]$regRes15.StatusCode -ne 202 -or $regLoc15 -ne "/v1/operations/$w4OpId" -or [int]$regRetryAfter15 -lt 1 -or [string]$regRepeat15.id -ne $w4OpId -or [int]$foreignOp15.StatusCode -ne 404) {
        Write-Fail $Ctx "Помилка Web О4.1/О4.2"
    }

    $w4OpFinal = $null
    for ($ow = 0; $ow -lt 80; $ow++) {
        Start-Sleep -Milliseconds 250
        $w4OpFinal = Invoke-RestMethod -Uri "$baseUrl/v1/operations/$w4OpId" -Method Get -Headers @{ "Authorization" = "Bearer $w4Tok" }
        if ($w4OpFinal.status -in @("succeeded", "failed")) { break }
    }
    if ($null -ne $w4OpFinal -and $w4OpFinal.status -eq "succeeded") {
        $dpcJointChk = Invoke-RestMethod -Uri "http://localhost:8000/v1/enrollment-requests/$w4OpId" -Method Get -Headers $headers
        $enrFinal15 = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments/$w4EnrId" -Method Get -Headers @{ "Authorization" = "Bearer $w4Tok" }
        $dbCounts15 = ((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT (SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = '$w4EnrId')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE student_id = '$w4SuccessStudent' AND operation_id = '$w4OpId' AND kind = 'registration.succeeded')::text || '|' || (SELECT COUNT(*) FROM processed_messages)::text;") | Out-String).Trim()
        $sim15 = Get-SimKeyState $w4OpId
        if ($enrFinal15.status -eq "confirmed" -and $dpcJointChk.state -eq "done" -and $dpcJointChk.recorded_in_roster -eq $true -and $dbCounts15 -match '^1\|1\|([1-9]\d*)$' -and $sim15.effects -eq 1) {
            Write-Pass "Web О4.1–О4.3: Outbox->Kafka->external-sim->dpc-result(done, roster=true)->confirmed (op=$w4OpId, effects=1)"
        } else { Write-Fail $Ctx "Помилка Web О4.3: db='$dbCounts15', dpc=$($dpcJointChk.state)" }
    } else { Write-Fail $Ctx "Очікувався succeeded для Web О4.1–О4.3" }

    # Відновлення типової конфігурації external-sim (SIM_REJECT_SHARE=0.10) для дослідів 15.2
    & $dockerExe compose up -d --force-recreate external-sim | Out-Null
    for ($esw = 0; $esw -lt 30; $esw++) {
        Start-Sleep -Milliseconds 250
        try { if ((Invoke-RestMethod -Uri "http://127.0.0.1:8090/health" -Method Get -TimeoutSec 2).status -eq "ok") { break } } catch {}
    }

    function Invoke-WaitRegistration15([string]$studentLogin) {
        $tok = Get-WebToken $Ctx $studentLogin
        $enr = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tok"; "Idempotency-Key" = "lr4-e-$studentLogin-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-WEB-01"}'
        $op = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments/$($enr.id)/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $tok"; "Idempotency-Key" = "lr4-r-$studentLogin-$([guid]::NewGuid().ToString('N'))" }
        $opFinal = $null
        for ($w = 0; $w -lt 100; $w++) {
            Start-Sleep -Milliseconds 300
            $opFinal = Invoke-RestMethod -Uri "$baseUrl/v1/operations/$($op.id)" -Method Get -Headers @{ "Authorization" = "Bearer $tok" }
            if ($opFinal.status -in @("succeeded", "failed")) { break }
        }
        $simState = Get-SimKeyState $op.id
        $dbRow = ((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT (SELECT status FROM enrollment WHERE id = '$($enr.id)') || '|' || (SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = '$($enr.id)')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$($op.id)' AND kind = 'registration.succeeded')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$($op.id)' AND kind = 'registration.failed')::text;") | Out-String).Trim()
        return [pscustomobject]@{ enrId = $enr.id; opId = $op.id; status = [string]$opFinal.status; sim = $simState; db = $dbRow }
    }

    # 15.2.a 503
    $res503 = $null
    foreach ($st503 in @("student-web-o21-480", "student-web-o21-481", "student-web-o21-482", "student-web-o21-483", "student-web-o21-484", "student-web-o21-485")) {
        $null = Invoke-RestMethod -Uri "http://127.0.0.1:8090/admin/unavailable?seconds=3" -Method Post
        $cand503 = Invoke-WaitRegistration15 $st503
        if ($cand503.status -eq "succeeded") { $res503 = $cand503; break }
    }
    $ok503 = ($null -ne $res503) -and ($res503.sim.effects -eq 1) -and ($res503.db -eq "confirmed|1|1|0")

    $env:FAULTS = "on"; $env:ALLOW_TEST_OVERRIDES = "true"
    & $dockerExe compose up -d --force-recreate publisher worker | Out-Null
    Remove-Item Env:FAULTS, Env:ALLOW_TEST_OVERRIDES -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3

    # 15.2.b publisher_before_send
    $pubFlag = Join-Path $repoRoot "faults/publisher_before_send"
    $resPub = $null; $pubFaultOnRegReq = $false
    foreach ($stPub in @("student-web-o21-470", "student-web-o21-471", "student-web-o21-472", "student-web-o21-473", "student-web-o21-474", "student-web-o21-475")) {
        $tokPub = Get-WebToken $Ctx $stPub
        $enrPub = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokPub"; "Idempotency-Key" = "lr4-pub-e-$stPub-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-WEB-01"}'
        $enrPubId = [string]$enrPub.id
        for ($ow = 0; $ow -lt 25; $ow++) {
            Start-Sleep -Milliseconds 200
            $ecPub = ((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT COUNT(*) FROM outbox_events WHERE event_type = 'enrollment.created' AND entity_id = '$enrPubId' AND published_at IS NOT NULL;") | Out-String).Trim()
            if ([int]$ecPub -ge 1) { break }
        }
        Set-Content -Path $pubFlag -Value "1" -Encoding UTF8
        $pubSinceUtc = (Get-Date).ToUniversalTime().AddSeconds(-1).ToString("yyyy-MM-ddTHH:mm:ssZ")
        $opPub = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments/$enrPubId/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $tokPub"; "Idempotency-Key" = "lr4-pub-r-$stPub-$([guid]::NewGuid().ToString('N'))" }
        $opPubFinal = $null
        for ($w = 0; $w -lt 100; $w++) {
            Start-Sleep -Milliseconds 300
            $opPubFinal = Invoke-RestMethod -Uri "$baseUrl/v1/operations/$($opPub.id)" -Method Get -Headers @{ "Authorization" = "Bearer $tokPub" }
            if ($opPubFinal.status -in @("succeeded", "failed")) { break }
        }
        $regEvtId = ((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT event_id::text FROM outbox_events WHERE event_type = 'registration.requested' AND entity_id = '$enrPubId' LIMIT 1;") | Out-String).Trim()
        $pubLogs = (& $dockerExe compose logs --since $pubSinceUtc publisher 2>&1) -join "`n"
        $simPub = Get-SimKeyState $opPub.id
        $dbPub = ((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT (SELECT status FROM enrollment WHERE id = '$enrPubId') || '|' || (SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = '$enrPubId')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$($opPub.id)' AND kind = 'registration.succeeded')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$($opPub.id)' AND kind = 'registration.failed')::text;") | Out-String).Trim()
        if ($opPubFinal.status -eq "succeeded") {
            $pubFaultOnRegReq = ($pubLogs -match 'publisher_before_send') -and ($pubLogs -match [regex]::Escape($regEvtId)) -and (-not (Test-Path $pubFlag))
            $resPub = [pscustomobject]@{ status = $opPubFinal.status; sim = $simPub; db = $dbPub }
            break
        }
    }
    $okPub = $pubFaultOnRegReq -and ($null -ne $resPub) -and ($resPub.sim.effects -eq 1) -and ($resPub.db -eq "confirmed|1|1|0")

    # 15.2.c after_external_before_commit
    $extFlag = Join-Path $repoRoot "faults/after_external_before_commit"
    $resExt = $null; $extFaultOk = $false
    foreach ($stExt in @("student-web-o21-460", "student-web-o21-461", "student-web-o21-462", "student-web-o21-463", "student-web-o21-464", "student-web-o21-465")) {
        Set-Content -Path $extFlag -Value "1" -Encoding UTF8
        $extSinceUtc = (Get-Date).ToUniversalTime().AddSeconds(-1).ToString("yyyy-MM-ddTHH:mm:ssZ")
        $candExt = Invoke-WaitRegistration15 $stExt
        $extLogs = (& $dockerExe compose logs --since $extSinceUtc worker 2>&1) -join "`n"
        if ($candExt.status -eq "succeeded") {
            $extFaultOk = ($extLogs -match 'after_external_before_commit') -and ($extLogs -match [regex]::Escape($candExt.opId)) -and (-not (Test-Path $extFlag))
            $resExt = $candExt
            break
        }
    }
    $okExt = $extFaultOk -and ($null -ne $resExt) -and ($resExt.sim.effects -eq 1) -and ($resExt.db -eq "confirmed|1|1|0")

    Remove-Item (Join-Path $repoRoot "faults/*") -Exclude ".gitkeep" -Force -ErrorAction SilentlyContinue
    & $dockerExe compose up -d publisher worker | Out-Null
    Start-Sleep -Seconds 2

    # 15.2.d Предметна відмова
    $rejSample = $null
    foreach ($batchStart in @(410, 422, 434)) {
        $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
        $Ctx.WebTokenCache.Clear()
        $batchCandidates = @()
        for ($idx = $batchStart; $idx -lt ($batchStart + 12); $idx++) {
            $stName = "student-web-o21-$idx"
            $tokR = Get-WebToken $Ctx $stName
            $enrR = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $tokR"; "Idempotency-Key" = "lr4-rej-e-$idx-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-WEB-01"}'
            $opR = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments/$($enrR.id)/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $tokR"; "Idempotency-Key" = "lr4-rej-r-$idx-$([guid]::NewGuid().ToString('N'))" }
            $batchCandidates += [pscustomobject]@{ tok = $tokR; enrId = [string]$enrR.id; opId = [string]$opR.id }
        }
        for ($rw = 0; $rw -lt 80; $rw++) {
            Start-Sleep -Milliseconds 300
            $allDone = $true
            foreach ($bc in $batchCandidates) {
                $stObj = Invoke-RestMethod -Uri "$baseUrl/v1/operations/$($bc.opId)" -Method Get -Headers @{ "Authorization" = "Bearer $($bc.tok)" }
                if ($stObj.status -notin @("succeeded", "failed")) { $allDone = $false }
                elseif ($stObj.status -eq "failed" -and $null -eq $rejSample) {
                    $rejSim = Get-SimKeyState $bc.opId
                    $rejDb = ((& $dockerExe compose exec -e PGPASSWORD=dpc_password -T postgres psql -U dpc_user -d dpc_c10 -t -A -c "SELECT (SELECT status FROM enrollment WHERE id = '$($bc.enrId)') || '|' || (SELECT COUNT(*) FROM decanate_roster WHERE enrollment_id = '$($bc.enrId)')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$($bc.opId)' AND kind = 'registration.succeeded')::text || '|' || (SELECT COUNT(*) FROM notifications WHERE operation_id = '$($bc.opId)' AND kind = 'registration.failed')::text;") | Out-String).Trim()
                    $rejSample = [pscustomobject]@{ status = $stObj.status; sim = $rejSim; db = $rejDb }
                }
            }
            if ($allDone) { break }
        }
        if ($null -ne $rejSample) { break }
    }
    $okRej = ($null -ne $rejSample) -and ($rejSample.status -eq "failed") -and ($rejSample.sim.effects -eq 0) -and ($rejSample.sim.result -eq "rejected") -and ($rejSample.db -eq "held|0|0|1")
    if ($ok503 -and $okPub -and $okExt -and $okRej) {
        Write-Pass "Web О4.4: 503, збої publisher_before_send та after_external_before_commit (effects=1) і предметна відмова (failed, effects=0) підтверджені"
    } else { Write-Fail $Ctx "Помилка Web О4.4: 503=$ok503, pub=$okPub, ext=$okExt, rej=$okRej" }

    # 15.3 Web О4.5: ES-модульний клієнт runWebLab4Scenario()
    if (Ensure-ClientServerRunning $Ctx) {
        $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
        $studentPass15 = if (![string]::IsNullOrWhiteSpace($env:DEMO_STUDENT_PASSWORD)) { $env:DEMO_STUDENT_PASSWORD } else { "StudentPass2026!" }
        $nodeRunner15 = @'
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

const modUrl = pathToFileURL(path.resolve('client/modules/experiments.js')).href;
const { runWebLab4Scenario } = await import(modUrl);
await runWebLab4Scenario();

console.log(JSON.stringify({
  corsChecked,
  corsIssues,
  badgeText: getEl('webAsyncOpBadge').textContent,
  logText: getEl('webMainOpResult').textContent,
}));
'@
        $env:C10_CLIENT_BASE = "http://localhost:3000"; $env:C10_API_BASE = $baseUrl; $env:C10_SVC_TOKEN = $token; $env:C10_STUDENT_PWD = $studentPass15
        try {
            $nodeOut15 = ($nodeRunner15 | node --input-type=module - 2>&1) -join "`n"
            $nodeExit15 = $LASTEXITCODE
        } finally { Remove-Item Env:C10_CLIENT_BASE, Env:C10_API_BASE, Env:C10_SVC_TOKEN, Env:C10_STUDENT_PWD -ErrorAction SilentlyContinue }

        if ($nodeExit15 -eq 0) {
            $nodeJson15 = $nodeOut15 | ConvertFrom-Json
            if ($nodeJson15.corsIssues.Count -eq 0 -and $nodeJson15.logText -match 'Сценарій Web ЛР4 УСПІШНО ЗАВЕРШЕНО \(7/7 перевірок' -and ($nodeJson15.badgeText -match 'succeeded|failed')) {
                Write-Pass "Web О4.5: ES-модуль runWebLab4Scenario() виконано (7/7 перевірок, badge=$($nodeJson15.badgeText), CORS=$($nodeJson15.corsChecked))"
            } else { Write-Fail $Ctx "Помилка Web О4.5: badge=$($nodeJson15.badgeText)" }
        } else { Write-Fail $Ctx "Помилка Node ESM Web О4.5: $nodeOut15" }
    }
}
