<#
.SYNOPSIS
    Відтворювана перевірка Web О6.4: zero-downtime rolling update під конкурентним HTTP-навантаженням.
#>

param(
    [string]$BaseUrl = "http://localhost:8080",
    [string[]]$Services = @("app-a", "app-b"),
    [int]$Workers = 4,
    [switch]$Rebuild
)

$ErrorActionPreference = "Stop"
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = $utf8NoBom
$OutputEncoding = $utf8NoBom

$RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Push-Location $RepoRoot

. (Join-Path $RepoRoot "scripts/verification/Common.ps1")

$baseTrim = $BaseUrl.TrimEnd('/')
$stopFlag = Join-Path ([System.IO.Path]::GetTempPath()) "c10-rollout-stop-$([guid]::NewGuid().ToString('N')).flag"
$loadJob = $null

try {
    Write-Header "ВЕБ О6.4: ROLLING UPDATE ($($Services -join ', ')) ПІД $Workers-ПОТОКОВИМ НАВАНТАЖЕННЯМ"

    $studentPwd = if (![string]::IsNullOrWhiteSpace($env:DEMO_STUDENT_PASSWORD)) { $env:DEMO_STUDENT_PASSWORD } else { "StudentPass2026!" }
    $tokens = @()
    for ($i = 0; $i -lt $Workers; $i++) {
        $login = "student-web-conc-$("{0:D2}" -f (51 + $i))"
        $resp = Invoke-RestMethod -Uri "$baseTrim/v1/auth/login" -Method Post -ContentType "application/json" -Body (@{ login = $login; password = $studentPwd } | ConvertTo-Json)
        $tokens += [string]$resp.access_token
    }

    Write-Info "Запуск $Workers фонових клієнтських потоків (GET /v1/disciplines, /v1/me + POST/cancel /v1/enrollments)..."
    $loadJob = 0..($Workers - 1) | ForEach-Object -Parallel {
        $idx = $_
        $tok = ($using:tokens)[$idx]
        $url = $using:baseTrim
        $flagPath = $using:stopFlag
        $http = [System.Net.Http.HttpClient]::new()
        $http.Timeout = [TimeSpan]::FromSeconds(8)
        $http.DefaultRequestHeaders.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new("Bearer", $tok)

        $total = 0; $ok2xx = 0; $c4xx = 0; $s5xx = 0; $netErr = 0

        function Track-Resp([System.Net.Http.HttpResponseMessage]$r, [ref]$t, [ref]$ok, [ref]$e4, [ref]$e5) {
            $t.Value++
            $sc = [int]$r.StatusCode
            if ($sc -ge 200 -and $sc -lt 300) { $ok.Value++ }
            elseif ($sc -ge 400 -and $sc -lt 500) { $e4.Value++ }
            elseif ($sc -ge 500) { $e5.Value++ }
            $r.Dispose()
        }

        try {
            while (-not (Test-Path $flagPath)) {
                try {
                    $r1 = $http.GetAsync("$url/v1/disciplines?limit=10").GetAwaiter().GetResult()
                    Track-Resp $r1 ([ref]$total) ([ref]$ok2xx) ([ref]$c4xx) ([ref]$s5xx)

                    $r2 = $http.GetAsync("$url/v1/me").GetAwaiter().GetResult()
                    Track-Resp $r2 ([ref]$total) ([ref]$ok2xx) ([ref]$c4xx) ([ref]$s5xx)

                    $postMsg = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$url/v1/enrollments")
                    $postMsg.Headers.Add("Idempotency-Key", "rollout-$idx-$([guid]::NewGuid().ToString('N'))")
                    $postMsg.Content = [System.Net.Http.StringContent]::new('{"group_id":"DISC-WEB-01"}', [System.Text.Encoding]::UTF8, "application/json")
                    $r3 = $http.SendAsync($postMsg).GetAwaiter().GetResult()
                    $sc3 = [int]$r3.StatusCode
                    $body3 = $r3.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                    Track-Resp $r3 ([ref]$total) ([ref]$ok2xx) ([ref]$c4xx) ([ref]$s5xx)

                    if ($sc3 -eq 201) {
                        $enrId = ($body3 | ConvertFrom-Json).id
                        $r4 = $http.PostAsync("$url/v1/enrollments/$enrId/cancel", $null).GetAwaiter().GetResult()
                        Track-Resp $r4 ([ref]$total) ([ref]$ok2xx) ([ref]$c4xx) ([ref]$s5xx)
                    }
                } catch {
                    $total++
                    $netErr++
                }
                [System.Threading.Thread]::Sleep(15)
            }
        } finally {
            $http.Dispose()
        }
        [pscustomobject]@{ Total = $total; Ok2xx = $ok2xx; Client4xx = $c4xx; Server5xx = $s5xx; NetErr = $netErr }
    } -ThrottleLimit $Workers -AsJob

    Start-Sleep -Milliseconds 600
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $rollArgs = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", (Join-Path $RepoRoot "tools/rolling-update.ps1"))
    if (-not $Rebuild) { $rollArgs += "-SkipBuild" }
    $rollArgs += $Services
    & pwsh @rollArgs
    if ($LASTEXITCODE -ne 0) { throw "tools/rolling-update.ps1 завершився з кодом $LASTEXITCODE" }
    $sw.Stop()

    Set-Content -Path $stopFlag -Value "1" -Encoding UTF8
    $null = Wait-Job $loadJob
    $stats = Receive-Job $loadJob
    Remove-Job $loadJob
    $loadJob = $null

    $tot = [int](($stats | Measure-Object -Property Total -Sum).Sum)
    $ok2 = [int](($stats | Measure-Object -Property Ok2xx -Sum).Sum)
    $e4 = [int](($stats | Measure-Object -Property Client4xx -Sum).Sum)
    $e5 = [int](($stats | Measure-Object -Property Server5xx -Sum).Sum)
    $net = [int](($stats | Measure-Object -Property NetErr -Sum).Sum)
    $techErr = $e4 + $e5 + $net
    $errPct = if ($tot -gt 0) { [Math]::Round(($techErr * 100.0) / $tot, 4) } else { 100.0 }
    $durSec = [Math]::Round($sw.Elapsed.TotalSeconds, 3)

    Write-Info "Результат Web О6.4: duration=${durSec}s, total=$tot, 2xx=$ok2, 4xx=$e4, 5xx=$e5, net_errors=$net, technical_error_rate=${errPct}%"
    if ($tot -gt 0 -and $errPct -le 0.5) {
        Write-Pass "Web О6.4: Rolling update ($($Services -join ' -> ')) під навантаженням пройдено за $durSec с: $ok2/$tot успіхів, помилок=$errPct% (<= 0.5%)"
    } else {
        Write-Host "  [FAIL] Web О6.4: Перевищено допустимий рівень помилок або нульовий трафік (total=$tot, errPct=$errPct%)" -ForegroundColor Red
        exit 1
    }
} finally {
    Set-Content -Path $stopFlag -Value "1" -Encoding UTF8 -ErrorAction SilentlyContinue
    if ($null -ne $loadJob) {
        try { $null = Wait-Job $loadJob -Timeout 10; Remove-Job $loadJob -Force -ErrorAction SilentlyContinue } catch {}
    }
    Remove-Item $stopFlag -Force -ErrorAction SilentlyContinue
    Pop-Location
}
