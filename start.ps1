param(
    [switch]$Ui
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if (-not (Test-Path -LiteralPath '.env')) {
    throw 'Create .env from .env.example first'
}

$edgeNetwork = 'gateway-edge-net'
foreach ($line in Get-Content -LiteralPath '.env') {
    if ($line -match '^\s*EDGE_NETWORK\s*=\s*(.+?)\s*$') {
        $edgeNetwork = $Matches[1].Trim('"', "'")
    }
}

$networks = docker network ls --format '{{.Name}}'
if ($LASTEXITCODE) { throw 'Start Docker Desktop first' }

if ($networks -notcontains $edgeNetwork) {
    docker network create $edgeNetwork | Out-Null
    if ($LASTEXITCODE) { throw "Cannot create $edgeNetwork" }
}

if ($Ui) {
    docker compose --env-file .env --profile ui up -d --build --wait --wait-timeout 180 gateway ui
} else {
    docker compose --env-file .env up -d --build --wait --wait-timeout 180 gateway
}
if ($LASTEXITCODE) { throw 'Check docker compose ps -a' }
