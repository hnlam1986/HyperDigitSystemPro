<#
.SYNOPSIS
    Script Deploy tổng cho toàn bộ hệ thống HyperDigitSystemPro lên Staging ubuntusrv (10.10.10.7).
.DESCRIPTION
    Chỉ cần nhập mật khẩu SSH/sudo ĐÚNG 1 LẦN DUY NHẤT để đóng gói, tải lên và deploy đồng bộ
    cả 4 service ứng dụng:
      - mod02       : hyperdigit-mod02-ocr-worker (OCR/MRC GPU Hybrid)
      - mod03       : hyperdigit-mod03-orchestrator (:5030)
      - core-api    : hyperdigit-core-api (:5040 — MOD-04/05/06/07)
      - web-portal  : hyperdigit-web-portal (:8080 — Unified Portal MOD-08/04/05/06/07)
.EXAMPLE
    # Deploy toàn bộ 4 service (mặc định):
    powershell -ExecutionPolicy Bypass -File D:\HyperBPO\HyperDigitSystemPro\scripts\deploy-all-staging.ps1 -SshUser lamhn
.EXAMPLE
    # Chỉ deploy core-api và web-portal:
    powershell -ExecutionPolicy Bypass -File D:\HyperBPO\HyperDigitSystemPro\scripts\deploy-all-staging.ps1 -SshUser lamhn -Services core-api,web-portal
.EXAMPLE
    # Deploy tất cả kèm đồng bộ model ONNX cho MOD-02:
    powershell -ExecutionPolicy Bypass -File D:\HyperBPO\HyperDigitSystemPro\scripts\deploy-all-staging.ps1 -SshUser lamhn -SyncModels
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SshUser,

    [string[]]$Services = @("mod02", "mod03", "core-api", "web-portal"),
    [string]$StagingHost = "10.10.10.7",
    [int]$SshPort = 22,
    [string]$SshKey = "",
    [string]$ImageTag = "1.0.0",
    [switch]$SyncModels
)

$ErrorActionPreference = "Stop"

$RootDir = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$ServicesRoot = Join-Path $RootDir "services"

# Normalize comma-separated input if user passes "core-api,web-portal" as a single string
$selected = @()
foreach ($entry in $Services) {
    foreach ($tok in $entry.Split(",")) {
        $norm = $tok.Trim().ToLowerInvariant()
        if ($norm) { $selected += $norm }
    }
}
$selected = $selected | Select-Object -Unique

$validMap = @{
    "mod02" = @{
        Name      = "MOD-02 OCR Worker (GPU Hybrid)"
        LocalDir  = Join-Path $ServicesRoot "mod02-ocr-worker"
        RemoteDir = "/opt/docker/mod02-ocr-worker"
        Excludes  = @("--exclude=.venv", "--exclude=.env", "--exclude=.tmp-nvme", "--exclude=.pytest_cache", "--exclude=__pycache__", "--exclude=*.pyc")
    }
    "mod03" = @{
        Name      = "MOD-03 Orchestrator (:5030)"
        LocalDir  = Join-Path $ServicesRoot "mod03-orchestrator"
        RemoteDir = "/opt/docker/mod03-orchestrator"
        Excludes  = @("--exclude=.env", "--exclude=bin", "--exclude=obj")
    }
    "core-api" = @{
        Name      = "Core API — MOD-04/05/06/07 (:5040)"
        LocalDir  = Join-Path $ServicesRoot "core-api"
        RemoteDir = "/opt/docker/core-api"
        Excludes  = @("--exclude=.env", "--exclude=bin", "--exclude=obj")
    }
    "web-portal" = @{
        Name      = "Unified Web Portal — MOD-08/04/05/06/07 (:8080)"
        LocalDir  = Join-Path $ServicesRoot "web-portal"
        RemoteDir = "/opt/docker/web-portal"
        Excludes  = @("--exclude=node_modules", "--exclude=dist", "--exclude=.env")
    }
}

