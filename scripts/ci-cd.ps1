<#
.SYNOPSIS
Local automated build/test/deploy CI/CD pipeline for SCM-4211 (Task 6c).
Runs from the current Git commit, stops immediately on any failure, builds version-tagged
Docker images after passing tests, loads/deploys them to Kubernetes (scm-4211) with a runtime Secret,
and logs the full execution transcript to logs/ci-cd-pipeline.log.
#>
param(
    [string]$VersionPrefix = "1.0",
    [string]$JwtSigningKey = "",
    [switch]$SkipK8sDeploy
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

$logDir = Join-Path $repoRoot "logs"
if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir | Out-Null }
$logFile = Join-Path $logDir "ci-cd-pipeline.log"

Start-Transcript -Path $logFile -Force | Out-Null
try {
    Write-Host "=== SCM-4211 Local CI/CD Pipeline ==="
    Write-Host "Timestamp: $(Get-Date -Format o)"

    # 1. Verify Git commit
    $gitSha = (git rev-parse --short HEAD 2>$null)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($gitSha)) {
        throw "No Git commit found in repository. Commit changes before running CI/CD."
    }
    $gitSha = $gitSha.Trim()
    $tag = "$VersionPrefix.$gitSha"
    Write-Host "[1/6] Git commit: $gitSha | Image tag: $tag"

    # 2. Restore, Build & Test (stop on failure)
    Write-Host "[2/6] Restoring and building solution (Release)..."
    dotnet restore Scm4211.sln
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed." }

    dotnet build Scm4211.sln --configuration Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }

    Write-Host "[3/6] Running automated test suite..."
    dotnet test Scm4211.sln --configuration Release --no-build --verbosity normal
    if ($LASTEXITCODE -ne 0) { throw "Automated tests failed. Stopping pipeline before image build." }

    # 3. Build version-tagged Docker images
    Write-Host "[4/6] Building version-tagged Docker images..."
    docker build -f src/InventoryService/Dockerfile -t "scm-4211-inventory:$tag" -t "scm-4211-inventory:1.0.0" .
    if ($LASTEXITCODE -ne 0) { throw "Docker build failed for InventoryService." }

    docker build -f src/OrderService/Dockerfile -t "scm-4211-order:$tag" -t "scm-4211-order:1.0.0" .
    if ($LASTEXITCODE -ne 0) { throw "Docker build failed for OrderService." }

    if ($SkipK8sDeploy) {
        Write-Host "[5/6] -SkipK8sDeploy specified; skipping cluster deployment."
        return
    }

    # 4. Load images into kind/minikube if present
    Write-Host "[5/6] Preparing cluster images & deploying to namespace scm-4211..."
    if (Get-Command kind -ErrorAction SilentlyContinue) {
        $clusters = kind get clusters 2>$null
        if ($clusters) {
            kind load docker-image "scm-4211-inventory:$tag" "scm-4211-order:$tag"
            if ($LASTEXITCODE -ne 0) { throw "kind load docker-image failed." }
        }
    }
    elseif (Get-Command minikube -ErrorAction SilentlyContinue) {
        minikube image load "scm-4211-inventory:$tag"
        minikube image load "scm-4211-order:$tag"
    }

    # 5. Supply runtime JWT signing key without storing it in Git
    if ([string]::IsNullOrWhiteSpace($JwtSigningKey)) {
        $JwtSigningKey = if (-not [string]::IsNullOrWhiteSpace($env:JWT_SIGNING_KEY)) { $env:JWT_SIGNING_KEY } else { $env:Jwt__SigningKey }
    }
    if ([string]::IsNullOrWhiteSpace($JwtSigningKey)) {
        $bytes = New-Object byte[] 32
        [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
        $JwtSigningKey = [Convert]::ToBase64String($bytes)
        Write-Host "Generated ephemeral runtime JWT signing key (not written to Git)."
    }

    kubectl apply -f k8s/namespace.yaml
    if ($LASTEXITCODE -ne 0) { throw "Failed to apply namespace." }

    kubectl apply -f k8s/configmap.yaml
    if ($LASTEXITCODE -ne 0) { throw "Failed to apply configmap." }

    kubectl create secret generic scm-4211-jwt-secret `
        --namespace scm-4211 `
        --from-literal="JWT_SIGNING_KEY=$JwtSigningKey" `
        --dry-run=client -o yaml | kubectl apply -f -
    if ($LASTEXITCODE -ne 0) { throw "Failed to apply runtime Secret." }

    kubectl apply -f k8s/inventory-deployment.yaml -f k8s/inventory-service.yaml
    if ($LASTEXITCODE -ne 0) { throw "Failed to apply InventoryService K8s manifests." }

    kubectl apply -f k8s/order-deployment.yaml -f k8s/order-service.yaml
    if ($LASTEXITCODE -ne 0) { throw "Failed to apply OrderService K8s manifests." }

    kubectl set image -n scm-4211 deployment/inventory-service "inventory-service=scm-4211-inventory:$tag"
    kubectl set image -n scm-4211 deployment/order-service "order-service=scm-4211-order:$tag"

    kubectl rollout status -n scm-4211 deployment/inventory-service --timeout=120s
    if ($LASTEXITCODE -ne 0) { throw "InventoryService rollout failed." }

    kubectl rollout status -n scm-4211 deployment/order-service --timeout=120s
    if ($LASTEXITCODE -ne 0) { throw "OrderService rollout failed." }

    Write-Host "[6/6] Verifying deployed pods and services..."
    kubectl get pods,svc,deployments -n scm-4211

    $pf = Start-Process kubectl -ArgumentList "port-forward", "-n", "scm-4211", "svc/order-service", "15001:5001" -PassThru -WindowStyle Hidden
    try {
        Start-Sleep -Seconds 3
        $health = Invoke-RestMethod http://localhost:15001/health
        Write-Host "Health check OK: $($health | ConvertTo-Json -Compress)"

        $adminJwt = & "$PSScriptRoot\generate-token.ps1" -Role Admin -SigningKey $JwtSigningKey
        $inv = Invoke-RestMethod http://localhost:15001/api/inventory -Headers @{ Authorization = "Bearer $adminJwt" }
        Write-Host "Authenticated REST -> gRPC check OK: $($inv.Count) resources returned."
    }
    finally {
        if ($pf -and -not $pf.HasExited) { Stop-Process -Id $pf.Id -Force }
    }

    Write-Host "=== CI/CD Pipeline Succeeded ==="
}
finally {
    Stop-Transcript | Out-Null
    Pop-Location
}
