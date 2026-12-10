# Rehearses the 1.6.0 -> 2.0.0 database upgrade against real packages (RFC 0012 R8, decision D3).
#
#   pwsh eng/release/rehearse-upgrade.ps1
#
# Starts a throwaway PostgreSQL container, creates a database with the *published* MyAgents 1.6.0 packages, then runs
# the current build against it and checks that the data survived and every run is still usable. The output is the
# evidence the release gate asks for; paste it into issue #84 and RFC 0012 §12.

[CmdletBinding()]
param(
    [int]$Port = 55439,
    [string]$Image = 'postgres:16-alpine',
    [string]$StatePath = (Join-Path ([System.IO.Path]::GetTempPath()) 'myagents-upgrade-state.json')
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$container = "myagents-rehearsal-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
$connectionString = "Host=localhost;Port=$Port;Database=postgres;Username=postgres;Password=rehearsal"

function Wait-ForPostgres {
    param([string]$Name)
    for ($attempt = 1; $attempt -le 60; $attempt++) {
        docker exec $Name pg_isready --host localhost --dbname postgres --username postgres *> $null
        if ($LASTEXITCODE -eq 0) { return }
        Start-Sleep -Milliseconds 500
    }

    throw "PostgreSQL in container '$Name' did not become ready."
}

Write-Host "rehearsal: starting $Image in container $container on port $Port"
docker run --rm -d --name $container -e POSTGRES_PASSWORD=rehearsal -p "${Port}:5432" $Image *> $null
if ($LASTEXITCODE -ne 0) { throw "docker run failed." }

try {
    Wait-ForPostgres -Name $container

    Write-Host 'rehearsal: creating the database with published MyAgents 1.6.0 packages'
    dotnet run --project (Join-Path $root 'eng\release\UpgradeRehearsal\legacy') -c Release -- $connectionString $StatePath
    if ($LASTEXITCODE -ne 0) { throw "the 1.6.0 snapshot failed." }

    Write-Host 'rehearsal: migrating with the current build'
    dotnet run --project (Join-Path $root 'eng\release\UpgradeRehearsal\current') -c Release -- $connectionString $StatePath
    $result = $LASTEXITCODE
}
finally {
    docker rm -f $container *> $null
    if (Test-Path $StatePath) { Remove-Item $StatePath -Force }
}

if ($result -ne 0) {
    Write-Error 'rehearsal: FAIL - the 2.0.0 build did not migrate a real 1.6.0 database cleanly.'
    exit 1
}

Write-Host 'rehearsal: PASS - 1.6.0 database migrated, data preserved, runs still usable under 2.0.0'
exit 0
