<#
.SYNOPSIS
    Deploy MOD-02 OCR Worker lên môi trường Staging ubuntusrv (10.10.10.7).
.DESCRIPTION
    Chỉ cần nhập mật khẩu SSH/sudo ĐÚNG 1 LẦN DUY NHẤT (khi không dùng -SshKey).
    Gộp toàn bộ mã nguồn (+ models nếu bật -SyncModels) vào 1 gói duy nhất, tải lên
    /opt/docker/mod02-ocr-worker/ trên 10.10.10.7, build Docker image và khởi chạy container.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\deploy-staging.ps1 -SshUser ubuntu -SyncModels
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SshUser,

    [string]$StagingHost = "10.10.10.7",
    [int]$SshPort = 22,
    [string]$SshKey = "",
    [string]$RemoteDir = "/opt/docker/mod02-ocr-worker",
    [string]$ImageTag = "1.0.0",
    [switch]$SyncModels
)

$ErrorActionPreference = "Stop"

$ServiceDir = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$runId = [Guid]::NewGuid().ToString("N").Substring(0, 8)
$ArchiveName = "mod02-deploy-bundle-$runId.tar.gz"
$LocalArchive = Join-Path $env:TEMP $ArchiveName
$RemoteArchive = "/tmp/$ArchiveName"
$LocalRemoteScript = Join-Path $env:TEMP "mod02-remote-deploy-$runId.sh"
$RemoteScriptPath = "/tmp/mod02-remote-deploy-$runId.sh"
$AskPassCmd = Join-Path $env:TEMP "mod02-askpass-$runId.cmd"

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

        [System.IO.File]::WriteAllText($AskPassCmd, "@echo %MOD02_SSH_PASS%`r`n", [System.Text.Encoding]::ASCII)
        $env:MOD02_SSH_PASS = $plainPassword
        $env:SSH_ASKPASS = $AskPassCmd
        $env:SSH_ASKPASS_REQUIRE = "force"
        $env:DISPLAY = "dummy:0"
    }

    Write-Host "==> [1/4] Đóng gói mã nguồn MOD-02 (SyncModels=$($SyncModels.IsPresent)) ..." -ForegroundColor Cyan
    $excludeArgs = @(
        "--exclude=.venv",
        "--exclude=.env",
        "--exclude=.tmp-nvme",
        "--exclude=.pytest_cache",
        "--exclude=__pycache__",
        "--exclude=*.pyc"
    )
    if (-not $SyncModels) {
        $excludeArgs += "--exclude=models"
    }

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
SYNC_MODELS="__SYNC_MODELS__"
USE_STDIN_SUDO="__USE_STDIN_SUDO__"

if [ "$USE_STDIN_SUDO" = "1" ]; then
    IFS= read -r SUDO_PASS
    printf '%s\n' "$SUDO_PASS" | sudo -S -p '' -v
    unset SUDO_PASS
else
    sudo -v
fi

sudo mkdir -p "$REMOTE_DIR" /var/tmp/ocr-nvme /opt/mod02/models
sudo tar -xzf "$REMOTE_ARCHIVE" -C "$REMOTE_DIR"
rm -f "$REMOTE_ARCHIVE"

if [ "$SYNC_MODELS" = "1" ] && [ -d "$REMOTE_DIR/models" ] && [ -n "$(ls -A "$REMOTE_DIR/models" 2>/dev/null)" ]; then
    sudo cp -f "$REMOTE_DIR/models/"* /opt/mod02/models/
fi

# User non-root trong container MOD-02 có UID/GID 10001
sudo chown -R 10001:10001 /var/tmp/ocr-nvme
sudo chmod -R a+rX /opt/mod02/models

if [ ! -f "$REMOTE_DIR/.env" ]; then
    sudo tee "$REMOTE_DIR/.env" > /dev/null <<'ENVEOF'
CONTAINER_NAME=hyperdigit-mod02-ocr-worker
NODE_ID=ocr-node-staging-01
TZ=Asia/Ho_Chi_Minh
NVME_TMP_DIR=/var/tmp/ocr-nvme
MODELS_DIR=/opt/mod02/models
OCR_PROCESSES=4
CPU_CORES_AFFINITY=0-15
MEM_LIMIT=48g
QUEUE_PREFETCH=8
SCHEDULE_WINDOW=00:00-23:59
ACCEPT_NEW_JOBS=true
HEARTBEAT_INTERVAL_SEC=10
HEARTBEAT_TTL_SEC=30

