<#
.SYNOPSIS
    Làm sạch toàn bộ dữ liệu test trên Staging ubuntusrv (10.10.10.7) trong 1 lần chạy.
.DESCRIPTION
    Chỉ cần nhập mật khẩu SSH/sudo ĐÚNG 1 LẦN DUY NHẤT (khi không dùng -SshKey).
    Thực hiện đồng bộ 5 bước trên 10.10.10.7 (GIỮ NGUYÊN auth_users, auth_roles, tt05_field_definitions, tt05_lookup_catalogs):
      1. PostgreSQL (hyperdigit): TRUNCATE qc_field_issues, tt05_packages, tt05_van_bans, tt05_hosos, tt05_phongs, ocr_documents, ocr_jobs, audit_logs
      2. RabbitMQ (/hyperbpo): purge ocr.queue.high/normal/low/dlq & ocr.results
      3. Redis: xóa cờ mod02:job:*:cancel & khóa hồ sơ *lock* (giữ nguyên heartbeat worker đang chạy)
      4. RustFS S3: xóa sạch object trong 4 bucket raw-scan, pdfa-clean, signed, packages-sip-aip-dip (giữ nguyên bucket)
      5. NVMe đệm: xóa sạch /var/tmp/ocr-nvme/*
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\reset-staging-data.ps1 -SshUser lamhn
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\reset-staging-data.ps1 -SshUser lamhn -Force
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SshUser,

    [string]$StagingHost = "10.10.10.7",
    [int]$SshPort = 22,
    [string]$SshKey = "",
    [switch]$IncludeWorkerConfigs,
    [switch]$Force
)

$ErrorActionPreference = "Stop"

if (-not $Force) {
    Write-Host "CẢNH BÁO: Sẽ XÓA TOÀN BỘ dữ liệu test (RustFS raw-scan/pdfa-clean/signed/packages-sip-aip-dip, PostgreSQL MOD-02→07, RabbitMQ queues, Redis locks/cancel flags, /var/tmp/ocr-nvme) trên $StagingHost!" -ForegroundColor Yellow
    Write-Host "(Giữ nguyên: tài khoản auth_users, vai trò auth_roles, cấu hình trường tt05_field_definitions & danh mục tt05_lookup_catalogs)" -ForegroundColor Cyan
    $confirm = Read-Host "Gõ YES để xác nhận tiếp tục"
    if ($confirm -ne "YES") {
        Write-Host "Đã hủy thao tác làm sạch." -ForegroundColor Gray
        exit 0
    }
}

$runId = [Guid]::NewGuid().ToString("N").Substring(0, 8)
$LocalRemoteScript = Join-Path $env:TEMP "hyperdigit-reset-$runId.sh"
$RemoteScriptPath = "/tmp/hyperdigit-reset-$runId.sh"
$AskPassCmd = Join-Path $env:TEMP "hyperdigit-reset-askpass-$runId.cmd"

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

        [System.IO.File]::WriteAllText($AskPassCmd, "@echo %RESET_SSH_PASS%`r`n", [System.Text.Encoding]::ASCII)
        $env:RESET_SSH_PASS = $plainPassword
        $env:SSH_ASKPASS = $AskPassCmd
        $env:SSH_ASKPASS_REQUIRE = "force"
        $env:DISPLAY = "dummy:0"
    }

    $remoteScriptTemplate = @'
#!/usr/bin/env bash
set -euo pipefail

USE_STDIN_SUDO="__USE_STDIN_SUDO__"
INCLUDE_WORKER_CONFIGS="__INCLUDE_WORKER_CONFIGS__"

if [ "${1:-}" != "--as-root" ]; then
    if [ "$USE_STDIN_SUDO" = "1" ]; then
        IFS= read -r SUDO_PASS
        printf '%s\n' "$SUDO_PASS" | sudo -S -p '' bash "$0" --as-root
        exit $?
    else
        exec sudo bash "$0" --as-root
    fi
fi

echo "==> [1/5] Làm sạch PostgreSQL (database: hyperdigit — MOD-02→MOD-07, giữ nguyên Auth & Field Schema) ..."
PG_CTR=$(docker ps --format "{{.Names}}" | grep -i postgres | head -n 1 || true)
if [ -n "$PG_CTR" ]; then
    if [ "$INCLUDE_WORKER_CONFIGS" = "1" ]; then
        TARGET_TABLES="ARRAY['qc_field_issues','tt05_packages','tt05_van_bans','tt05_hosos','tt05_phongs','ocr_documents','ocr_jobs','worker_configs','audit_logs']"
    else
        TARGET_TABLES="ARRAY['qc_field_issues','tt05_packages','tt05_van_bans','tt05_hosos','tt05_phongs','ocr_documents','ocr_jobs','audit_logs']"
    fi
    TRUNC_SQL="DO \$\$ DECLARE tbl text; existing text[]; BEGIN SELECT array_agg(t) INTO existing FROM unnest($TARGET_TABLES) AS t WHERE to_regclass('public.' || t) IS NOT NULL; IF existing IS NOT NULL THEN EXECUTE 'TRUNCATE TABLE ' || array_to_string(existing, ', ') || ' RESTART IDENTITY CASCADE'; RAISE NOTICE 'Truncated: %', array_to_string(existing, ', '); END IF; END \$\$;"
    docker exec "$PG_CTR" psql -U postgres -d hyperdigit -c "$TRUNC_SQL"
else
    echo "  [SKIP] Không tìm thấy container PostgreSQL."
fi

echo "==> [2/5] Purge các hàng đợi RabbitMQ (vhost: /hyperbpo) ..."
RABBIT_CTR=$(docker ps --format "{{.Names}}" | grep -i rabbitmq | head -n 1 || true)
if [ -n "$RABBIT_CTR" ]; then
    for q in ocr.queue.high ocr.queue.normal ocr.queue.low ocr.queue.dlq ocr.results mod03.ops.control.events; do
        docker exec "$RABBIT_CTR" rabbitmqctl purge_queue -p /hyperbpo "$q" 2>/dev/null || true
    done
else
    echo "  [SKIP] Không tìm thấy container RabbitMQ."
fi

echo "==> [3/5] Xóa cờ cancel & khóa hồ sơ trên Redis (giữ nguyên heartbeat worker) ..."
REDIS_CTR=$(docker ps --format "{{.Names}}" | grep -i redis | grep -iv insight | head -n 1 || true)
if [ -n "$REDIS_CTR" ]; then
    REDIS_PASS=$(docker inspect "$REDIS_CTR" --format '{{range .Args}}{{.}} {{end}}' | sed -n 's/.*--requirepass \([^ ]*\).*/\1/p' || true)
    for pattern in "mod02:job:*:cancel" "*hoso:lock*" "lock:hoso:*"; do
        if [ -n "$REDIS_PASS" ]; then
            KEYS=$(docker exec -e REDISCLI_AUTH="$REDIS_PASS" "$REDIS_CTR" redis-cli --raw KEYS "$pattern" || true)
            if [ -n "$KEYS" ]; then
                echo "$KEYS" | xargs -r -n 50 docker exec -e REDISCLI_AUTH="$REDIS_PASS" "$REDIS_CTR" redis-cli DEL
            fi
        else
            KEYS=$(docker exec "$REDIS_CTR" redis-cli --raw KEYS "$pattern" || true)
            if [ -n "$KEYS" ]; then
                echo "$KEYS" | xargs -r -n 50 docker exec "$REDIS_CTR" redis-cli DEL
            fi
        fi
    done
    echo "  Redis: đã dọn sạch cờ cancel & lock hồ sơ."
