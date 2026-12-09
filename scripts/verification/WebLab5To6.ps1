function Invoke-WebLab5To6Checks($Ctx) {
    $baseUrl = $Ctx.BaseUrl
    $dockerExe = $Ctx.DockerExe
    $pythonExe = $Ctx.PythonExe

    Write-Header "17. ВЕРИФІКАЦІЯ WEB ЛР5 (О5.1–О5.4) ТА WEB ЛР6 (О6.1–О6.4) У РОБОЧОМУ РЕЖИМІ"
    $readyUrls = @("http://localhost:8001/ready", "http://localhost:8002/ready", "http://localhost:8091/ready", "http://localhost:8092/ready")
    $allReady = $true
    foreach ($ru in $readyUrls) {
        $rRes = Invoke-WebRequest -Uri $ru -Method Get -TimeoutSec 3 -SkipHttpErrorCheck
        if ([int]$rRes.StatusCode -ne 200) { $allReady = $false }
    }
    if ($allReady) {
        Write-Pass "Web О6.3: Усі 4 маршрути готовності GET /ready (app-a, app-b, gateway-a, gateway-b) -> HTTP 200"
    } else { Write-Fail $Ctx "Помилка GET /ready на одному з екземплярів" }

    $Ctx.WebTokenCache.Clear()
    $tokLr5 = Get-WebToken $Ctx "student-lr5-1"
    $tokStaffLr5 = Get-WebToken $Ctx "staff-1"
    $wsTicketObj = Invoke-RestMethod -Uri "$baseUrl/v1/ws-tickets" -Method Post -Headers @{ "Authorization" = "Bearer $tokLr5" }
    $badOriginHttp = Invoke-WebRequest -Uri "http://localhost:8091/v1/ws?ticket=$($wsTicketObj.ticket)" -Method Get -Headers @{ "Connection" = "Upgrade"; "Upgrade" = "websocket"; "Sec-WebSocket-Version" = "13"; "Sec-WebSocket-Key" = "dGhlIHNhbXBsZSBub25jZQ=="; "Origin" = "http://evil.example" } -SkipHttpErrorCheck
    $missingTktHttp = Invoke-WebRequest -Uri "http://localhost:8091/v1/ws" -Method Get -Headers @{ "Connection" = "Upgrade"; "Upgrade" = "websocket"; "Sec-WebSocket-Version" = "13"; "Sec-WebSocket-Key" = "dGhlIHNhbXBsZSBub25jZQ=="; "Origin" = "http://localhost:8081" } -SkipHttpErrorCheck
    if ($wsTicketObj.ticket -match '^wst_' -and [int]$badOriginHttp.StatusCode -eq 403 -and [int]$missingTktHttp.StatusCode -eq 403) {
        Write-Pass "Web О5.1: Одноразовий квиток POST /v1/ws-tickets видано; чужий Origin та порожній квиток -> 403"
    } else { Write-Fail $Ctx "Помилка Web О5.1 безпеки WebSocket" }

    $null = Invoke-RestMethod -Uri "$baseUrl/v1/groups/DISC-LR5-LOWSEATS/watch" -Method Post -Headers @{ "Authorization" = "Bearer $tokLr5" }
    $null = Invoke-RestMethod -Uri "$baseUrl/v1/groups/DISC-LR5-LOWSEATS/close" -Method Post -Headers @{ "Authorization" = "Bearer $tokStaffLr5"; "Content-Type" = "application/json" } -Body '{"reason":"verify_all O5.2"}'
    $headBeforeLr5 = [int64](Invoke-RestMethod -Uri "$baseUrl/v1/me/notifications/head" -Method Get -Headers @{ "Authorization" = "Bearer $tokLr5" }).position

    $wsVerify = [System.Net.WebSockets.ClientWebSocket]::new()
    $wsVerify.Options.SetRequestHeader("Origin", "http://localhost:8081")
    $wsCts = [System.Threading.CancellationTokenSource]::new(10000)
    $null = $wsVerify.ConnectAsync([Uri]"ws://localhost:8080/v1/ws?ticket=$($wsTicketObj.ticket)", $wsCts.Token).GetAwaiter().GetResult()
    $wsBuf = New-Object byte[] 16384
    $helloRecv = $wsVerify.ReceiveAsync([System.ArraySegment[byte]]::new($wsBuf), $wsCts.Token).GetAwaiter().GetResult()
    $helloObj = ([System.Text.Encoding]::UTF8.GetString($wsBuf, 0, $helloRecv.Count)) | ConvertFrom-Json

    $null = Invoke-RestMethod -Uri "$baseUrl/v1/groups/DISC-LR5-LOWSEATS/open" -Method Post -Headers @{ "Authorization" = "Bearer $tokStaffLr5" }
    $notifRecv = $wsVerify.ReceiveAsync([System.ArraySegment[byte]]::new($wsBuf), $wsCts.Token).GetAwaiter().GetResult()
    $notifObj = ([System.Text.Encoding]::UTF8.GetString($wsBuf, 0, $notifRecv.Count)) | ConvertFrom-Json
    try { $null = $wsVerify.CloseAsync([System.Net.WebSockets.WebSocketCloseStatus]::NormalClosure, "ok", [System.Threading.CancellationToken]::None).GetAwaiter().GetResult() } catch {}
    $wsVerify.Dispose()

    $feedRes = (Invoke-RestMethod -Uri "$baseUrl/v1/me/notifications?after=$headBeforeLr5&limit=50" -Method Get -Headers @{ "Authorization" = "Bearer $tokLr5" }).items
    if ($helloObj.type -eq "hello" -and $notifObj.kind -eq "group.enrollment_opened" -and $feedRes.Count -ge 1 -and [int64]$feedRes[-1].position -eq ([int64]$headBeforeLr5 + $feedRes.Count)) {
        Write-Pass "Web О5.2–О5.3: WebSocket через Nginx ($($helloObj.gateway)) доставив '$($notifObj.kind)'; стрічка без пропусків (after=$headBeforeLr5 -> $($feedRes[-1].position))"
    } else { Write-Fail $Ctx "Помилка Web О5.2–О5.3" }

    # Web О5.3–О5.4: Відключення gateway-a, подія за відсутності шлюзу, перепідключення на gateway-b та дочитування пропущених сповіщень
    $wsGwA = $null
    $wsGwB = $null
    try {
        $null = Invoke-RestMethod -Uri "$baseUrl/v1/groups/DISC-LR5-LOWSEATS/close" -Method Post -Headers @{ "Authorization" = "Bearer $tokStaffLr5"; "Content-Type" = "application/json" } -Body '{"reason":"verify_all O5.4 failover"}'
        $posBeforeDisconnect = [int64](Invoke-RestMethod -Uri "$baseUrl/v1/me/notifications/head" -Method Get -Headers @{ "Authorization" = "Bearer $tokLr5" }).position
        $tktA = (Invoke-RestMethod -Uri "$baseUrl/v1/ws-tickets" -Method Post -Headers @{ "Authorization" = "Bearer $tokLr5" }).ticket

        $wsGwA = [System.Net.WebSockets.ClientWebSocket]::new()
        $wsGwA.Options.SetRequestHeader("Origin", "http://localhost:8081")
        $ctsA = [System.Threading.CancellationTokenSource]::new(15000)
        $null = $wsGwA.ConnectAsync([Uri]"ws://localhost:8091/v1/ws?ticket=$tktA", $ctsA.Token).GetAwaiter().GetResult()
        $helloARes = $wsGwA.ReceiveAsync([System.ArraySegment[byte]]::new($wsBuf), $ctsA.Token).GetAwaiter().GetResult()
        $helloA = ([System.Text.Encoding]::UTF8.GetString($wsBuf, 0, $helloARes.Count)) | ConvertFrom-Json

        # Зупиняємо gateway-a та чекаємо закриття активного сокета (очікується 1012 ServiceRestart або Close)
        & $dockerExe compose stop gateway-a | Out-Null
        $closeFrameReceived = $false
        $closeStatusCode = 0
        try {
            $closeRes = $wsGwA.ReceiveAsync([System.ArraySegment[byte]]::new($wsBuf), $ctsA.Token).GetAwaiter().GetResult()
            if ($closeRes.MessageType -eq [System.Net.WebSockets.WebSocketMessageType]::Close) {
                $closeFrameReceived = $true
                if ($null -ne $closeRes.CloseStatus) { $closeStatusCode = [int]$closeRes.CloseStatus }
            }
        } catch {
            $closeFrameReceived = $true
        }

        # Генеруємо нове сповіщення поки gateway-a зупинено, а працює gateway-b
        $null = Invoke-RestMethod -Uri "$baseUrl/v1/groups/DISC-LR5-LOWSEATS/open" -Method Post -Headers @{ "Authorization" = "Bearer $tokStaffLr5" }
        Start-Sleep -Milliseconds 600

        # Підключаємось через Nginx (має потрапити на живий gateway-b) і дочитуємо пропущені позиції
        $tktB = (Invoke-RestMethod -Uri "$baseUrl/v1/ws-tickets" -Method Post -Headers @{ "Authorization" = "Bearer $tokLr5" }).ticket
        $wsGwB = [System.Net.WebSockets.ClientWebSocket]::new()
        $wsGwB.Options.SetRequestHeader("Origin", "http://localhost:8081")
        $ctsB = [System.Threading.CancellationTokenSource]::new(15000)
        $null = $wsGwB.ConnectAsync([Uri]"ws://localhost:8080/v1/ws?ticket=$tktB", $ctsB.Token).GetAwaiter().GetResult()
        $helloBRes = $wsGwB.ReceiveAsync([System.ArraySegment[byte]]::new($wsBuf), $ctsB.Token).GetAwaiter().GetResult()
        $helloB = ([System.Text.Encoding]::UTF8.GetString($wsBuf, 0, $helloBRes.Count)) | ConvertFrom-Json

        $missedFeed = (Invoke-RestMethod -Uri "$baseUrl/v1/me/notifications?after=$posBeforeDisconnect&limit=50" -Method Get -Headers @{ "Authorization" = "Bearer $tokLr5" }).items
        $headAfterFailover = [int64](Invoke-RestMethod -Uri "$baseUrl/v1/me/notifications/head" -Method Get -Headers @{ "Authorization" = "Bearer $tokLr5" }).position

        if ($helloA.gateway -eq "gateway-a" -and $closeFrameReceived -and $helloB.gateway -eq "gateway-b" -and
            $missedFeed.Count -ge 1 -and [int64]$missedFeed[0].position -eq ($posBeforeDisconnect + 1) -and
            [int64]$missedFeed[-1].position -eq $headAfterFailover) {
            Write-Pass "Web О5.3–О5.4: Відключення gateway-a (close=$closeStatusCode), перепідключення через Nginx на gateway-b та дочитування пропущених ($posBeforeDisconnect -> $headAfterFailover, items=$($missedFeed.Count)) без втрат"
        } else {
            Write-Fail $Ctx "Помилка Web О5.3–О5.4 failover: gwA=$($helloA.gateway), close=$closeFrameReceived/$closeStatusCode, gwB=$($helloB.gateway), missed=$($missedFeed.Count), head=$headAfterFailover"
        }
    } finally {
        if ($null -ne $wsGwA) { try { $wsGwA.Dispose() } catch {} }
        if ($null -ne $wsGwB) { try { $wsGwB.Dispose() } catch {} }
        try { $null = Invoke-RestMethod -Uri "$baseUrl/v1/groups/DISC-LR5-LOWSEATS/watch" -Method Delete -Headers @{ "Authorization" = "Bearer $tokLr5" } } catch {}
        & $dockerExe compose up -d gateway-a | Out-Null
        for ($gwWait = 0; $gwWait -lt 40; $gwWait++) {
            Start-Sleep -Milliseconds 300
            try {
                if ([int](Invoke-WebRequest -Uri "http://localhost:8091/ready" -Method Get -TimeoutSec 2 -SkipHttpErrorCheck).StatusCode -eq 200) { break }
            } catch {}
        }
    }

    $featRes = Invoke-RestMethod -Uri "$baseUrl/v1/features" -Method Get
    $tokLr6 = Get-WebToken $Ctx "student-lr6-10"
    $scCreated = Invoke-RestMethod -Uri "$baseUrl/v1/second-choices" -Method Post -Headers @{ "Authorization" = "Bearer $tokLr6"; "Idempotency-Key" = "verify-sc-$([guid]::NewGuid().ToString('N'))"; "Content-Type" = "application/json" } -Body '{"primary_group_id":"DISC-LR6-PRIM-OPEN","second_choice_group_id":"DISC-LR6-SEC-OPEN"}'
    $scCanceled = Invoke-RestMethod -Uri "$baseUrl/v1/second-choices/$($scCreated.id)/cancel" -Method Post -Headers @{ "Authorization" = "Bearer $tokLr6" }
    $v1ReplayOut = (& $pythonExe -c "import json,urllib.request,uuid; b='http://localhost:8080'; rq=lambda m,p,d=None,h=None:(lambda r:(r.status,dict(r.headers),json.loads(r.read().decode())))(urllib.request.urlopen(urllib.request.Request(b+p,data=json.dumps(d).encode() if d is not None else None,headers={**(h or {}),**({'Content-Type':'application/json'} if d is not None else {})},method=m),timeout=10)); t=rq('POST','/v1/auth/login',{'login':'student-lr6-10','password':'StudentPass2026!'})[2]['access_token']; st=json.load(open('docs/client-v1.json',encoding='utf-8'))['steps']; ids={}; ks={}; ets={}; res=[]; [((ids.__setitem__(s['save'], x[2]['id']) if s.get('save') else None), ets.__setitem__(s['name'], x[1].get('ETag') or x[1].get('etag','')), res.append(x[0])) for s in st for p in [s['path'].format(**ids)] for k in [ks.setdefault(s['name'],'va-'+str(uuid.uuid4())) if s.get('idempotent') else ks.get(s.get('same_key_as',''),'')] for x in [rq(s['method'],p,s.get('body'),{k1:v1 for k1,v1 in [('Authorization','Bearer '+t),('Idempotency-Key',k if (s.get('idempotent') or s.get('same_key_as')) else ''),('If-Match',ets.get(s.get('if_match_from',''),''))] if v1})]]; print(res)" 2>&1) -join ""
    if ($featRes.second_choice_enabled -eq $true -and $scCanceled.status -eq "cancelled" -and $v1ReplayOut -eq "[200, 200, 201, 201, 200, 200, 200]") {
        Write-Pass "Web О6.1–О6.2: SECOND_CHOICE_ENABLED=true, створення/скасування 2-го вибору та replay docs/client-v1.json: $v1ReplayOut"
    } else { Write-Fail $Ctx "Помилка Web О6.1–О6.2: feat=$($featRes.second_choice_enabled), replay=$v1ReplayOut" }
}
