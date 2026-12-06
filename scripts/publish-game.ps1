[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$ArchivePath,
    [string]$Notes = "",
    [string]$Token = "",
    [switch]$Prerelease
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "github-common.ps1")

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$channelPath = Join-Path $repositoryRoot "channel\game.json"

$cleanVersion = $Version.Trim().TrimStart([char[]]@("v", "V"))
if ($cleanVersion -notmatch '^\d+\.\d+\.\d+([\-+][0-9A-Za-z\.\-]+)?$') {
    throw "Версия должна выглядеть как 0.1.0 или 0.1.0-beta.1"
}

$archive = Get-Item -LiteralPath $ArchivePath -ErrorAction Stop
if ($archive.PSIsContainer) {
    throw "Укажите ZIP-архив со сборкой игры."
}

if ($archive.Extension -notin @(".zip", ".7z")) {
    throw "Поддерживаются ZIP-архивы (для 7z потребуется распаковщик)."
}

if ([string]::IsNullOrWhiteSpace($Notes)) {
    $Notes = "Сборка игры $cleanVersion."
}

$Token = Get-GitHubToken -Token $Token

$tag = "game-v$cleanVersion"
$assetName = $archive.Name
$sha256 = (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
$size = $archive.Length

Write-Host "Репозиторий: $script:GitHubOwner/$script:GitHubRepo"
Write-Host "Версия:      $cleanVersion"
Write-Host "Архив:       $($archive.FullName) ($([Math]::Round($size / 1MB, 1)) МБ)"
Write-Host "SHA-256:     $sha256"

$existing = Get-GitHubReleaseByTag -Tag $tag -Token $Token
if ($existing) {
    throw "Релиз $tag уже существует. Удалите его в GitHub Releases и запустите скрипт снова."
}

$release = New-GitHubRelease -Tag $tag -Name "From the Bunker — сборка $cleanVersion" -Notes $Notes -Token $Token -Prerelease:$Prerelease
Write-Host "Создан релиз: $($release.html_url)"

$asset = Add-GitHubReleaseAsset -Release $release -FilePath $archive.FullName -AssetName $assetName -Token $Token
Write-Host "Загружен файл: $($asset.browser_download_url)"

$publishedAt = [DateTimeOffset]::Now.ToString("o")
$manifest = [ordered]@{
    version     = $cleanVersion
    tag         = $tag
    url         = $asset.browser_download_url
    fileName    = $assetName
    sha256      = $sha256
    size        = $size
    notes       = $Notes
    publishedAt = $publishedAt
}

$json = Format-ManifestJson -Manifest $manifest
Write-Utf8NoBom -Path $channelPath -Content $json
Update-GitHubFile -Path "channel/game.json" -Content $json -Message "Канал игры: v$cleanVersion" -Token $Token | Out-Null

Write-Host ""
Write-Host "Готово. Канал обновлён:"
Write-Host "  https://raw.githubusercontent.com/$script:GitHubOwner/$script:GitHubRepo/$script:GitHubBranch/channel/game.json"
Write-Host "  $($release.html_url)"
Write-Host ""
Write-Host "Не забудьте обновить локальную копию ветки: git pull --ff-only"
