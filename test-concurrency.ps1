param(
    [string]$BaseUrl = "http://localhost:5258",
    [int]$TotalTickets = 3,
    [int]$ConcurrentRequests = 15,
    [int]$WaitSeconds = 4
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  EventTicketSystem - Concurrency & Anti-Overbooking Test" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "Target API        : $BaseUrl"
Write-Host "Test Event Tickets: $TotalTickets"
Write-Host "Concurrent Requests: $ConcurrentRequests"
Write-Host ""

# 1. Kiem tra GET /health truoc khi chay
Write-Host "[1/4] Kiem tra suc khoe he thong (GET /health)..." -ForegroundColor Yellow
try {
    $health = Invoke-RestMethod -Uri "$BaseUrl/health" -Method Get -TimeoutSec 10
    Write-Host ("      Status={0} | Database={1} | RabbitMQ={2}" -f $health.status, $health.database, $health.rabbitmq) -ForegroundColor Green
    if ($health.status -ne "Healthy") {
        Write-Host "[FAIL] He thong chua Healthy. Vui long kiem tra PostgreSQL va RabbitMQ." -ForegroundColor Red
        exit 1
    }
}
catch {
    Write-Host "[FAIL] Khong the ket noi toi $BaseUrl/health. Hay chac chan TicketApi va ha tang Docker dang chay!" -ForegroundColor Red
    Write-Host "       Chi tiet: $($_.Exception.Message)" -ForegroundColor DarkRed
    exit 1
}

# 2. Tao 1 su kien test moi co TotalTickets = 3 (mac dinh)
Write-Host ""
Write-Host "[2/4] Tao su kien test moi (TotalTickets = $TotalTickets)..." -ForegroundColor Yellow
$eventPayload = @{
    name         = "Concurrency Load Test ($(Get-Date -Format 'HH:mm:ss'))"
    description  = "Su kien kiem thu dong thoi chong overbooking cho De tai 03"
    location     = "Distributed Test Lab"
    eventDate    = (Get-Date).AddDays(7).ToUniversalTime().ToString("o")
    totalTickets = $TotalTickets
} | ConvertTo-Json

$createdEvent = Invoke-RestMethod -Uri "$BaseUrl/events" -Method Post -ContentType "application/json" -Body $eventPayload
$eventId = $createdEvent.id
Write-Host "      Da tao EventId=$eventId | Name='$($createdEvent.name)' | Available=$($createdEvent.availableTickets)/$($createdEvent.totalTickets)" -ForegroundColor Green

# 3. Ban dong thoi 15 request POST /bookings (moi request dat 1 ve)
Write-Host ""
Write-Host "[3/4] Dang ban dong thoi $ConcurrentRequests request POST /bookings (1 ve/request)..." -ForegroundColor Yellow

Add-Type -AssemblyName System.Net.Http
$httpClient = [System.Net.Http.HttpClient]::new()
$httpClient.Timeout = [TimeSpan]::FromSeconds(30)

$requests = New-Object System.Collections.Generic.List[System.Net.Http.HttpRequestMessage]
$tasks = New-Object System.Collections.Generic.List[System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]]

try {
    for ($i = 1; $i -le $ConcurrentRequests; $i++) {
        $bodyJson = (@{
            eventId  = $eventId
            userId   = "loadtest-{0:D2}" -f $i
            quantity = 1
        } | ConvertTo-Json -Compress)

        $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$BaseUrl/bookings")
        $req.Content = [System.Net.Http.StringContent]::new($bodyJson, [System.Text.Encoding]::UTF8, "application/json")
        $req.Headers.Add("Idempotency-Key", [Guid]::NewGuid().ToString("N"))
        $req.Headers.Add("X-Correlation-Id", "conc-" + [Guid]::NewGuid().ToString("N").Substring(0, 12))

        $requests.Add($req)
        $tasks.Add($httpClient.SendAsync($req))
    }

    $responses = [System.Threading.Tasks.Task]::WhenAll($tasks.ToArray()).GetAwaiter().GetResult()

    $acceptedCount = 0
    $httpErrorCount = 0
    $bookingIds = New-Object System.Collections.Generic.List[string]

    foreach ($resp in $responses) {
        $code = [int]$resp.StatusCode
        $rawBody = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        if ($code -eq 202 -or $code -eq 200) {
            $acceptedCount++
            $parsed = $rawBody | ConvertFrom-Json
            if ($parsed.bookingId) {
                $bookingIds.Add([string]$parsed.bookingId)
            }
        }
        else {
            $httpErrorCount++
            Write-Host "      [WARN] Request tra ve HTTP $code : $rawBody" -ForegroundColor DarkYellow
        }
        $resp.Dispose()
    }
}
finally {
    foreach ($req in $requests) { $req.Dispose() }
}