foreach ($s in $selected) {
    if (-not $validMap.ContainsKey($s)) {
        throw "Service không hợp lệ: '$s'. Các giá trị hợp lệ: mod02, mod03, core-api, web-portal."
    }
    if (-not (Test-Path $validMap[$s].LocalDir)) {
        throw "Không tìm thấy thư mục mã nguồn: $($validMap[$s].LocalDir)"
    }
}

$runId = [Guid]::NewGuid().ToString("N").Substring(0, 8)
$LocalRemoteScript = Join-Path $env:TEMP "hyperdigit-deploy-all-$runId.sh"
$RemoteScriptPath = "/tmp/hyperdigit-deploy-all-$runId.sh"
$AskPassCmd = Join-Path $env:TEMP "hyperdigit-all-askpass-$runId.cmd"
$localFilesToClean = @($LocalRemoteScript, $AskPassCmd)
$scpPayloadFiles = @()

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
    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host " HyperDigitSystemPro — Deploy Tổng lên Staging ($StagingHost)" -ForegroundColor Cyan
    Write-Host " Services: $($selected -join ', ')" -ForegroundColor Cyan
    Write-Host "============================================================" -ForegroundColor Cyan

    if ($usePasswordAuth) {
        $secPass = Read-Host "Nhập mật khẩu SSH/sudo cho $target (chỉ nhập ĐÚNG 1 LẦN)" -AsSecureString
        $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($secPass)
        try { $plainPassword = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
        finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }

        [System.IO.File]::WriteAllText($AskPassCmd, "@echo %HYPERDIGIT_ALL_SSH_PASS%`r`n", [System.Text.Encoding]::ASCII)
        $env:HYPERDIGIT_ALL_SSH_PASS = $plainPassword
        $env:SSH_ASKPASS = $AskPassCmd
        $env:SSH_ASKPASS_REQUIRE = "force"
        $env:DISPLAY = "dummy:0"
    }

    Write-Host "`n==> [1/4] Đóng gói mã nguồn các service đã chọn ..." -ForegroundColor Cyan
    foreach ($svc in $selected) {
        $meta = $validMap[$svc]
        $archiveName = "hd-$svc-$runId.tar.gz"
        $localArchive = Join-Path $env:TEMP $archiveName
        $localFilesToClean += $localArchive
        $scpPayloadFiles += $localArchive

        $exArgs = @($meta.Excludes)
        if ($svc -eq "mod02" -and -not $SyncModels) {
            $exArgs += "--exclude=models"
        }

        Write-Host "  - Đóng gói $svc ($($meta.Name)) ..." -ForegroundColor Gray
        Push-Location $meta.LocalDir
        try {
            & tar.exe -czf $localArchive @exArgs .
            if ($LASTEXITCODE -ne 0) { throw "tar.exe đóng gói $svc thất bại (exit code $LASTEXITCODE)." }
        } finally { Pop-Location }
    }

    # Build unified remote bash script executed in 1 single SSH session
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine('#!/usr/bin/env bash')
    [void]$sb.AppendLine('set -euo pipefail')
    [void]$sb.AppendLine("IMAGE_TAG=`"$ImageTag`"")
    [void]$sb.AppendLine("export IMAGE_TAG")
    [void]$sb.AppendLine("USE_STDIN_SUDO=`"$(if ($usePasswordAuth) { '1' } else { '0' })`"")
    [void]$sb.AppendLine('if [ "${1:-}" != "--as-root" ]; then')
    [void]$sb.AppendLine('    ORIG_UID="$(id -u)"')
    [void]$sb.AppendLine('    ORIG_GID="$(id -g)"')
    [void]$sb.AppendLine('    if [ "$USE_STDIN_SUDO" = "1" ]; then')
    [void]$sb.AppendLine('        IFS= read -r SUDO_PASS')
    [void]$sb.AppendLine('        printf "%s\n" "$SUDO_PASS" | sudo -S -p "" bash "$0" --as-root "$ORIG_UID" "$ORIG_GID"')
    [void]$sb.AppendLine('        exit $?')
    [void]$sb.AppendLine('    else')
    [void]$sb.AppendLine('        exec sudo bash "$0" --as-root "$ORIG_UID" "$ORIG_GID"')
    [void]$sb.AppendLine('    fi')
    [void]$sb.AppendLine('fi')
    [void]$sb.AppendLine('ORIG_UID="${2:-0}"')
    [void]$sb.AppendLine('ORIG_GID="${3:-0}"')
    [void]$sb.AppendLine('WARNINGS=()')

    foreach ($svc in $selected) {
        $meta = $validMap[$svc]
        $remoteDir = $meta.RemoteDir
        $remoteArchive = "/tmp/hd-$svc-$runId.tar.gz"
        [void]$sb.AppendLine("")
        [void]$sb.AppendLine("echo `"--- [DEPLOY] $svc ($($meta.Name)) -> $remoteDir ---`"")
        [void]$sb.AppendLine("sudo mkdir -p `"$remoteDir`"")
        [void]$sb.AppendLine("sudo tar -xzf `"$remoteArchive`" -C `"$remoteDir`"")
        [void]$sb.AppendLine("rm -f `"$remoteArchive`"")

        if ($svc -eq "mod02") {
            [void]$sb.AppendLine('sudo mkdir -p /var/tmp/ocr-nvme /opt/mod02/models')
            if ($SyncModels) {
                [void]$sb.AppendLine("if [ -d `"$remoteDir/models`" ] && [ -n `"`$(ls -A `"$remoteDir/models`" 2>/dev/null)`" ]; then sudo cp -f `"$remoteDir/models/`"* /opt/mod02/models/; fi")
            }
            [void]$sb.AppendLine('sudo chown -R 10001:10001 /var/tmp/ocr-nvme')
            [void]$sb.AppendLine('sudo chmod -R a+rX /opt/mod02/models')
        }
        elseif ($svc -eq "core-api") {
            [void]$sb.AppendLine("if [ ! -f `"$remoteDir/.env`" ] && [ -f `"/opt/docker/mod04-indexing-api/.env`" ]; then sudo cp `"/opt/docker/mod04-indexing-api/.env`" `"$remoteDir/.env`"; sudo chmod 600 `"$remoteDir/.env`"; fi")
            [void]$sb.AppendLine('sudo docker rm -f hyperdigit-mod04-indexing-api 2>/dev/null || true')
            [void]$sb.AppendLine("if [ ! -f `"$remoteDir/.env`" ]; then")
            [void]$sb.AppendLine("    sudo tee `"$remoteDir/.env`" > /dev/null <<'ENVEOF'")
            [void]$sb.AppendLine('ASPNETCORE_ENVIRONMENT=Production')
            [void]$sb.AppendLine('IndexingApi__PostgresConnectionString=Host=10.10.10.7;Port=5432;Database=hyperdigit;Username=mod03_app;Password=CHANGE_ME_PG_PASS')
            [void]$sb.AppendLine('IndexingApi__RedisConnectionString=10.10.10.7:6379,password=CHANGE_ME_REDIS_PASS,abortConnect=false')
            [void]$sb.AppendLine('IndexingApi__S3EndpointUrl=http://10.10.10.7:9002')
            [void]$sb.AppendLine('IndexingApi__S3AccessKey=mod02-ocr')
            [void]$sb.AppendLine('IndexingApi__S3SecretKey=CHANGE_ME_RUSTFS_SECRET')
            [void]$sb.AppendLine('IndexingApi__S3Region=us-east-1')
            [void]$sb.AppendLine('IndexingApi__S3BucketClean=pdfa-clean')
            [void]$sb.AppendLine('IndexingApi__S3BucketSigned=signed')
            [void]$sb.AppendLine('IndexingApi__S3BucketPackages=packages-sip-aip-dip')
            [void]$sb.AppendLine('IndexingApi__LockTtlSeconds=600')
            [void]$sb.AppendLine('ENVEOF')
            [void]$sb.AppendLine("    chown `"`${ORIG_UID}:`${ORIG_GID}`" `"$remoteDir/.env`" && chmod 600 `"$remoteDir/.env`"")
            [void]$sb.AppendLine('fi')
        }
        elseif ($svc -eq "web-portal") {
            [void]$sb.AppendLine("chown -R `"`${ORIG_UID}:`${ORIG_GID}`" `"$remoteDir`"")
            [void]$sb.AppendLine('docker rm -f hyperdigit-mod08-ops-dashboard 2>/dev/null || true')
        }

        [void]$sb.AppendLine("cd `"$remoteDir`"")
        [void]$sb.AppendLine('sudo docker compose -f docker-compose.staging.yml build')
        if ($svc -eq "web-portal") {
            [void]$sb.AppendLine('sudo docker compose -f docker-compose.staging.yml up -d --remove-orphans')
        } else {
            [void]$sb.AppendLine("if [ -f `"$remoteDir/.env`" ] && sudo grep -q `"CHANGE_ME_`" `"$remoteDir/.env`"; then")
            [void]$sb.AppendLine("    WARNINGS+=(`"${svc}: $remoteDir/.env còn giá trị CHANGE_ME_ — chưa khởi chạy container.`")")
            [void]$sb.AppendLine("else")
            [void]$sb.AppendLine('    sudo docker compose -f docker-compose.staging.yml up -d --remove-orphans')
            [void]$sb.AppendLine('fi')
        }
    }

    [void]$sb.AppendLine("")
    [void]$sb.AppendLine('sleep 4')
    [void]$sb.AppendLine('echo ""')
    [void]$sb.AppendLine('echo "=== TRẠNG THÁI CÁC CONTAINER HYPERDIGIT ==="')
    [void]$sb.AppendLine('sudo docker ps --filter "name=hyperdigit-" --format "table {{.Names}}\t{{.Status}}\t{{.Ports}}"')
    [void]$sb.AppendLine('if [ ${#WARNINGS[@]} -gt 0 ]; then')
    [void]$sb.AppendLine('    echo ""')
    [void]$sb.AppendLine('    echo "!!! CẢNH BÁO CẦN HOÀN TẤT .env !!!"')
    [void]$sb.AppendLine('    for w in "${WARNINGS[@]}"; do echo "  - $w"; done')
    [void]$sb.AppendLine('fi')

    $remoteScriptLf = $sb.ToString().Replace("`r`n", "`n")
    [System.IO.File]::WriteAllText($LocalRemoteScript, $remoteScriptLf, (New-Object System.Text.UTF8Encoding($false)))
    $scpPayloadFiles += $LocalRemoteScript

    Write-Host "`n==> [2/4] Tải toàn bộ gói deploy lên ${target}:/tmp/ (1 lượt SCP) ..." -ForegroundColor Cyan
    & scp @scpBaseArgs @scpPayloadFiles "${target}:/tmp/"
    if ($LASTEXITCODE -ne 0) { throw "SCP tải gói deploy thất bại." }

    Write-Host "`n==> [3/4] Build & khởi chạy toàn bộ service trên $StagingHost (1 phiên SSH) ..." -ForegroundColor Cyan
    if ($usePasswordAuth) {
        $plainPassword | & ssh @sshBaseArgs -T $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    } else {
        & ssh @sshBaseArgs -t $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    }
    if ($LASTEXITCODE -ne 0) { throw "Deploy tổng lên $StagingHost thất bại (exit code $LASTEXITCODE)." }

    Write-Host "`n==> [4/4] HOÀN TẤT DEPLOY TỔNG!" -ForegroundColor Green
    Write-Host "  - Unified Web Portal (MOD-08/04/05/06/07) : http://${StagingHost}:8080/" -ForegroundColor Green
    Write-Host "  - Swagger MOD-03 Orchestrator             : http://${StagingHost}:5030/swagger" -ForegroundColor Green
    Write-Host "  - Swagger Core API (MOD-04/05/06/07)      : http://${StagingHost}:5040/swagger" -ForegroundColor Green
}
finally {
    $plainPassword = $null
    Remove-Item Env:HYPERDIGIT_ALL_SSH_PASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS_REQUIRE -ErrorAction SilentlyContinue
    Remove-Item Env:DISPLAY -ErrorAction SilentlyContinue
    foreach ($f in $localFilesToClean) {
        Remove-Item -Force $f -ErrorAction SilentlyContinue
    }
}
