function Invoke-DpcLab6Checks($Ctx) {
    $dpcBaseUrl = $Ctx.DpcBaseUrl
    $headers = $Ctx.Headers

    Write-Header "19. ВЕРИФІКАЦІЯ РПО ЛР6 (О6.1–О6.3): ETCD-КООРДИНАТОР, /v1/history/check ТА SANDBOX GUARD"
    $coordStatus = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/coordinator" -Method Get -Headers $headers
    $histCheck = Invoke-RestMethod -Uri "$dpcBaseUrl/v1/history/check" -Method Get -Headers $headers
    $sandboxGuardRes = Invoke-WebRequest -Uri "$dpcBaseUrl/v1/internal/coordinator/sandbox/reset" -Method Post -Headers $headers -SkipHttpErrorCheck

    if ($coordStatus.owner -in @("coordinator-a", "coordinator-b") -and
        [int64]$coordStatus.generation -gt 0 -and
        $histCheck.ok -eq $true -and
        $histCheck.violations.Count -eq 0 -and
        [int]$sandboxGuardRes.StatusCode -eq 403) {
        Write-Pass "РПО О6.1–О6.3: Координатор active (owner=$($coordStatus.owner), gen=$($coordStatus.generation)), /v1/history/check ok=true (violations=0), sandbox-reset захищено (403 при ALLOW_TEST_OVERRIDES=false)"
    } else {
        Write-Fail $Ctx "Помилка РПО О6.1–О6.3: owner=$($coordStatus.owner), gen=$($coordStatus.generation), ok=$($histCheck.ok), sandbox=$([int]$sandboxGuardRes.StatusCode)"
    }
}
