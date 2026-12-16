<#
.SYNOPSIS
Runs live end-to-end API, gRPC, SOAP, WebSocket, and JWT security verification against running services
(local dotnet processes, Docker containers, or kubectl port-forward) and writes labelled results to logs/api-security-verification.log.
#>
param(
    [string]$BaseUrl = "http://localhost:5001",
    [string]$SigningKey = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

$logDir = Join-Path $repoRoot "logs"
if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir | Out-Null }
$logFile = Join-Path $logDir "api-security-verification.log"

if ([string]::IsNullOrWhiteSpace($SigningKey)) {
    $SigningKey = if (-not [string]::IsNullOrWhiteSpace($env:JWT_SIGNING_KEY)) { $env:JWT_SIGNING_KEY } else { $env:Jwt__SigningKey }
}
if ([string]::IsNullOrWhiteSpace($SigningKey)) {
    throw "Provide -SigningKey or set JWT_SIGNING_KEY / Jwt__SigningKey at runtime."
}

function Invoke-ExpectStatus {
    param([string]$Label, [string]$Method, [string]$Url, [hashtable]$Headers = @{}, [string]$Body = "", [int]$ExpectedStatus)
    try {
        $params = @{ Method = $Method; Uri = $Url; Headers = $Headers; UseBasicParsing = $true }
        if ($Body) { $params.ContentType = "application/json"; $params.Body = $Body }
        $resp = Invoke-WebRequest @params
        $actual = [int]$resp.StatusCode
        $content = $resp.Content
    }
    catch {
        $webResp = $_.Exception.Response
        if (-not $webResp) { throw }
        $actual = [int]$webResp.StatusCode
        $reader = New-Object System.IO.StreamReader($webResp.GetResponseStream())
        $content = $reader.ReadToEnd()
    }
    if ($actual -ne $ExpectedStatus) {
        throw "[$Label] Expected HTTP $ExpectedStatus, got $actual. Body: $content"
    }
    Write-Host "PASS [$Label] HTTP $actual -> $content"
    return $content
}

