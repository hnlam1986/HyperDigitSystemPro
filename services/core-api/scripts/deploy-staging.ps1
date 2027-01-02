<#
.SYNOPSIS
    Deploy MOD-04 Metadata & Indexing API (.NET 10, port 5040) lên Staging ubuntusrv (10.10.10.7).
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
    [string]$RemoteDir = "/opt/docker/core-api",
    [string]$ImageTag = "1.0.0"
)

$ErrorActionPreference = "Stop"

$ServiceDir = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$runId = [Guid]::NewGuid().ToString("N").Substring(0, 8)
$ArchiveName = "mod04-api-bundle-$runId.tar.gz"
$LocalArchive = Join-Path $env:TEMP $ArchiveName
$RemoteArchive = "/tmp/$ArchiveName"
$LocalRemoteScript = Join-Path $env:TEMP "mod04-api-deploy-$runId.sh"
$RemoteScriptPath = "/tmp/mod04-api-deploy-$runId.sh"
$AskPassCmd = Join-Path $env:TEMP "mod04-api-askpass-$runId.cmd"

$sshBaseArgs = @("-p", "$SshPort", "-o", "ConnectTimeout=10")
$scpBaseArgs = @("-P", "$SshPort", "-o", "ConnectTimeout=10")
$usePasswordAuth = $false
$plainPassword = $null

if (-not [string]::IsNullOrWhiteSpace($SshKey)) {
    if (-not (Test-Path $SshKey)) { throw "Không tìm thấy SSH key tại: $SshKey" }
    $sshBaseArgs += @("-i", $SshKey)
    $scpBaseArgs += @("-i", $SshKey)
} else {
    $usePasswordAuth = $true
}

$target = "$SshUser@$StagingHost"

try {
    if ($usePasswordAuth) {
        $secPass = Read-Host "Nhập mật khẩu SSH/sudo cho $target (chỉ nhập 1 lần)" -AsSecureString
        $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($secPass)
        try { $plainPassword = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
        finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }

        [System.IO.File]::WriteAllText($AskPassCmd, "@echo %MOD04_API_SSH_PASS%`r`n", [System.Text.Encoding]::ASCII)
        $env:MOD04_API_SSH_PASS = $plainPassword
        $env:SSH_ASKPASS = $AskPassCmd
        $env:SSH_ASKPASS_REQUIRE = "force"
        $env:DISPLAY = "dummy:0"
    }

    Write-Host "==> [1/4] Đóng gói mã nguồn MOD-04 Indexing API ..." -ForegroundColor Cyan
    Push-Location $ServiceDir
    try {
        & tar.exe -czf $LocalArchive --exclude=.env --exclude=bin --exclude=obj .
        if ($LASTEXITCODE -ne 0) { throw "tar.exe đóng gói thất bại (exit code $LASTEXITCODE)." }
    } finally { Pop-Location }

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

# Auto-migrate .env from legacy /opt/docker/mod04-indexing-api if present
if [ ! -f "$REMOTE_DIR/.env" ] && [ -f "/opt/docker/mod04-indexing-api/.env" ]; then
    sudo cp "/opt/docker/mod04-indexing-api/.env" "$REMOTE_DIR/.env"
    sudo chmod 600 "$REMOTE_DIR/.env"
fi

# Stop legacy container if running on port 5040
sudo docker rm -f hyperdigit-mod04-indexing-api 2>/dev/null || true

if [ ! -f "$REMOTE_DIR/.env" ]; then
    sudo tee "$REMOTE_DIR/.env" > /dev/null <<'ENVEOF'
ASPNETCORE_ENVIRONMENT=Production
IndexingApi__PostgresConnectionString=Host=10.10.10.7;Port=5432;Database=hyperdigit;Username=mod03_app;Password=CHANGE_ME_PG_PASS
IndexingApi__RedisConnectionString=10.10.10.7:6379,password=CHANGE_ME_REDIS_PASS,abortConnect=false
IndexingApi__S3EndpointUrl=http://10.10.10.7:9002
IndexingApi__S3AccessKey=mod02-ocr
IndexingApi__S3SecretKey=CHANGE_ME_RUSTFS_SECRET
IndexingApi__S3Region=us-east-1
IndexingApi__S3BucketClean=pdfa-clean
IndexingApi__LockTtlSeconds=600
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
sudo docker compose -f docker-compose.staging.yml logs --tail 25
'@

    $stdinSudoFlag = if ($usePasswordAuth) { "1" } else { "0" }
    $remoteScriptLf = $remoteScriptTemplate.Replace("__REMOTE_DIR__", $RemoteDir).Replace("__REMOTE_ARCHIVE__", $RemoteArchive).Replace("__IMAGE_TAG__", $ImageTag).Replace("__USE_STDIN_SUDO__", $stdinSudoFlag).Replace("`r`n", "`n")
    [System.IO.File]::WriteAllText($LocalRemoteScript, $remoteScriptLf, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "==> [2/4] Tải gói deploy + script lên ${target}:/tmp/ ..." -ForegroundColor Cyan
    & scp @scpBaseArgs $LocalArchive $LocalRemoteScript "${target}:/tmp/"
    if ($LASTEXITCODE -ne 0) { throw "SCP tải gói deploy thất bại." }

    Write-Host "==> [3/4] Giải nén, build image và chạy container MOD-04 API trên $StagingHost ..." -ForegroundColor Cyan
    if ($usePasswordAuth) {
        $plainPassword | & ssh @sshBaseArgs -T $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    } else {
        & ssh @sshBaseArgs -t $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    }
    if ($LASTEXITCODE -ne 0) { throw "Triển khai MOD-04 API trên $StagingHost thất bại." }

    Write-Host "==> [4/4] Hoàn tất deploy MOD-04 Indexing API (http://${StagingHost}:5040/swagger)!" -ForegroundColor Green
}
finally {
    $plainPassword = $null
    Remove-Item Env:MOD04_API_SSH_PASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS_REQUIRE -ErrorAction SilentlyContinue
    Remove-Item Env:DISPLAY -ErrorAction SilentlyContinue
    Remove-Item -Force $LocalArchive, $LocalRemoteScript, $AskPassCmd -ErrorAction SilentlyContinue
}

