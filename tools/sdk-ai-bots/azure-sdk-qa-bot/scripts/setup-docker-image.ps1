#!/usr/bin/env pwsh

# TODO: parse the .env file and set environment variables
param(
    [switch]$Push = $false,

    [switch]$UseLocalDocker = $false,

    [Parameter(Mandatory=$true)]
    [string]$Tag, # image tag, e.g. dev-0.0.1

    [Parameter(Mandatory=$true)]
    [string]$AcrName, # azure container registry 
    
    [string]$ImageName = "azure-sdk-qa-bot",

    [string]$NpmRegistry = "https://pkgs.dev.azure.com/azure-sdk/public/_packaging/azure-sdk-for-js/npm/registry/"
)

# prepare node server
Write-Host "Running npm ci..."
npm ci --registry="$NpmRegistry"
if ($LASTEXITCODE -ne 0) {
    Write-Error "npm ci failed with exit code $LASTEXITCODE"
    exit $LASTEXITCODE
}

Write-Host "Running npm run build..."
npm run build
if ($LASTEXITCODE -ne 0) {
    Write-Error "npm run build failed with exit code $LASTEXITCODE"
    exit $LASTEXITCODE
}

# setup docker
if ($Push -and -not $UseLocalDocker) {
    Write-Host "Push flag is enabled, building and pushing image remotely via ACR..."
    $acrBuildArgs = @("acr", "build", "--registry", $AcrName, "--image", "${ImageName}:${Tag}")
    if ($PSBoundParameters.ContainsKey("NpmRegistry")) {
        $acrBuildArgs += @("--build-arg", "NPM_REGISTRY=$NpmRegistry")
    }
    $acrBuildArgs += "."

    & az @acrBuildArgs
    if ($LASTEXITCODE -ne 0) {
        throw "ACR build failed with exit code $LASTEXITCODE"
    }
    Write-Host "Image successfully built and pushed to ${AcrName}.azurecr.io/${ImageName}:${Tag}"
} else {
    docker build --build-arg "NPM_REGISTRY=$NpmRegistry" -t "${ImageName}:local" .
    if ($LASTEXITCODE -ne 0) {
        throw "Docker build failed with exit code $LASTEXITCODE"
    }

    if ($Push) {
        Write-Host "Push flag is enabled, logging into ACR and pushing image..."
        az acr login --name "$AcrName"
        if ($LASTEXITCODE -ne 0) {
            throw "ACR login failed with exit code $LASTEXITCODE"
        }
        docker tag "${ImageName}:local" "${AcrName}.azurecr.io/${ImageName}:${Tag}"
        if ($LASTEXITCODE -ne 0) {
            throw "Docker tag failed with exit code $LASTEXITCODE"
        }
        docker push "${AcrName}.azurecr.io/${ImageName}:${Tag}"
        if ($LASTEXITCODE -ne 0) {
            throw "Docker push failed with exit code $LASTEXITCODE"
        }
        Write-Host "Image successfully pushed to ${AcrName}.azurecr.io/${ImageName}:${Tag}"
    } else {
        Write-Host "Push flag is disabled, skipping ACR login and push operations."
        Write-Host "Local image built: ${ImageName}:local"
        Write-Host "To push later, use: ./scripts/setup-docker-image.ps1 -Tag $Tag -AcrName $AcrName -Push"
    }
}