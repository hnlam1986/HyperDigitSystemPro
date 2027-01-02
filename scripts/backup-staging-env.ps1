<#
.SYNOPSIS
    Sao lưu toàn bộ file .env của các stack/module trên Staging ubuntusrv (10.10.10.7) về máy local.
.DESCRIPTION
    Chỉ cần nhập mật khẩu SSH/sudo ĐÚNG 1 LẦN DUY NHẤT.
    Thu gom toàn bộ /opt/docker/*/.env (PostgreSQL, RustFS, RabbitMQ, Redis, MOD-02, MOD-03, Core API...)
    vào 1 gói nén có gắn timestamp tại D:\HyperBPO\Backups\staging-env\ (nằm ngoài repo Git để đảm bảo bảo mật),
    đồng thời dọn sạch file tạm trên /tmp/ của server ngay sau khi tải về.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File D:\HyperBPO\HyperDigitSystemPro\scripts\backup-staging-env.ps1 -SshUser lamhn
.EXAMPLE
    # Lưu vào thư mục tùy chọn và giải nén sẵn để xem/đối chiếu:
    powershell -ExecutionPolicy Bypass -File D:\HyperBPO\HyperDigitSystemPro\scripts\backup-staging-env.ps1 -SshUser lamhn -OutputDir "D:\HyperBPO\Backups\staging-env" -Extract
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SshUser,

    [string]$StagingHost = "10.10.10.7",
    [int]$SshPort = 22,
    [string]$SshKey = "",
    [string]$OutputDir = "D:\HyperBPO\Backups\staging-env",
    [switch]$Extract
)

$ErrorActionPreference = "Stop"

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$ts = Get-Date -Format "yyyyMMdd_HHmmss"
$runId = [Guid]::NewGuid().ToString("N").Substring(0, 8)
$ArchiveName = "staging-env-backup-$ts.tar.gz"
$RemoteArchive = "/tmp/$ArchiveName"
$LocalArchive = Join-Path $OutputDir $ArchiveName
$LocalRemoteScript = Join-Path $env:TEMP "hd-env-backup-$runId.sh"
$RemoteScriptPath = "/tmp/hd-env-backup-$runId.sh"
$AskPassCmd = Join-Path $env:TEMP "hd-env-backup-askpass-$runId.cmd"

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

        [System.IO.File]::WriteAllText($AskPassCmd, "@echo %HD_ENV_BK_PASS%`r`n", [System.Text.Encoding]::ASCII)
        $env:HD_ENV_BK_PASS = $plainPassword
        $env:SSH_ASKPASS = $AskPassCmd
        $env:SSH_ASKPASS_REQUIRE = "force"
        $env:DISPLAY = "dummy:0"
    }

    $remoteScriptTemplate = @'
#!/usr/bin/env bash
set -euo pipefail

REMOTE_ARCHIVE="__REMOTE_ARCHIVE__"
USE_STDIN_SUDO="__USE_STDIN_SUDO__"

if [ "${1:-}" != "--as-root" ]; then
    ORIG_UID="$(id -u)"
    ORIG_GID="$(id -g)"
    if [ "$USE_STDIN_SUDO" = "1" ]; then
        IFS= read -r SUDO_PASS
        printf '%s\n' "$SUDO_PASS" | sudo -S -p '' bash "$0" --as-root "$ORIG_UID" "$ORIG_GID"
        exit $?
    else
        exec sudo bash "$0" --as-root "$ORIG_UID" "$ORIG_GID"
    fi
fi

ORIG_UID="${2:-0}"
ORIG_GID="${3:-0}"

cd /opt/docker
mapfile -t ENV_FILES < <(find . -maxdepth 3 -type f -name ".env" | sed 's|^\./||' | sort)

if [ ${#ENV_FILES[@]} -eq 0 ]; then
    echo "NO_ENV_FILES_FOUND"
    exit 1
fi

echo "==> Tìm thấy ${#ENV_FILES[@]} file .env trên /opt/docker:"
for f in "${ENV_FILES[@]}"; do
    echo "  - /opt/docker/$f"
done

tar -czf "$REMOTE_ARCHIVE" "${ENV_FILES[@]}"
chown "${ORIG_UID}:${ORIG_GID}" "$REMOTE_ARCHIVE"
chmod 600 "$REMOTE_ARCHIVE"
'@

    $stdinSudoFlag = if ($usePasswordAuth) { "1" } else { "0" }
    $remoteScriptLf = $remoteScriptTemplate.Replace("__REMOTE_ARCHIVE__", $RemoteArchive).Replace("__USE_STDIN_SUDO__", $stdinSudoFlag).Replace("`r`n", "`n")
    [System.IO.File]::WriteAllText($LocalRemoteScript, $remoteScriptLf, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "==> [1/3] Thu gom toàn bộ /opt/docker/*/.env trên $StagingHost ..." -ForegroundColor Cyan
    & scp @scpBaseArgs $LocalRemoteScript "${target}:$RemoteScriptPath"
    if ($LASTEXITCODE -ne 0) { throw "SCP tải script backup thất bại." }

    if ($usePasswordAuth) {
        $plainPassword | & ssh @sshBaseArgs -T $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    } else {
        & ssh @sshBaseArgs -t $target "bash $RemoteScriptPath; rc=`$?; rm -f $RemoteScriptPath; exit `$rc"
    }
    if ($LASTEXITCODE -ne 0) { throw "Đóng gói file .env trên $StagingHost thất bại." }

    Write-Host "==> [2/3] Tải bản sao lưu về $LocalArchive ..." -ForegroundColor Cyan
    & scp @scpBaseArgs "${target}:$RemoteArchive" $LocalArchive
    if ($LASTEXITCODE -ne 0) { throw "SCP tải file backup về máy local thất bại." }

    Write-Host "==> [3/3] Xóa file tạm $RemoteArchive trên $StagingHost ..." -ForegroundColor Cyan
    & ssh @sshBaseArgs -T $target "rm -f '$RemoteArchive'"

    if ($Extract) {
        $extractDir = Join-Path $OutputDir "staging-env-$ts"
        New-Item -ItemType Directory -Path $extractDir -Force | Out-Null
        & tar.exe -xzf $LocalArchive -C $extractDir
        Write-Host "  Đã giải nén vào: $extractDir" -ForegroundColor Yellow
    }

    Write-Host "`n==> HOÀN TẤT BACKUP .ENV!" -ForegroundColor Green
    Write-Host "  File lưu trữ : $LocalArchive" -ForegroundColor Green
    Write-Host "  Lưu ý bảo mật: Thư mục này nằm ngoài Git repo — không chia sẻ hoặc đẩy lên Git." -ForegroundColor Yellow
}
finally {
    $plainPassword = $null
    Remove-Item Env:HD_ENV_BK_PASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS -ErrorAction SilentlyContinue
    Remove-Item Env:SSH_ASKPASS_REQUIRE -ErrorAction SilentlyContinue
    Remove-Item Env:DISPLAY -ErrorAction SilentlyContinue
    Remove-Item -Force $LocalRemoteScript, $AskPassCmd -ErrorAction SilentlyContinue
}