else
    echo "  [SKIP] Không tìm thấy container Redis."
fi

echo "==> [4/5] Làm sạch RustFS S3 buckets (raw-scan, pdfa-clean, signed, packages-sip-aip-dip) ..."
RUSTFS_CTR=$(docker ps --format "{{.Names}}" | grep -i rustfs | head -n 1 || true)
MOD02_CTR=$(docker ps --format "{{.Names}}" | grep -iE "ocr-node|mod02" | head -n 1 || true)
if [ -n "$RUSTFS_CTR" ] && [ -n "$MOD02_CTR" ]; then
    RUSTFS_AK=$(docker inspect "$RUSTFS_CTR" --format '{{range .Config.Env}}{{println .}}{{end}}' | grep -E '^RUSTFS_ACCESS_KEY=' | head -n 1 | cut -d= -f2-)
    RUSTFS_SK=$(docker inspect "$RUSTFS_CTR" --format '{{range .Config.Env}}{{println .}}{{end}}' | grep -E '^RUSTFS_SECRET_KEY=' | head -n 1 | cut -d= -f2-)
    docker exec -e CLEAN_AK="$RUSTFS_AK" -e CLEAN_SK="$RUSTFS_SK" "$MOD02_CTR" python -c '
import os, boto3
from botocore.config import Config
client = boto3.client(
    "s3",
    endpoint_url="http://10.10.10.7:9002",
    aws_access_key_id=os.environ["CLEAN_AK"],
    aws_secret_access_key=os.environ["CLEAN_SK"],
    region_name="us-east-1",
    config=Config(signature_version="s3v4", s3={"addressing_style": "path"}),
)
for bucket in ("raw-scan", "pdfa-clean", "signed", "packages-sip-aip-dip"):
    deleted = 0
    try:
        while True:
            resp = client.list_objects_v2(Bucket=bucket, MaxKeys=1000)
            objs = resp.get("Contents", [])
            if not objs:
                break
            client.delete_objects(Bucket=bucket, Delete={"Objects": [{"Key": o["Key"]} for o in objs]})
            deleted += len(objs)
        print(f"  RustFS bucket {bucket}: deleted {deleted} object(s).")
    except Exception as exc:
        print(f"  [WARN] Bucket {bucket}: {exc}")
