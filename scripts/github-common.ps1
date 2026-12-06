$ErrorActionPreference = "Stop"

$script:GitHubOwner = "QuartetQ"
$script:GitHubRepo = "QGLauncherProject"
$script:GitHubBranch = "main"

function Get-GitHubToken {
    param([string]$Token = "")

    if (-not [string]::IsNullOrWhiteSpace($Token)) {
        return $Token.Trim()
    }

    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) {
        return $env:GITHUB_TOKEN.Trim()
    }

    $git = Get-Command git -ErrorAction SilentlyContinue
    if (-not $git) {
        $candidates = Get-ChildItem "$env:LOCALAPPDATA\GitHubDesktop\app-*\resources\app\git\cmd\git.exe" -ErrorAction SilentlyContinue
        $git = $candidates | Sort-Object FullName -Descending | Select-Object -First 1
    }

    if ($git) {
        $gitPath = if ($git.Source) { $git.Source } else { $git.FullName }
        $cred = "protocol=https`nhost=github.com`n`n" | & $gitPath credential fill 2>$null
        $password = ($cred | Where-Object { $_ -like 'password=*' }) -replace '^password=', ''
        if (-not [string]::IsNullOrWhiteSpace($password)) {
            return $password.Trim()
        }
    }

    throw "Не найден GitHub-токен. Передайте -Token, задайте GITHUB_TOKEN или войдите в GitHub через git."
}

function Invoke-GitHubApi {
    param(
        [Parameter(Mandatory = $true)][string]$Method,
        [Parameter(Mandatory = $true)][string]$Uri,
        $Body = $null,
        [Parameter(Mandatory = $true)][string]$Token
    )

    $headers = @{
        Authorization           = "Bearer $Token"
        Accept                  = "application/vnd.github+json"
        "User-Agent"            = "QGLauncherProject-Release"
        "X-GitHub-Api-Version"  = "2022-11-28"
    }

    $parameters = @{
        Method      = $Method
        Uri         = $Uri
        Headers     = $headers
        ErrorAction = "Stop"
    }

    if ($null -ne $Body) {
        $parameters.Body = ($Body | ConvertTo-Json -Depth 10)
        $parameters.ContentType = "application/json; charset=utf-8"
    }

    return Invoke-RestMethod @parameters
}

function Get-GitHubReleaseByTag {
    param(
        [Parameter(Mandatory = $true)][string]$Tag,
        [Parameter(Mandatory = $true)][string]$Token
    )

    try {
        return Invoke-GitHubApi -Method Get -Token $Token `
            -Uri "https://api.github.com/repos/$script:GitHubOwner/$script:GitHubRepo/releases/tags/$([uri]::EscapeDataString($Tag))"
    } catch {
        $status = $_.Exception.Response.StatusCode.value__
        if ($status -eq 404) {
            return $null
        }
        throw
    }
}

function New-GitHubRelease {
    param(
        [Parameter(Mandatory = $true)][string]$Tag,
        [Parameter(Mandatory = $true)][string]$Name,
        [string]$Notes = "",
        [Parameter(Mandatory = $true)][string]$Token,
        [switch]$Prerelease
    )

    $body = @{
        tag_name   = $Tag
        name       = $Name
        body       = $Notes
        draft      = $false
        prerelease = $Prerelease.IsPresent
    }

    return Invoke-GitHubApi -Method Post -Token $Token `
        -Uri "https://api.github.com/repos/$script:GitHubOwner/$script:GitHubRepo/releases" `
        -Body $body
}

function Add-GitHubReleaseAsset {
    param(
        [Parameter(Mandatory = $true)]$Release,
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string]$AssetName,
        [Parameter(Mandatory = $true)][string]$Token
    )

    $uploadUrl = $Release.upload_url -replace '\{\?name,label\}', ''
    $separator = if ($uploadUrl.Contains('?')) { '&' } else { '?' }
    $uri = "$uploadUrl$($separator)name=$([uri]::EscapeDataString($AssetName))"

    $headers = @{
        Authorization          = "Bearer $Token"
        Accept                 = "application/vnd.github+json"
        "User-Agent"           = "QGLauncherProject-Release"
        "X-GitHub-Api-Version" = "2022-11-28"
    }

    $response = Invoke-WebRequest -Method Post -Uri $uri -Headers $headers `
        -ContentType "application/octet-stream" -InFile $FilePath `
        -UseBasicParsing -TimeoutSec 1800

    return $response.Content | ConvertFrom-Json
}

function Update-GitHubFile {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Content,
        [Parameter(Mandatory = $true)][string]$Message,
        [Parameter(Mandatory = $true)][string]$Token
    )

    $uri = "https://api.github.com/repos/$script:GitHubOwner/$script:GitHubRepo/contents/$Path"
    $sha = $null

    try {
        $existing = Invoke-GitHubApi -Method Get -Token $Token -Uri "${uri}?ref=$script:GitHubBranch"
        $sha = $existing.sha
    } catch {
        if ($_.Exception.Response.StatusCode.value__ -ne 404) {
            throw
        }
    }

    $body = @{
        message = $Message
        content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Content))
        branch  = $script:GitHubBranch
    }

    if ($sha) {
        $body.sha = $sha
    }

    return Invoke-GitHubApi -Method Put -Token $Token -Uri $uri -Body $body
}

function Write-Utf8NoBom {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Content
    )

    $encoding = New-Object System.Text.UTF8Encoding($false)
    [IO.File]::WriteAllText($Path, $Content, $encoding)
}

function Format-ManifestJson {
    param([Parameter(Mandatory = $true)]$Manifest)

    return ($Manifest | ConvertTo-Json -Depth 10) + "`n"
}
