function Invoke-JointScenarioChecks($Ctx) {
    $baseUrl = $Ctx.BaseUrl
    $dpcBaseUrl = $Ctx.DpcBaseUrl
    $headers = $Ctx.Headers
    $dockerExe = $Ctx.DockerExe

    Write-Header "15b. СПІЛЬНИЙ СЦЕНАРІЙ С10 (checks.yaml: Web + РПО 5/5 кроків та інваріант без скидання)"

    try {
        $env:SIM_REJECT_SHARE = "0"
        & $dockerExe compose up -d --force-recreate external-sim | Out-Null
        Remove-Item Env:SIM_REJECT_SHARE -ErrorAction SilentlyContinue
        for ($esw = 0; $esw -lt 30; $esw++) {
            Start-Sleep -Milliseconds 250
            try { if ((Invoke-RestMethod -Uri "http://127.0.0.1:8090/health" -Method Get -TimeoutSec 2).status -eq "ok") { break } } catch {}
        }

        $scTokS1 = Get-WebToken $Ctx "student-1"
        for ($scRun = 1; $scRun -le 2; $scRun++) {
            $null = Invoke-RestMethod -Uri "$baseUrl/v1/admin/reset?unsafeMode=false" -Method Post -Headers $headers
            $scEnrRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $scTokS1"; "Idempotency-Key" = "checks-sc-$scRun-e-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-AI-02"}' -SkipHttpErrorCheck
            $scEnrId = [string]((Get-ResponseText $scEnrRes) | ConvertFrom-Json).id
            $scRegRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments/$scEnrId/registrations" -Method Post -Headers @{ "Authorization" = "Bearer $scTokS1"; "Idempotency-Key" = "checks-sc-$scRun-r-$([guid]::NewGuid().ToString('N'))" } -SkipHttpErrorCheck
            $scOpId = [string]((Get-ResponseText $scRegRes) | ConvertFrom-Json).id
            $scOpSt = $null
            for ($ow = 0; $ow -lt 80; $ow++) {
                Start-Sleep -Milliseconds 250
                $scOpSt = Invoke-RestMethod -Uri "$baseUrl/v1/operations/$scOpId" -Method Get -Headers @{ "Authorization" = "Bearer $scTokS1" }
                if ($scOpSt.status -in @("succeeded", "failed")) { break }
            }
            $scDpc = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/enrollment-requests/$scOpId" -Method Get -Headers $headers
            $scEnrFinal = Invoke-RestMethod -Uri "$baseUrl/v1/enrollments/$scEnrId" -Method Get -Headers @{ "Authorization" = "Bearer $scTokS1" }
            if ([int]$scEnrRes.StatusCode -eq 201 -and [int]$scRegRes.StatusCode -eq 202 -and $scOpSt.status -eq "succeeded" -and $scDpc.state -eq "done" -and $scDpc.recorded_in_roster -eq $true -and $scEnrFinal.status -eq "confirmed") {
                Write-Pass "checks.yaml scenario (ізольований прогін $scRun/2 після reset): 201 -> 202 -> succeeded -> done/roster -> confirmed"
            } else {
                Write-Fail $Ctx "Помилка checks.yaml scenario ($scRun/2): enr=$([int]$scEnrRes.StatusCode), op=$($scOpSt.status), dpc=$($scDpc.state)"
            }
        }

        $scDupRes = Invoke-WebRequest -Uri "$baseUrl/v1/enrollments" -Method Post -Headers @{ "Content-Type" = "application/json"; "Authorization" = "Bearer $scTokS1"; "Idempotency-Key" = "checks-sc-dup-$([guid]::NewGuid().ToString('N'))" } -Body '{"group_id":"DISC-AI-02"}' -SkipHttpErrorCheck
        $scDupBody = (Get-ResponseText $scDupRes) | ConvertFrom-Json
        if ([int]$scDupRes.StatusCode -eq 409 -and $scDupBody.error_code -eq "duplicate_discipline_enrollment") {
            Write-Pass "Інваріант С10 без скидання: повторний запис student-1 на DISC-AI-02 -> HTTP 409 (duplicate_discipline_enrollment)"
        } else {
            Write-Fail $Ctx "Очікувався 409 duplicate_discipline_enrollment: status=$([int]$scDupRes.StatusCode)"
        }
    } finally {
        Remove-Item Env:SIM_REJECT_SHARE -ErrorAction SilentlyContinue
        & $dockerExe compose up -d --force-recreate external-sim | Out-Null
        for ($esw = 0; $esw -lt 30; $esw++) {
            Start-Sleep -Milliseconds 250
            try { if ((Invoke-RestMethod -Uri "http://127.0.0.1:8090/health" -Method Get -TimeoutSec 2).status -eq "ok") { break } } catch {}
        }
    }
}
