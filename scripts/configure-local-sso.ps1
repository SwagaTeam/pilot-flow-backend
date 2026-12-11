param([switch]$Force)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $projectRoot
$localDirectory = Join-Path $projectRoot '.local'
$marker = Join-Path $localDirectory 'sso-configured.json'
if (-not $Force -and (Test-Path -LiteralPath $marker)) {
    $configured = Get-Content -Raw -LiteralPath $marker | ConvertFrom-Json
    if ($configured.version -eq 4) { return }
}
$settings = Get-Content -Raw -LiteralPath (Join-Path $localDirectory 'settings.json') | ConvertFrom-Json
$env:LOCAL_DB_PASSWORD = $settings.dbPassword
$server = 'http://127.0.0.1:18080/auth'

function Wait-LocalIdentity {
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        try { Invoke-RestMethod "$server/realms/master/.well-known/openid-configuration" -TimeoutSec 2 | Out-Null; return }
        catch { Start-Sleep -Seconds 1 }
    }
    throw 'Локальный Keycloak не запустился.'
}

# An existing imported realm is not overwritten. Use a temporary local service account
# to update only the public client, preserving all users, subjects and business data.
$bootstrapId = 'pilot-sso-setup-' + [guid]::NewGuid().ToString('N')
$env:PILOTFLOW_SSO_SETUP_SECRET = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
docker compose -f compose.local.yaml stop keycloak
if ($LASTEXITCODE -ne 0) { throw 'Не удалось остановить локальный Keycloak для настройки.' }
try {
    docker compose -f compose.local.yaml run --rm --no-deps -T -e PILOTFLOW_SSO_SETUP_SECRET --entrypoint /opt/keycloak/bin/kc.sh keycloak bootstrap-admin service --client-id $bootstrapId --client-secret:env PILOTFLOW_SSO_SETUP_SECRET --no-prompt
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось создать временную учётную запись настройки.' }
} finally {
    docker compose -f compose.local.yaml up -d keycloak
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось запустить локальный Keycloak.' }
}
Wait-LocalIdentity
$admin = Invoke-RestMethod -Method Post "$server/realms/master/protocol/openid-connect/token" -Body @{
    grant_type = 'client_credentials'; client_id = $bootstrapId; client_secret = $env:PILOTFLOW_SSO_SETUP_SECRET
}
$headers = @{ Authorization = 'Bearer ' + $admin.access_token }
try {
    $locale = @{ internationalizationEnabled = $true; supportedLocales = @('ru', 'en'); defaultLocale = 'ru'; displayName = 'Пилотный поток' } | ConvertTo-Json
    Invoke-RestMethod -Method Put "$server/admin/realms/pilot-flow" -Headers $headers -ContentType 'application/json' -Body ([Text.Encoding]::UTF8.GetBytes($locale)) | Out-Null
    $clients = @(Invoke-RestMethod "$server/admin/realms/pilot-flow/clients?clientId=pilot-flow-api" -Headers $headers)
    if ($clients.Count -ne 1) { throw 'Ожидался один клиент pilot-flow-api в локальном realm.' }
    $client = Invoke-RestMethod "$server/admin/realms/pilot-flow/clients/$($clients[0].id)" -Headers $headers | ConvertTo-Json -Depth 30 | ConvertFrom-Json -AsHashtable
    $client | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath (Join-Path $localDirectory 'keycloak-client-before-sso.json') -Encoding utf8
    $client.standardFlowEnabled = $true
    $client.publicClient = $true
    $client.implicitFlowEnabled = $false
    $client.redirectUris = @(
        'http://127.0.0.1:4200/login/callback', 'http://localhost:4200/login/callback'
    )
    $client.webOrigins = @('http://127.0.0.1:4200', 'http://localhost:4200')
    if (-not $client.attributes) { $client.attributes = @{} }
    $client.attributes['pkce.code.challenge.method'] = 'S256'
    $client.attributes['post.logout.redirect.uris'] = 'http://127.0.0.1:4200/login##http://localhost:4200/login'
    $body = $client | ConvertTo-Json -Depth 30
    Invoke-RestMethod -Method Put "$server/admin/realms/pilot-flow/clients/$($client.id)" -Headers $headers -ContentType 'application/json' -Body ([Text.Encoding]::UTF8.GetBytes($body)) | Out-Null

    $clientRoles = "$server/admin/realms/pilot-flow/clients/$($client.id)/roles"
    $role = Invoke-RestMethod "$clientRoles/scoring-admin" -Headers $headers -SkipHttpErrorCheck -StatusCodeVariable roleStatus
    if ($roleStatus -eq 404) {
        $roleBody = @{ name = 'scoring-admin'; description = 'Publish scoring formulas' } | ConvertTo-Json
        Invoke-RestMethod -Method Post $clientRoles -Headers $headers -ContentType 'application/json' -Body $roleBody | Out-Null
        $role = Invoke-RestMethod "$clientRoles/scoring-admin" -Headers $headers
    } elseif ($roleStatus -ne 200) {
        throw 'Не удалось прочитать роль редактора формул.'
    }
    $username = [uri]::EscapeDataString($settings.username)
    $operators = @(Invoke-RestMethod "$server/admin/realms/pilot-flow/users?username=$username&exact=true" -Headers $headers)
    if ($operators.Count -ne 1) { throw 'Не найдена локальная учётная запись оператора.' }
    $mapping = "$server/admin/realms/pilot-flow/users/$($operators[0].id)/role-mappings/clients/$($client.id)"
    Invoke-RestMethod -Method Post $mapping -Headers $headers -ContentType 'application/json' -Body ($role | ConvertTo-Json -AsArray -Depth 10) | Out-Null
} finally {
    try {
        $temporary = @(Invoke-RestMethod "$server/admin/realms/master/clients?clientId=$bootstrapId" -Headers $headers)
        foreach ($client in $temporary) {
            Invoke-RestMethod -Method Delete "$server/admin/realms/master/clients/$($client.id)" -Headers $headers | Out-Null
        }
    } finally {
        $headers.Clear()
        $admin = $null
        Remove-Item Env:PILOTFLOW_SSO_SETUP_SECRET -ErrorAction SilentlyContinue
    }
}
@{ version = 4; clientId = 'pilot-flow-api'; flow = 'code'; pkce = 'S256'; configuredAt = [DateTimeOffset]::UtcNow } | ConvertTo-Json | Set-Content -LiteralPath $marker -Encoding utf8
Write-Host 'Keycloak: Authorization Code + PKCE настроен. Временная учётная запись настройки удалена.'
