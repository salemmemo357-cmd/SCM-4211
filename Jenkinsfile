pipeline {
    agent any

    options {
        timestamps()
        disableConcurrentBuilds()
    }

    environment {
        K8S_NAMESPACE      = 'scm-4211'
        INVENTORY_IMAGE    = 'scm-4211-inventory'
        ORDER_IMAGE        = 'scm-4211-order'
        DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    }

    stages {
        stage('Checkout & Tag') {
            steps {
                checkout scm
                script {
                    def sha = powershell(script: 'git rev-parse --short HEAD', returnStdout: true).trim()
                    env.GIT_SHORT_SHA = sha
                    env.IMAGE_TAG = "1.0.${env.BUILD_NUMBER}-${sha}"
                    echo "Building from Git commit ${sha} -> image tag ${env.IMAGE_TAG}"
                }
            }
        }

        stage('Restore & Build') {
            steps {
                powershell '''
                    $ErrorActionPreference = "Stop"
                    dotnet restore Scm4211.sln
                    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                    dotnet build Scm4211.sln --configuration Release --no-restore
                    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                '''
            }
        }

        stage('Automated Tests') {
            steps {
                powershell '''
                    $ErrorActionPreference = "Stop"
                    dotnet test Scm4211.sln --configuration Release --no-build --logger "trx;LogFileName=scm4211-test-results.trx"
                    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                '''
            }
        }

        stage('Build Docker Images') {
            steps {
                powershell '''
                    $ErrorActionPreference = "Stop"
                    docker build -f src/InventoryService/Dockerfile -t "${env:INVENTORY_IMAGE}:${env:IMAGE_TAG}" -t "${env:INVENTORY_IMAGE}:1.0.0" .
                    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                    docker build -f src/OrderService/Dockerfile -t "${env:ORDER_IMAGE}:${env:IMAGE_TAG}" -t "${env:ORDER_IMAGE}:1.0.0" .
                    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                '''
            }
        }

        stage('Load Images to Cluster') {
            steps {
                powershell '''
                    $ErrorActionPreference = "Stop"
                    if (Get-Command kind -ErrorAction SilentlyContinue) {
                        kind load docker-image "${env:INVENTORY_IMAGE}:${env:IMAGE_TAG}" "${env:ORDER_IMAGE}:${env:IMAGE_TAG}"
                        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                    }
                    elseif (Get-Command minikube -ErrorAction SilentlyContinue) {
                        minikube image load "${env:INVENTORY_IMAGE}:${env:IMAGE_TAG}"
                        minikube image load "${env:ORDER_IMAGE}:${env:IMAGE_TAG}"
                    }
                    else {
                        Write-Host "Using local Docker daemon images directly (Docker Desktop Kubernetes)."
                    }
                '''
            }
        }

        stage('Deploy to Kubernetes') {
            steps {
                withCredentials([string(credentialsId: 'scm-4211-jwt-signing-key', variable: 'JWT_SIGNING_KEY')]) {
                    powershell '''
                        $ErrorActionPreference = "Stop"
                        kubectl apply -f k8s/namespace.yaml
                        kubectl apply -f k8s/configmap.yaml

                        kubectl create secret generic scm-4211-jwt-secret `
                            --namespace "${env:K8S_NAMESPACE}" `
                            --from-literal="JWT_SIGNING_KEY=${env:JWT_SIGNING_KEY}" `
                            --dry-run=client -o yaml | kubectl apply -f -
                        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

                        kubectl apply -f k8s/inventory-deployment.yaml -f k8s/inventory-service.yaml
                        kubectl apply -f k8s/order-deployment.yaml -f k8s/order-service.yaml

                        kubectl set image -n "${env:K8S_NAMESPACE}" deployment/inventory-service "inventory-service=${env:INVENTORY_IMAGE}:${env:IMAGE_TAG}"
                        kubectl set image -n "${env:K8S_NAMESPACE}" deployment/order-service "order-service=${env:ORDER_IMAGE}:${env:IMAGE_TAG}"

                        kubectl rollout status -n "${env:K8S_NAMESPACE}" deployment/inventory-service --timeout=120s
                        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                        kubectl rollout status -n "${env:K8S_NAMESPACE}" deployment/order-service --timeout=120s
                        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

                        kubectl get pods,svc,deployments -n "${env:K8S_NAMESPACE}"
                    '''
                }
            }
        }

        stage('Smoke Test via Port-Forward') {
            steps {
                withCredentials([string(credentialsId: 'scm-4211-jwt-signing-key', variable: 'JWT_SIGNING_KEY')]) {
                    powershell '''
                        $ErrorActionPreference = "Stop"
                        $pf = Start-Process kubectl -ArgumentList "port-forward","-n","${env:K8S_NAMESPACE}","svc/order-service","15001:5001" -PassThru -WindowStyle Hidden
                        try {
                            Start-Sleep -Seconds 3
                            $health = Invoke-RestMethod http://localhost:15001/health
                            Write-Host "Health: $($health | ConvertTo-Json -Compress)"

                            $token = & .\scripts\generate-token.ps1 -Role Admin -SigningKey $env:JWT_SIGNING_KEY
                            $inv = Invoke-RestMethod http://localhost:15001/api/inventory -Headers @{ Authorization = "Bearer $token" }
                            Write-Host "Inventory count: $($inv.Count)"
                        }
                        finally {
                            if ($pf -and !$pf.HasExited) { Stop-Process -Id $pf.Id -Force }
                        }
                    '''
                }
            }
        }
    }

    post {
        always {
            archiveArtifacts artifacts: '**/TestResults/*.trx', allowEmptyArchive: true
        }
        failure {
            echo "Pipeline failed; deployment stopped."
        }
    }
}
