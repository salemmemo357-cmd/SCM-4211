# SCM-4211: Retail Order / Inventory Microservices (C# / .NET 8)

## Project Selection & Configuration
- **Student ID:** `2124210`
- **Last Digit:** `0` -> **Project:** `Retail: Order / Inventory`
- **Assignment Number (N):** `4210 + 1 = 4211`
- **Namespace:** `scm-4211`
- **Business Rule:** `Resource 1 must retain at least 2 units.` (`4211-R1` minimum retained units = `2`)
- **Initial Capacities:**
  - `4211-R1`: `4231` (`N + 20`)
  - `4211-R2`: `4236` (`4231 + 5`)
  - `4211-R3`: `4241` (`4231 + 10`)

Configuration is saved in [`assignment-config.json`](assignment-config.json).

---

## Architecture
1. **Service A — `OrderService`** (`src/OrderService`, HTTP/1.1 on port `5001`, image `scm-4211-order`)
   - Owns order transactions (in-memory thread-safe store).
   - **Task 1 (REST + OpenAPI):** `POST`, `GET`, `PUT`, `DELETE` on `/api/orders`, plus `/api/inventory`, `/api/reset`, `/api/config`, anonymous `/health`, and Swagger UI at `/swagger`.
   - **Task 3 (SOAP 1.1 + WSDL):** Internal CoreWCF endpoint at `/soap/availability` (WSDL at `/soap/availability?wsdl` and saved in `contracts/OrderAvailabilityService.wsdl`) exposing read-only `GetResourceAvailability` backed by Service B gRPC.
   - **Task 4 (WebSocket):** Persistent WebSocket endpoint at `/ws/notifications` supporting JSON subscriptions (`{"action":"subscribe","resourceId":"4211-R1"}`), validation/ack replies, and real-time `Created`, `Updated`, and `Cancelled` events.
   - **Task 5 (JWT Security & RBAC):**
     - All `/api/*` REST endpoints and the `/ws/notifications` WebSocket handshake require a valid HS256 signed JWT access token (`Authorization: Bearer <token>`, or `?access_token=<token>` for WebSockets).
     - Validates signature, expiry (`ClockSkew = 0`), issuer (`scm-4211-auth`), and audience (`scm-4211-api`).
     - `PUT /api/orders/{id}` and `DELETE /api/orders/{id}` require role `Admin` (returns `403 Forbidden` for valid non-admin `User` tokens).
     - Signing key (`Jwt__SigningKey` / `JWT_SIGNING_KEY`) is supplied only at runtime and never committed to Git.
     - SOAP (`/soap/availability`) and gRPC remain internal (`ClusterIP` in Kubernetes, tested locally via `kubectl port-forward`).

2. **Service B — `InventoryService`** (`src/InventoryService`, HTTP/2 h2c on port `5002`, image `scm-4211-inventory`)
   - **Task 2 (gRPC):** Owns resource capacity and active/released reservation state.
   - Exposes `InventoryGrpc` (`GetAvailability`, `ListResources`, `ReserveCapacity`, `AdjustCapacity`, `ReleaseCapacity`, `ResetInventory`).
   - Rejects invalid requests, insufficient capacity, and duplicate releases while leaving state unchanged on rejected calls.

---

## Dependency Versions
- **.NET SDK / Runtime:** `.NET 8.0` (`net8.0`)
- **`OrderService` NuGet packages:**
  - `CoreWCF.Http` `1.8.0`
  - `CoreWCF.Primitives` `1.8.0`
  - `Google.Protobuf` `3.28.2`
  - `Grpc.Net.ClientFactory` `2.66.0`
  - `Grpc.Tools` `2.66.0`
  - `Microsoft.AspNetCore.Authentication.JwtBearer` `8.0.11`
  - `Microsoft.IdentityModel.JsonWebTokens` `8.13.0`
  - `System.IdentityModel.Tokens.Jwt` `8.13.0`
  - `Swashbuckle.AspNetCore` `6.9.0`
- **`InventoryService` NuGet packages:**
  - `Grpc.AspNetCore` `2.66.0`
- **`Scm4211.Tests` NuGet packages:**
  - `Microsoft.AspNetCore.Mvc.Testing` `8.0.11`
  - `Microsoft.NET.Test.Sdk` `17.11.1`
  - `xunit` `2.9.2`
  - `xunit.runner.visualstudio` `2.8.2`

---

## Setup & Automated Tests (Tasks 1–5, 7)
```powershell
dotnet restore Scm4211.sln
dotnet build Scm4211.sln --no-restore
dotnet test Scm4211.sln --no-build --verbosity normal
```

---

## Token Generation (Task 5)
Supply a runtime signing key (>= 32 bytes) via environment variable (never commit secrets to Git):
```powershell
$env:JWT_SIGNING_KEY = "<replace-with-runtime-32plus-char-secret>"
$env:Jwt__SigningKey = $env:JWT_SIGNING_KEY

# PowerShell helper script
$userJwt = .\scripts\generate-token.ps1 -Role User
$adminJwt = .\scripts\generate-token.ps1 -Role Admin

# Or cross-platform .NET TokenGenerator CLI
dotnet run --project clients/TokenGenerator/TokenGenerator.csproj -- --role Admin --raw
```

---