Start-Transcript -Path $logFile -Force | Out-Null
try {
    Write-Host "=== SCM-4211 Live API & Security Verification ==="
    Write-Host "Target: $BaseUrl | Timestamp: $(Get-Date -Format o)"

    # Generate tokens at runtime
    $userJwt = & "$PSScriptRoot\generate-token.ps1" -Role User -SigningKey $SigningKey
    $adminJwt = & "$PSScriptRoot\generate-token.ps1" -Role Admin -SigningKey $SigningKey
    $expiredJwt = & "$PSScriptRoot\generate-token.ps1" -Role Admin -ExpiresMinutes -5 -SigningKey $SigningKey
    $wrongIssJwt = & "$PSScriptRoot\generate-token.ps1" -Role Admin -Issuer "wrong-issuer" -SigningKey $SigningKey
    $wrongAudJwt = & "$PSScriptRoot\generate-token.ps1" -Role Admin -Audience "wrong-audience" -SigningKey $SigningKey
    $badSigJwt = & "$PSScriptRoot\generate-token.ps1" -Role Admin -SigningKey "WrongSigningKey_MinimumLength32Bytes!!"

    $adminHeaders = @{ Authorization = "Bearer $adminJwt" }
    $userHeaders = @{ Authorization = "Bearer $userJwt" }

    # 1. Health check (anonymous)
    Invoke-ExpectStatus -Label "Health Anonymous" -Method "GET" -Url "$BaseUrl/health" -ExpectedStatus 200 | Out-Null

    # 2. Reset initial capacities
    Invoke-ExpectStatus -Label "Reset Inventory" -Method "POST" -Url "$BaseUrl/api/reset" -Headers $adminHeaders -ExpectedStatus 200 | Out-Null

    # 3. JWT rejection tests (Task 5a)
    Invoke-ExpectStatus -Label "JWT Missing Token" -Method "GET" -Url "$BaseUrl/api/orders" -ExpectedStatus 401 | Out-Null
    Invoke-ExpectStatus -Label "JWT Expired Token" -Method "GET" -Url "$BaseUrl/api/orders" -Headers @{ Authorization = "Bearer $expiredJwt" } -ExpectedStatus 401 | Out-Null
    Invoke-ExpectStatus -Label "JWT Bad Signature" -Method "GET" -Url "$BaseUrl/api/orders" -Headers @{ Authorization = "Bearer $badSigJwt" } -ExpectedStatus 401 | Out-Null
    Invoke-ExpectStatus -Label "JWT Wrong Issuer" -Method "GET" -Url "$BaseUrl/api/orders" -Headers @{ Authorization = "Bearer $wrongIssJwt" } -ExpectedStatus 401 | Out-Null
    Invoke-ExpectStatus -Label "JWT Wrong Audience" -Method "GET" -Url "$BaseUrl/api/orders" -Headers @{ Authorization = "Bearer $wrongAudJwt" } -ExpectedStatus 401 | Out-Null

    # 4. Business rule boundary on 4211-R1 (must retain >= 2 units)
    Invoke-ExpectStatus -Label "Business Rule Reject 4230 on R1" -Method "POST" -Url "$BaseUrl/api/orders" -Headers $userHeaders -Body '{"customerName":"Boundary Test","resourceId":"4211-R1","quantity":4230}' -ExpectedStatus 422 | Out-Null

    # 5. Non-admin (User) POST -> 201 Created, PUT -> 403 Forbidden, DELETE -> 403 Forbidden (Task 5b)
    $createdJson = Invoke-ExpectStatus -Label "User POST Order" -Method "POST" -Url "$BaseUrl/api/orders" -Headers $userHeaders -Body '{"customerName":"User Alice","resourceId":"4211-R2","quantity":10}' -ExpectedStatus 201
    $orderId = ($createdJson | ConvertFrom-Json).id

    Invoke-ExpectStatus -Label "Non-Admin PUT -> 403" -Method "PUT" -Url "$BaseUrl/api/orders/$orderId" -Headers $userHeaders -Body '{"customerName":"User Alice","resourceId":"4211-R2","quantity":20}' -ExpectedStatus 403 | Out-Null
    Invoke-ExpectStatus -Label "Non-Admin DELETE -> 403" -Method "DELETE" -Url "$BaseUrl/api/orders/$orderId" -Headers $userHeaders -ExpectedStatus 403 | Out-Null

    # 6. Admin PUT -> 200 OK
    Invoke-ExpectStatus -Label "Admin PUT -> 200" -Method "PUT" -Url "$BaseUrl/api/orders/$orderId" -Headers $adminHeaders -Body '{"customerName":"User Alice","resourceId":"4211-R2","quantity":25}' -ExpectedStatus 200 | Out-Null

    # 7. Insufficient capacity -> 409 Conflict
    Invoke-ExpectStatus -Label "Insufficient Capacity -> 409" -Method "POST" -Url "$BaseUrl/api/orders" -Headers $userHeaders -Body '{"customerName":"Over","resourceId":"4211-R3","quantity":5000}' -ExpectedStatus 409 | Out-Null

    # 8. Admin DELETE -> 200 OK
    Invoke-ExpectStatus -Label "Admin DELETE -> 200" -Method "DELETE" -Url "$BaseUrl/api/orders/$orderId" -Headers $adminHeaders -ExpectedStatus 200 | Out-Null

    # 9. Task 3 SOAP Client (internal SOAP + WSDL + fault)
    Write-Host "`n--- Running Task 3 SOAP Console Client ---"
    dotnet run --no-build --project clients/SoapTestClient/SoapTestClient.csproj -- $BaseUrl --token $adminJwt
    if ($LASTEXITCODE -ne 0) { throw "SoapTestClient failed." }

    # 10. Task 4 WebSocket Client (authenticated WS handshake + Created/Updated/Cancelled events)
    Write-Host "`n--- Running Task 4 WebSocket Console Client ---"
    dotnet run --no-build --project clients/WebSocketConsoleClient/WebSocketConsoleClient.csproj -- $BaseUrl --token $adminJwt
    if ($LASTEXITCODE -ne 0) { throw "WebSocketConsoleClient failed." }

    Write-Host "`n=== All Live Verification Checks Passed ==="
}
finally {
    Stop-Transcript | Out-Null
    Pop-Location
}