S3_ENDPOINT_URL=http://10.10.10.7:9002
S3_ACCESS_KEY=mod02-ocr
S3_SECRET_KEY=CHANGE_ME_RUSTFS_SECRET
S3_REGION=us-east-1
S3_VERIFY_SSL=false
S3_BUCKET_RAW=raw-scan
S3_BUCKET_CLEAN=pdfa-clean

RABBITMQ_HOST=10.10.10.7
RABBITMQ_PORT=5672
RABBITMQ_USER=CHANGE_ME_RABBITMQ_USER
RABBITMQ_PASSWORD=CHANGE_ME_RABBITMQ_PASS
RABBITMQ_VHOST=/hyperbpo

REDIS_HOST=10.10.10.7
REDIS_PORT=6379
REDIS_PASSWORD=CHANGE_ME_REDIS_PASS
REDIS_DB=0

SPLIT_LOW_CONFIDENCE_THRESHOLD=0.95
DEFAULT_TARGET_MAX_KB=200
VERAPDF_CLI_PATH=/opt/verapdf/verapdf
VERAPDF_PROFILE=2b
VERAPDF_TIMEOUT_SEC=60
ENVEOF
    sudo chown "$(id -u):$(id -g)" "$REMOTE_DIR/.env"
    sudo chmod 600 "$REMOTE_DIR/.env"
    echo "FIRST_TIME_ENV_CREATED"
fi

cd "$REMOTE_DIR"
export IMAGE_TAG="$IMAGE_TAG"
sudo docker compose -f docker-compose.staging.yml build

if sudo grep -q "CHANGE_ME_" "$REMOTE_DIR/.env"; then
    echo "WARNING: $REMOTE_DIR/.env còn giá trị CHANGE_ME_. Hãy điền mật khẩu thật rồi chạy:"
    echo "  cd $REMOTE_DIR && sudo docker compose -f docker-compose.staging.yml up -d"
    exit 0
fi

sudo docker compose -f docker-compose.staging.yml up -d --remove-orphans
sleep 5
sudo docker compose -f docker-compose.staging.yml ps
sudo docker compose -f docker-compose.staging.yml logs --tail 30
'@

    $syncFlag = if ($SyncModels) { "1" } else { "0" }
    $stdinSudoFlag = if ($usePasswordAuth) { "1" } else { "0" }
    $remoteScriptLf = $remoteScriptTemplate.Replace("__REMOTE_DIR__", $RemoteDir).Replace("__REMOTE_ARCHIVE__", $RemoteArchive).Replace("__IMAGE_TAG__", $ImageTag).Replace("__SYNC_MODELS__", $syncFlag).Replace("__USE_STDIN_SUDO__", $stdinSudoFlag).Replace("`r`n", "`n")
    [System.IO.File]::WriteAllText($LocalRemoteScript, $remoteScriptLf, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "==> [2/4] Tải gói deploy + script lên ${target}:/tmp/ ..." -ForegroundColor Cyan
    & scp @scpBaseArgs $LocalArchive $LocalRemoteScript "${target}:/tmp/"
    if ($LASTEXITCODE -ne 0) {
        throw "SCP tải gói deploy thất bại."
    }

    Write-Host "==> [3/4] Giải nén, cấp quyền, build image và khởi chạy container trên $StagingHost ..." -ForegroundColor Cyan
    if ($usePasswordAuth) {
        $plainPassword | & ssh @sshBaseArgs -T $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    }
    else {
        & ssh @sshBaseArgs -t $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    }

    if ($LASTEXITCODE -ne 0) {
        throw "Triển khai trên Staging $StagingHost thất bại (exit code $LASTEXITCODE)."
    }

    Write-Host "==> [4/4] Hoàn tất deploy MOD-02 lên Staging ($StagingHost)!" -ForegroundColor Green
}
finally {
    $plainPassword = $null
    Remove-Item Env:MOD02_SSH_PASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS_REQUIRE -ErrorAction SilentlyContinue
    Remove-Item Env:DISPLAY -ErrorAction SilentlyContinue
    Remove-Item -Force $LocalArchive, $LocalRemoteScript, $AskPassCmd -ErrorAction SilentlyContinue
}