'
else
    echo "  [SKIP] Thiếu container RustFS hoặc MOD-02 để dọn S3 tự động."
fi

echo "==> [5/5] Dọn sạch vùng đệm NVMe /var/tmp/ocr-nvme/* ..."
rm -rf /var/tmp/ocr-nvme/*
echo "DONE_RESET_STAGING"
'@

    $stdinSudoFlag = if ($usePasswordAuth) { "1" } else { "0" }
    $workerCfgFlag = if ($IncludeWorkerConfigs) { "1" } else { "0" }
    $remoteScriptLf = $remoteScriptTemplate.Replace("__USE_STDIN_SUDO__", $stdinSudoFlag).Replace("__INCLUDE_WORKER_CONFIGS__", $workerCfgFlag).Replace("`r`n", "`n")
    [System.IO.File]::WriteAllText($LocalRemoteScript, $remoteScriptLf, (New-Object System.Text.UTF8Encoding($false)))

    & scp @scpBaseArgs $LocalRemoteScript "${target}:${RemoteScriptPath}"
    if ($LASTEXITCODE -ne 0) {
        throw "SCP tải script lên Staging thất bại."
    }

    if ($usePasswordAuth) {
        $plainPassword | & ssh @sshBaseArgs -T $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    }
    else {
        & ssh @sshBaseArgs -t $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    }

    if ($LASTEXITCODE -ne 0) {
        throw "Làm sạch Staging thất bại (exit code $LASTEXITCODE)."
    }

    Write-Host "==> Hệ thống Staging ($StagingHost) đã sạch trắng 100%, sẵn sàng test!" -ForegroundColor Green
}
finally {
    $plainPassword = $null
    Remove-Item Env:RESET_SSH_PASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS_REQUIRE -ErrorAction SilentlyContinue
    Remove-Item Env:DISPLAY -ErrorAction SilentlyContinue
    Remove-Item -Force $LocalRemoteScript, $AskPassCmd -ErrorAction SilentlyContinue
}

