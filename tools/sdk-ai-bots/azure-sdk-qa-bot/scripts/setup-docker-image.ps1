#!/usr/bin/env pwsh

# TODO: parse the .env file and set environment variables
param(
    [switch]$Push = $false,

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
docker build --build-arg "NPM_REGISTRY=$NpmRegistry" -t "${ImageName}:local" .

if ($LASTEXITCODE -ne 0) {
    throw "Docker build failed with exit code $LASTEXITCODE"
}

if ($Push) {
    Write-Host "Push flag is enabled, logging into ACR and pushing image..."
    az acr login --name ${AcrName}
    docker tag "${ImageName}:local" "${AcrName}.azurecr.io/${ImageName}:${Tag}"
    docker push  "${AcrName}.azurecr.io/${ImageName}:${Tag}"
    Write-Host "Image successfully pushed to ${AcrName}.azurecr.io/${ImageName}:${Tag}"
} else {
    Write-Host "Push flag is disabled, skipping ACR login and push operations."
    Write-Host "Local image built: $ImageName:local"
    Write-Host "To push later, use: ./scripts/build-tag-push-docker-image.ps1 -Push"
}