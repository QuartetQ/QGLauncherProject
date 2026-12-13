param(
    [switch]$Publish,
    [switch]$RequireSecrets,
    [string]$Dotnet = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

# Secrets are never committed. Release builds receive them from GitHub
# Actions environment variables; local builds may use launcher.secrets.json.
$communityToken = ([string]$env:FTB_COMMUNITY_TOKEN).Trim()
$devTokenSecret = ([string]$env:FTB_DEV_TOKEN_SECRET).Trim()

$secretsPath = Join-Path $env:APPDATA "FTBLauncher\build-secrets.json"
if (-not (Test-Path $secretsPath))
{
    # Legacy local location. It stays gitignored, but the preferred path is
    # outside the source tree so a ZIP of the repository cannot leak it.
    $secretsPath = Join-Path $root "launcher.secrets.json"
}

if (Test-Path $secretsPath)
{
    try
    {
        $localSecrets = Get-Content $secretsPath -Raw -Encoding UTF8 | ConvertFrom-Json

        if ([string]::IsNullOrWhiteSpace($communityToken) -and
            -not [string]::IsNullOrWhiteSpace([string]$localSecrets.CommunityToken))
        {
            $communityToken = ([string]$localSecrets.CommunityToken).Trim()
        }

        if ([string]::IsNullOrWhiteSpace($devTokenSecret) -and
            -not [string]::IsNullOrWhiteSpace([string]$localSecrets.DevTokenSecret))
        {
            $devTokenSecret = ([string]$localSecrets.DevTokenSecret).Trim()
        }
    }
    catch
    {
        throw "�� 㤠���� ������ launcher.secrets.json: $($_.Exception.Message)"
    }
}

if ($RequireSecrets)
{
    if ([string]::IsNullOrWhiteSpace($communityToken))
    {
        throw "��� ����� FTB_COMMUNITY_TOKEN (��� CommunityToken � launcher.secrets.json)."
    }

    if ([string]::IsNullOrWhiteSpace($devTokenSecret))
    {
        throw "��� ����� FTB_DEV_TOKEN_SECRET (��� DevTokenSecret � launcher.secrets.json)."
    }
}

$secretArgs = @()
if (-not [string]::IsNullOrWhiteSpace($communityToken))
{
    $secretArgs += "-p:FTBCommunityToken=$communityToken"
}
if (-not [string]::IsNullOrWhiteSpace($devTokenSecret))
{
    $secretArgs += "-p:FTBDevTokenSecret=$devTokenSecret"
}

if (-not $Dotnet) {
    $Dotnet = "dotnet"
    $hasSdk = $false

    if (Get-Command $Dotnet -ErrorAction SilentlyContinue) {
        $sdks = & $Dotnet --list-sdks 2>$null
        $hasSdk = -not [string]::IsNullOrWhiteSpace(($sdks -join ""))
    }

    if (-not $hasSdk) {
        $local = Join-Path $env:USERPROFILE ".dotnet8\dotnet.exe"
        if (Test-Path $local) {
            $Dotnet = $local
        } else {
            throw "Не найден dotnet с установленным .NET 8 SDK. Установите SDK или передайте путь: .\build.ps1 -Dotnet C:\path\to\dotnet.exe"
        }
    }
}

if ($Publish) {
    & $Dotnet publish .\FTBELauncher.csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o .\dist `
        @secretArgs

    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host "Готово: $root\dist\QGLauncher.exe"
} else {
    & $Dotnet build .\FTBELauncher.csproj -c Release @secretArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host "Готово: $root\bin\Release\net8.0-windows\QGLauncher.exe"
}
