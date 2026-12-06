[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = "",
    [string]$ExePath = "",
    [string]$Token = "",
    [switch]$Prerelease
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "github-common.ps1")

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$channelPath = Join-Path $repositoryRoot "channel\launcher.json"

$cleanVersion = $Version.Trim().TrimStart([char[]]@("v", "V"))
if ($cleanVersion -notmatch '^\d+\.\d+\.\d+([\-+][0-9A-Za-z\.\-]+)?$') {
    throw "Версия должна выглядеть как 0.2.0 или 0.2.0-beta.1"
}

if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path (Split-Path -Parent $repositoryRoot) "FTBELauncher\dist\QGLauncher.exe"
}

$exe = Get-Item -LiteralPath $ExePath -ErrorAction Stop
if ($exe.PSIsContainer) {
    throw "Укажите файл QGLauncher.exe, а не папку."
}

if ([string]::IsNullOrWhiteSpace($Notes)) {
    $Notes = "Обновление лаунчера до версии $cleanVersion."
}

$Token = Get-GitHubToken -Token $Token

$tag = "launcher-v$cleanVersion"
$sha256 = (Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
$size = $exe.Length

Write-Host "Репозиторий: $script:GitHubOwner/$script:GitHubRepo"
Write-Host "Версия:      $cleanVersion"
Write-Host "Файл:        $($exe.FullName) ($([Math]::Round($size / 1MB, 1)) МБ)"
Write-Host "SHA-256:     $sha256"

$existing = Get-GitHubReleaseByTag -Tag $tag -Token $Token
if ($existing) {
    throw "Релиз $tag уже существует. Удалите его в GitHub Releases и запустите скрипт снова."
}

$release = New-GitHubRelease -Tag $tag -Name "QGLauncher v$cleanVersion" -Notes $Notes -Token $Token -Prerelease:$Prerelease
Write-Host "Создан релиз: $($release.html_url)"

$asset = Add-GitHubReleaseAsset -Release $release -FilePath $exe.FullName -AssetName "QGLauncher.exe" -Token $Token
Write-Host "Загружен файл: $($asset.browser_download_url)"

$publishedAt = [DateTimeOffset]::Now.ToString("o")
$manifest = [ordered]@{
    version     = $cleanVersion
    tag         = $tag
    url         = $asset.browser_download_url
    sha256      = $sha256
    size        = $size
    notes       = $Notes
    publishedAt = $publishedAt
}

$json = Format-ManifestJson -Manifest $manifest
Write-Utf8NoBom -Path $channelPath -Content $json
Update-GitHubFile -Path "channel/launcher.json" -Content $json -Message "Канал лаунчера: v$cleanVersion" -Token $Token | Out-Null

Write-Host ""
Write-Host "Готово. Канал обновлён:"
Write-Host "  https://raw.githubusercontent.com/$script:GitHubOwner/$script:GitHubRepo/$script:GitHubBranch/channel/launcher.json"
Write-Host "  $($release.html_url)"
Write-Host ""
Write-Host "Не забудьте обновить локальную копию ветки: git pull --ff-only"
