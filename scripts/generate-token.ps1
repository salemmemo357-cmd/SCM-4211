<#
.SYNOPSIS
Generates a signed HS256 JWT access token for local testing of SCM-4211 OrderService.
Reads signing key from -SigningKey, $env:JWT_SIGNING_KEY, or $env:Jwt__SigningKey (never hardcoded in Git).
#>
param(
    [ValidateSet("User", "Admin")]
    [string]$Role = "User",
    [string]$Subject = "",
    [string]$Issuer = "scm-4211-auth",
    [string]$Audience = "scm-4211-api",
    [int]$ExpiresMinutes = 60,
    [string]$SigningKey = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($SigningKey)) {
    $SigningKey = if (-not [string]::IsNullOrWhiteSpace($env:JWT_SIGNING_KEY)) { $env:JWT_SIGNING_KEY } else { $env:Jwt__SigningKey }
}

if ([string]::IsNullOrWhiteSpace($SigningKey) -or [System.Text.Encoding]::UTF8.GetByteCount($SigningKey) -lt 32) {
    throw "Signing key is missing or shorter than 32 bytes. Pass -SigningKey or set JWT_SIGNING_KEY / Jwt__SigningKey."
}

if ([string]::IsNullOrWhiteSpace($Subject)) {
    $Subject = if ($Role -eq "Admin") { "admin-4211" } else { "user-4211" }
}

function ConvertTo-Base64Url([byte[]]$Bytes) {
    return [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

$now = [DateTimeOffset]::UtcNow
$exp = $now.AddMinutes($ExpiresMinutes)

$headerJson = '{"alg":"HS256","typ":"JWT"}'
$payloadObj = [ordered]@{
    sub  = $Subject
    role = $Role
    iss  = $Issuer
    aud  = $Audience
    iat  = $now.ToUnixTimeSeconds()
    nbf  = $now.AddMinutes(-1).ToUnixTimeSeconds()
    exp  = $exp.ToUnixTimeSeconds()
}
$payloadJson = ($payloadObj | ConvertTo-Json -Compress)

$encodedHeader = ConvertTo-Base64Url ([System.Text.Encoding]::UTF8.GetBytes($headerJson))
$encodedPayload = ConvertTo-Base64Url ([System.Text.Encoding]::UTF8.GetBytes($payloadJson))
$signingInput = "$encodedHeader.$encodedPayload"

$hmac = New-Object System.Security.Cryptography.HMACSHA256
$hmac.Key = [System.Text.Encoding]::UTF8.GetBytes($SigningKey)
try {
    $sigBytes = $hmac.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($signingInput))
}
finally {
    $hmac.Dispose()
}

$signature = ConvertTo-Base64Url $sigBytes
Write-Output "$signingInput.$signature"