Write-Host "      Da gui xong: HTTP 202 Accepted = $acceptedCount/$ConcurrentRequests | Loi HTTP = $httpErrorCount" -ForegroundColor Cyan

# 4. Cho 4 giay cho BookingWorker xu ly va in bang tong ket
Write-Host ""
Write-Host "[4/4] Dang cho $WaitSeconds giay de BookingWorker xu ly hang doi RabbitMQ..." -ForegroundColor Yellow
Start-Sleep -Seconds $WaitSeconds

$confirmedCount = 0
$rejectedCount = 0
$pendingCount = 0
$workerCounts = @{}

foreach ($bid in $bookingIds) {
    $detail = Invoke-RestMethod -Uri "$BaseUrl/bookings/$bid" -Method Get
    switch ($detail.status) {
        "Confirmed" { $confirmedCount++ }
        "Rejected"  { $rejectedCount++ }
        default     { $pendingCount++ }
    }

    $wName = if ($detail.processedByWorker) { [string]$detail.processedByWorker } else { "(chua xu ly)" }
    if (-not $workerCounts.ContainsKey($wName)) { $workerCounts[$wName] = 0 }
    $workerCounts[$wName]++
}

$eventAfter = Invoke-RestMethod -Uri "$BaseUrl/events/$eventId" -Method Get
$availableAfter = [int]$eventAfter.availableTickets
$sumCheck = $confirmedCount + $availableAfter

$httpClient.Dispose()

Write-Host ""
Write-Host "==================== BANG TONG KET ====================" -ForegroundColor White
$summary = @(
    [PSCustomObject]@{ ChiSo = "Event ID test"; GiaTri = $eventId }
    [PSCustomObject]@{ ChiSo = "Tong request dong thoi"; GiaTri = $ConcurrentRequests }
    [PSCustomObject]@{ ChiSo = "HTTP 202 Accepted"; GiaTri = $acceptedCount }
    [PSCustomObject]@{ ChiSo = "Don Confirmed"; GiaTri = $confirmedCount }
    [PSCustomObject]@{ ChiSo = "Don Rejected"; GiaTri = $rejectedCount }
    [PSCustomObject]@{ ChiSo = "Don Pending"; GiaTri = $pendingCount }
    [PSCustomObject]@{ ChiSo = "TotalTickets ban dau"; GiaTri = $TotalTickets }
    [PSCustomObject]@{ ChiSo = "AvailableTickets con lai"; GiaTri = $availableAfter }
    [PSCustomObject]@{ ChiSo = "Confirmed + AvailableTickets"; GiaTri = "$sumCheck / $TotalTickets" }
)
$summary | Format-Table -AutoSize

Write-Host "Phan bo theo Worker (Competing Consumers):" -ForegroundColor Cyan
foreach ($k in $workerCounts.Keys) {
    Write-Host ("  - {0}: {1} don" -f $k, $workerCounts[$k])
}
Write-Host "=======================================================" -ForegroundColor White

if ($availableAfter -lt 0) {
    Write-Host "[FAIL] PHAT HIEN OVERBOOKING: AvailableTickets = $availableAfter < 0!" -ForegroundColor Red
    exit 1
}

if ($pendingCount -gt 0) {
    Write-Host "[WARN] Van con $pendingCount don Pending sau $WaitSeconds giay. Hay dam bao BookingWorker dang chay." -ForegroundColor Yellow
    if ($sumCheck -gt $TotalTickets) {
        Write-Host "[FAIL] Confirmed + AvailableTickets ($sumCheck) vuot qua TotalTickets ($TotalTickets)!" -ForegroundColor Red
        exit 1
    }
    exit 2
}

if ($sumCheck -ne $TotalTickets) {
    Write-Host "[FAIL] Sai lech nhat quan: Confirmed ($confirmedCount) + Available ($availableAfter) != TotalTickets ($TotalTickets)" -ForegroundColor Red
    exit 1
}

Write-Host "[PASS] Khong co Overbooking! Confirmed ($confirmedCount) + AvailableTickets ($availableAfter) == TotalTickets ($TotalTickets)." -ForegroundColor Green
exit 0

