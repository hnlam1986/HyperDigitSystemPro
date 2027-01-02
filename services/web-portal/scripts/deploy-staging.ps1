<#
.SYNOPSIS
    Deploy MOD-08 Ops Dashboard lên Staging ubuntusrv (10.10.10.7:8080).
.DESCRIPTION
    Chỉ cần nhập mật khẩu SSH/sudo ĐÚNG 1 LẦN DUY NHẤT (khi không dùng -SshKey).
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\deploy-staging.ps1 -SshUser lamhn
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SshUser,

    [string]$StagingHost = "10.10.10.7",
    [int]$SshPort = 22,
    [string]$SshKey = "",
    [string]$RemoteDir = "/opt/docker/web-portal",
    [string]$ImageTag = "1.0.0"
)

$ErrorActionPreference = "Stop"

$ServiceDir = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$runId = [Guid]::NewGuid().ToString("N").Substring(0, 8)
$ArchiveName = "mod08-deploy-bundle-$runId.tar.gz"
$LocalArchive = Join-Path $env:TEMP $ArchiveName
$RemoteArchive = "/tmp/$ArchiveName"
$LocalRemoteScript = Join-Path $env:TEMP "mod08-remote-deploy-$runId.sh"
$RemoteScriptPath = "/tmp/mod08-remote-deploy-$runId.sh"
$AskPassCmd = Join-Path $env:TEMP "mod08-askpass-$runId.cmd"

$sshBaseArgs = @("-p", "$SshPort", "-o", "ConnectTimeout=10")
$scpBaseArgs = @("-P", "$SshPort", "-o", "ConnectTimeout=10")
$usePasswordAuth = $false
$plainPassword = $null

if (-not [string]::IsNullOrWhiteSpace($SshKey)) {
    if (-not (Test-Path $SshKey)) {
        throw "Không tìm thấy SSH key tại: $SshKey"
    }
    $sshBaseArgs += @("-i", $SshKey)
    $scpBaseArgs += @("-i", $SshKey)
}
else {
    $usePasswordAuth = $true
}

$target = "$SshUser@$StagingHost"

try {
    if ($usePasswordAuth) {
        $secPass = Read-Host "Nhập mật khẩu SSH/sudo cho $target (chỉ nhập 1 lần)" -AsSecureString
        $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($secPass)
        try {
            $plainPassword = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
        }
        finally {
            [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
        }

        [System.IO.File]::WriteAllText($AskPassCmd, "@echo %MOD08_SSH_PASS%`r`n", [System.Text.Encoding]::ASCII)
        $env:MOD08_SSH_PASS = $plainPassword
        $env:SSH_ASKPASS = $AskPassCmd
        $env:SSH_ASKPASS_REQUIRE = "force"
        $env:DISPLAY = "dummy:0"
    }

    Write-Host "==> [1/4] Đóng gói mã nguồn MOD-08 Ops Dashboard ..." -ForegroundColor Cyan
    $excludeArgs = @(
        "--exclude=node_modules",
        "--exclude=dist",
        "--exclude=.env"
    )

    Push-Location $ServiceDir
    try {
        & tar.exe -czf $LocalArchive @excludeArgs .
        if ($LASTEXITCODE -ne 0) {
            throw "tar.exe đóng gói thất bại (exit code $LASTEXITCODE)."
        }
    }
    finally {
        Pop-Location
    }

    $remoteScriptTemplate = @'
#!/usr/bin/env bash
set -euo pipefail

REMOTE_DIR="__REMOTE_DIR__"
REMOTE_ARCHIVE="__REMOTE_ARCHIVE__"
IMAGE_TAG="__IMAGE_TAG__"
USE_STDIN_SUDO="__USE_STDIN_SUDO__"

if [ "$USE_STDIN_SUDO" = "1" ]; then
    IFS= read -r SUDO_PASS
    printf '%s\n' "$SUDO_PASS" | sudo -S -p '' -v
    unset SUDO_PASS
else
    sudo -v
fi

sudo mkdir -p "$REMOTE_DIR"
sudo tar -xzf "$REMOTE_ARCHIVE" -C "$REMOTE_DIR"
rm -f "$REMOTE_ARCHIVE"
sudo chown -R "$(id -u):$(id -g)" "$REMOTE_DIR"

# Stop legacy container if still holding port 8080
sudo docker rm -f hyperdigit-mod08-ops-dashboard 2>/dev/null || true

cd "$REMOTE_DIR"
export IMAGE_TAG="$IMAGE_TAG"
sudo docker compose -f docker-compose.staging.yml up -d --build --remove-orphans
sleep 3
sudo docker compose -f docker-compose.staging.yml ps
'@

    $stdinSudoFlag = if ($usePasswordAuth) { "1" } else { "0" }
    $remoteScriptLf = $remoteScriptTemplate.Replace("__REMOTE_DIR__", $RemoteDir).Replace("__REMOTE_ARCHIVE__", $RemoteArchive).Replace("__IMAGE_TAG__", $ImageTag).Replace("__USE_STDIN_SUDO__", $stdinSudoFlag).Replace("`r`n", "`n")
    [System.IO.File]::WriteAllText($LocalRemoteScript, $remoteScriptLf, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "==> [2/4] Tải gói deploy lên ${target}:/tmp/ ..." -ForegroundColor Cyan
    & scp @scpBaseArgs $LocalArchive $LocalRemoteScript "${target}:/tmp/"
    if ($LASTEXITCODE -ne 0) {
        throw "SCP tải gói deploy thất bại."
    }

    Write-Host "==> [3/4] Build & khởi chạy MOD-08 Ops Dashboard trên $StagingHost:8080 ..." -ForegroundColor Cyan
    if ($usePasswordAuth) {
        $plainPassword | & ssh @sshBaseArgs -T $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    }
    else {
        & ssh @sshBaseArgs -t $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    }

    if ($LASTEXITCODE -ne 0) {
        throw "Triển khai MOD-08 trên Staging $StagingHost thất bại (exit code $LASTEXITCODE)."
    }

    Write-Host "==> [4/4] Hoàn tất! Truy cập MOD-08 Ops Dashboard tại: http://${StagingHost}:8080" -ForegroundColor Green
}
finally {
    $plainPassword = $null
    Remove-Item Env:MOD08_SSH_PASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS_REQUIRE -ErrorAction SilentlyContinue
    Remove-Item Env:DISPLAY -ErrorAction SilentlyContinue
    Remove-Item -Force $LocalArchive, $LocalRemoteScript, $AskPassCmd -ErrorAction SilentlyContinue
}

