param([switch]$Stop)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $projectRoot
$localDirectory = Join-Path $projectRoot '.local'
New-Item -ItemType Directory -Path $localDirectory -Force | Out-Null
$settingsFile = Join-Path $localDirectory 'settings.json'
if (-not (Test-Path -LiteralPath $settingsFile)) {
    $settings = @{
        dbPassword = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
        username = 'local-owner'
        password = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(16))
    }
    $settings | ConvertTo-Json | Set-Content -LiteralPath $settingsFile -Encoding utf8
}
$settings = Get-Content -Raw -LiteralPath $settingsFile | ConvertFrom-Json
$env:LOCAL_DB_PASSWORD = $settings.dbPassword
$apiDll = Join-Path $projectRoot 'src/PilotFlow.Api/bin/Debug/net10.0/PilotFlow.Api.dll'
$pidFile = Join-Path $localDirectory 'api.pid'
if (Test-Path -LiteralPath $pidFile) {
    $apiProcess = Get-Process -Id (Get-Content $pidFile) -ErrorAction SilentlyContinue
    if ($apiProcess -and $apiProcess.ProcessName -eq 'dotnet') {
        $command = (Get-CimInstance Win32_Process -Filter "ProcessId=$($apiProcess.Id)").CommandLine
        if ($command -and $command.Contains($apiDll)) { Stop-Process -Id $apiProcess.Id }
    }
}
if ($Stop) {
    docker compose -f compose.local.yaml stop
    exit $LASTEXITCODE
}
if (Get-NetTCPConnection -LocalPort 5037 -State Listen -ErrorAction SilentlyContinue) {
    throw 'Порт 5037 занят другим процессом. Остановите его перед запуском локального API.'
}
$realm = @{
    realm = 'pilot-flow'; enabled = $true; sslRequired = 'none'; registrationAllowed = $false
    internationalizationEnabled = $true; supportedLocales = @('ru', 'en'); defaultLocale = 'ru'; displayName = 'Пилотный поток'
    clients = @(@{
        clientId = 'pilot-flow-api'; enabled = $true; publicClient = $true
        directAccessGrantsEnabled = $true; standardFlowEnabled = $true
        implicitFlowEnabled = $false
        redirectUris = @('http://127.0.0.1:4200/login/callback', 'http://localhost:4200/login/callback')
        webOrigins = @('http://127.0.0.1:4200', 'http://localhost:4200')
        attributes = @{ 'pkce.code.challenge.method' = 'S256'; 'post.logout.redirect.uris' = 'http://127.0.0.1:4200/login##http://localhost:4200/login' }
        protocolMappers = @(@{
            name = 'api-audience'; protocol = 'openid-connect'; protocolMapper = 'oidc-audience-mapper'
            config = @{ 'included.client.audience' = 'pilot-flow-api'; 'access.token.claim' = 'true' }
        })
    })
    users = @(@{
        username = $settings.username; enabled = $true; firstName = 'Локальный'; lastName = 'Оператор'
        email = 'local-owner@example.invalid'; emailVerified = $true
        credentials = @(@{type = 'password'; value = $settings.password; temporary = $false})
    })
}
$realm | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath (Join-Path $localDirectory 'realm.json') -Encoding utf8
docker compose -f compose.local.yaml up -d --wait postgres keycloak
if ($LASTEXITCODE -ne 0) { throw 'Не удалось запустить PostgreSQL и Keycloak.' }
$issuer = 'http://localhost:18080/auth/realms/pilot-flow'
$ready = $false
for ($attempt = 0; $attempt -lt 90; $attempt++) {
    try { Invoke-RestMethod "http://127.0.0.1:18080/auth/realms/pilot-flow/.well-known/openid-configuration" -TimeoutSec 2 | Out-Null; $ready = $true; break }
    catch { Start-Sleep -Seconds 1 }
}
if (-not $ready) { throw 'Keycloak не запустился. Проверьте docker compose -f compose.local.yaml logs keycloak.' }
& (Join-Path $PSScriptRoot 'configure-local-sso.ps1')
$env:PILOTFLOW_MIGRATION_CONNECTION_STRING = "Host=localhost;Port=55432;Database=pilot_flow;Username=pilot_local;Password=$($settings.dbPassword);GSS Encryption Mode=Disable"
dotnet run --project src/PilotFlow.DbMigrator
if ($LASTEXITCODE -ne 0) { throw 'Ошибка миграций.' }
$env:ConnectionStrings__PilotFlow = $env:PILOTFLOW_MIGRATION_CONNECTION_STRING
$env:Jwt__Authority = $issuer
$env:Jwt__Audience = 'pilot-flow-api'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet build src/PilotFlow.Api --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Ошибка сборки API.' }
$process = Start-Process dotnet -ArgumentList @($apiDll, '--urls', 'http://localhost:5037') -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $localDirectory 'api.log') -RedirectStandardError (Join-Path $localDirectory 'api-error.log')
$process.Id | Set-Content -LiteralPath (Join-Path $localDirectory 'api.pid')
for ($attempt = 0; $attempt -lt 30; $attempt++) {
    try { Invoke-RestMethod 'http://127.0.0.1:5037/health/ready' -TimeoutSec 2 | Out-Null; break }
    catch { if ($attempt -eq 29) { throw 'API не запустился. Проверьте .local/api-error.log.' }; Start-Sleep -Seconds 1 }
}
Write-Host "API готов на http://localhost:5037. Учётные данные: $settingsFile"
Write-Host 'Frontend: $env:PILOTFLOW_API_TARGET="http://localhost:5037"; $env:PILOTFLOW_AUTH_TARGET="http://localhost:18080"; npm start'
