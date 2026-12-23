# Windows entry point of the gate: runs scripts/gate.sh in the Linux SDK container.
# The repo is mounted read-only; gate.sh works on a copy inside the container.
# The image tag is pinned to an exact SDK so the gate never depends on whatever image is cached;
# global.json accepts it, as it does any SDK from 10.0.204 on.
# Set LOOM_GATE_MUTATION=1 to also run Stryker (slow), and LOOM_GATE_MUTATION_SINCE=<commit-ish> to mutate only what
# changed since that commit (see gate.sh).
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

docker info *> $null
if ($LASTEXITCODE -ne 0) {
    Write-Host 'Docker is not answering; starting Docker Desktop...'
    Start-Process 'C:\Program Files\Docker\Docker\Docker Desktop.exe'
    $deadline = (Get-Date).AddMinutes(5)
    do {
        Start-Sleep -Seconds 5
        docker info *> $null
    } while ($LASTEXITCODE -ne 0 -and (Get-Date) -lt $deadline)
    if ($LASTEXITCODE -ne 0) { throw 'Docker did not become ready within 5 minutes.' }
}

# Stryker's reports are written to the repo's StrykerOutput folder (ignored by git), the one writable mount.
$strykerOutput = Join-Path $repo 'StrykerOutput'
New-Item -ItemType Directory -Force -Path $strykerOutput | Out-Null

docker run --rm `
    -v "${repo}:/src:ro" `
    -v loom-nuget:/root/.nuget/packages `
    -v loom-playwright:/root/.cache/ms-playwright `
    -v "${strykerOutput}:/stryker-output" `
    -e LOOM_GATE_MUTATION `
    -e LOOM_GATE_MUTATION_SINCE `
    mcr.microsoft.com/dotnet/sdk:10.0.403 `
    sh /src/scripts/gate.sh
$code = $LASTEXITCODE

if ($code -ne 0) {
    Write-Host "GATE FAILED (exit $code)"
    exit $code
}
Write-Host 'GATE: green'