## Run Services Locally & Console Clients
Start Service B and Service A in two terminals (supplying `Jwt__SigningKey` at runtime):
```powershell
# Terminal 1 (Service B - gRPC HTTP/2)
dotnet run --project src/InventoryService/InventoryService.csproj

# Terminal 2 (Service A - REST, SOAP, WebSocket)
$env:Jwt__SigningKey = "<replace-with-runtime-32plus-char-secret>"
dotnet run --project src/OrderService/OrderService.csproj
```

- **Swagger UI (with Bearer Authorize):** `http://localhost:5001/swagger`
- **WSDL (internal SOAP 1.1):** `http://localhost:5001/soap/availability?wsdl`
- **Task 3 SOAP Console Client:**
  ```powershell
  dotnet run --project clients/SoapTestClient/SoapTestClient.csproj -- http://localhost:5001 --token $adminJwt
  ```
- **Task 4 WebSocket Console Client:**
  ```powershell
  dotnet run --project clients/WebSocketConsoleClient/WebSocketConsoleClient.csproj -- http://localhost:5001 --token $adminJwt
  ```
- **Live End-to-End API & Security Verification Script:**
  ```powershell
  .\scripts\verify-live.ps1 -BaseUrl http://localhost:5001
  ```

---

## Docker Containers (Task 6a)
Build version-tagged images from the repository root and run both containers on a shared Docker network:
```powershell
docker network create scm-4211-net

docker build -f src/InventoryService/Dockerfile -t scm-4211-inventory:1.0.0 .
docker build -f src/OrderService/Dockerfile -t scm-4211-order:1.0.0 .

docker run -d --name scm-4211-inventory --network scm-4211-net scm-4211-inventory:1.0.0
docker run -d --name scm-4211-order --network scm-4211-net -p 5001:5001 `
  -e Services__InventoryGrpcUrl=http://scm-4211-inventory:5002 `
  -e Jwt__SigningKey="$env:JWT_SIGNING_KEY" `
  scm-4211-order:1.0.0
```
Verify interservice communication:
```powershell
.\scripts\verify-live.ps1 -BaseUrl http://localhost:5001
```

---

## Kubernetes Deployment (Task 6b)
Manifests in [`k8s/`](k8s/):
- `namespace.yaml`: Namespace `scm-4211`
- `configmap.yaml`: Runtime service address `http://inventory-service.scm-4211.svc.cluster.local:5002`, JWT issuer, and audience
- `secret.template.yaml`: Template for `scm-4211-jwt-secret` (real secret supplied at runtime, never committed)
- `inventory-deployment.yaml` & `inventory-service.yaml`: 1 replica, internal `ClusterIP` on port `5002`
- `order-deployment.yaml` & `order-service.yaml`: 1 replica, `ClusterIP` on port `5001` (kept non-public; tested via `kubectl port-forward`)

Deploy and test via local port-forwarding:
```powershell
kubectl apply -f k8s/namespace.yaml
kubectl apply -f k8s/configmap.yaml
kubectl create secret generic scm-4211-jwt-secret -n scm-4211 `
  --from-literal=JWT_SIGNING_KEY="$env:JWT_SIGNING_KEY" `
  --dry-run=client -o yaml | kubectl apply -f -
kubectl apply -f k8s/inventory-deployment.yaml -f k8s/inventory-service.yaml
kubectl apply -f k8s/order-deployment.yaml -f k8s/order-service.yaml
kubectl rollout status -n scm-4211 deployment/inventory-service
kubectl rollout status -n scm-4211 deployment/order-service

# Local port-forward for testing REST, WebSocket, and internal SOAP
kubectl port-forward -n scm-4211 svc/order-service 5001:5001
```
Rolling update / pod replacement demonstration:
```powershell
docker build -f src/OrderService/Dockerfile -t scm-4211-order:1.0.1 .
kubectl set image -n scm-4211 deployment/order-service order-service=scm-4211-order:1.0.1
kubectl rollout status -n scm-4211 deployment/order-service
```

---

## CI/CD Pipeline (Task 6c)
- **Jenkinsfile:** [`Jenkinsfile`](Jenkinsfile) checks out the Git commit, restores/builds, runs `dotnet test`, builds version-tagged Docker images only after tests pass, loads images if using `kind`/`minikube`, deploys to namespace `scm-4211` using Jenkins credential `scm-4211-jwt-signing-key`, waits for rollout, and runs a smoke test over `kubectl port-forward`.
- **Local Automated Pipeline Script:**
  ```powershell
  .\scripts\ci-cd.ps1
  ```
  Writes a full timestamped execution log to `logs/ci-cd-pipeline.log`.

---

## Verification Logs
- `logs/dotnet-test-results.log` — Automated xUnit integration & security test results (20 tests).
- `logs/api-security-verification.log` — Live REST, JWT rejection (`401`), RBAC (`403`), business-rule (`422`), capacity (`409`), SOAP/WSDL, and WebSocket verification log.

---

## Sources of External Code & Libraries
- Built on official Microsoft .NET 8 / ASP.NET Core templates, `Microsoft.AspNetCore.Authentication.JwtBearer`, `Grpc.AspNetCore` / `Grpc.Net.ClientFactory`, `CoreWCF`, and `Swashbuckle.AspNetCore`.
- All application code, `.proto` contracts, WSDL/SOAP samples, JWT token tools, Dockerfiles, Kubernetes manifests, CI/CD scripts, and integration tests were authored for this assignment (`SCM-4211`).
