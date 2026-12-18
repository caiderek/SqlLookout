<#
.SYNOPSIS
  一鍵把 SqlLookout(一般版或 Pro 版,自動判斷)裝在已經有其他站台的 IIS 主機上(IIS 只當轉送,SqlLookout 仍是 Windows 服務)。

.DESCRIPTION
  在 IIS 主機上以系統管理員 PowerShell 執行。會做:
    1. 檢查 IIS、URL Rewrite、ARR 是否已裝(沒裝就停下並告訴你去哪裝,不會自己下載)
    2. 檢查連接埠、站台名稱、主機名稱綁定有沒有跟現有站台衝突(有衝突就停,不動現有站台)
    3. 安裝 SqlLookout 服務,只聽 127.0.0.1(已裝過且設定正確就略過)
    4. 把 SqlLookout 自簽憑證的公開部分(cert.cer)匯入本機信任清單
    5. 打開 ARR 轉送、允許三個 X-Forwarded 標頭(已設過就略過)
    6. 建站台資料夾和 web.config、應用程式集區(沒有 Managed 程式碼)、https 443 + SNI 站台
    7. 從本機測試兩段連線
  可以重複執行:已經做好的步驟會略過。

  把腳本放在解壓縮的 SqlLookout 資料夾(或它的 scripts 子資料夾)裡執行。

.EXAMPLE
  # 新機器,資料放 SQLite(最簡單)
  .\setup-iis.ps1 -HostName sqllookout.contoso.com

.EXAMPLE
  # 新機器,接回已經在 SQL Server 的資料(例如從別台電腦搬過來)
  .\setup-iis.ps1 -HostName sqllookout.contoso.com -StoreConnectionFile C:\temp\store.txt

.EXAMPLE
  # 這台已經裝了 SqlLookout(聽所有位址),改成放在 IIS 後面;資料和資料庫設定沿用
  .\setup-iis.ps1 -HostName sqllookout.contoso.com -Reinstall

.EXAMPLE
  .\setup-iis.ps1 -HostName sqllookout.contoso.com -Port 9443 -CertThumbprint 0123ABCD...
#>
[CmdletBinding()]
param(
    # 這個站台自己的主機名稱(DNS 要指到這台 IIS)。
    [Parameter(Mandatory = $true)] [string] $HostName,
    # 資料放 SQL Server 時才給:連線字串檔(第一行是連線字串)。省略就用資料資料夾裡的 SQLite 檔。
    [string] $StoreConnectionFile,
    # 這台已經裝了 SqlLookout 但聽所有位址或別的連接埠時,解除安裝(資料保留)再裝成只聽本機。
    [switch] $Reinstall,
    # SqlLookout 自己在本機聽的連接埠,不能和其他程式重複。
    [int] $Port = 8443,
    # 公司憑證的指紋(LocalMachine\My 裡)。省略時自動找涵蓋 HostName 的憑證,剛好一張才用。
    [string] $CertThumbprint,
    # Auto:看腳本旁邊是 sqllookout.exe 還是 sqllookout-pro.exe(或這台已裝的服務)決定。
    [ValidateSet('Auto', 'Standard', 'Pro')] [string] $Edition = 'Auto',
    # 預設 SqlLookout / SqlLookoutPro。
    [string] $SiteName,
    # 預設 C:\inetpub\<站台名稱小寫>。
    [string] $SitePath,
    # sqllookout.exe / sqllookout-pro.exe 的位置,預設是這支腳本旁邊或上一層。
    [string] $ExePath,
    # 資料資料夾,預設 C:\ProgramData\SqlLookout 或 C:\ProgramData\SqlLookoutPro(和 install 一樣)。
    [string] $DataDir,
    # 服務要用網域帳號登入 Windows 驗證的 SQL Server 時才填。
    [string] $Account,
    [string] $PasswordFile
)

$ErrorActionPreference = 'Stop'
$appcmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'

function Write-Step([string] $text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Write-Ok([string] $text) { Write-Host "   OK  $text" -ForegroundColor Green }
function Write-Skip([string] $text) { Write-Host "   略過 $text" -ForegroundColor DarkGray }
function Stop-Setup([string] $text) { Write-Host "`n停止:$text" -ForegroundColor Red; exit 1 }
# 外部程式(appcmd、curl)固定在它自己的資料夾執行:PowerShell 目前所在的資料夾無效時,用 & 呼叫會報「目錄名稱無效」。
function Invoke-Native([string] $exe, [string[]] $arguments) {
    $info = New-Object Diagnostics.ProcessStartInfo $exe
    $info.Arguments = ($arguments | ForEach-Object { if ($_ -match '[\s"]') { '"' + $_.Replace('"', '\"') + '"' } else { $_ } }) -join ' '
    $info.WorkingDirectory = Split-Path $exe
    $info.UseShellExecute = $false; $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    try { $proc = [Diagnostics.Process]::Start($info) }
    catch { return [pscustomobject]@{ Code = -1; Text = $_.Exception.Message } }
    $errTask = $proc.StandardError.ReadToEndAsync()
    $out = $proc.StandardOutput.ReadToEnd()
    $proc.WaitForExit()
    return [pscustomobject]@{ Code = $proc.ExitCode; Text = ($out + ' ' + $errTask.Result).Trim() }
}

# ---------------------------------------------------------------- 0. 前置檢查
Write-Step '檢查系統管理員權限與 IIS'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Stop-Setup '請用「以系統管理員身分執行」開 PowerShell 再跑一次。'
}
if (-not (Get-Service W3SVC -ErrorAction SilentlyContinue) -or -not (Test-Path $appcmd)) {
    Stop-Setup '這台沒有裝 IIS。'
}
Import-Module WebAdministration
Write-Ok 'IIS 已安裝'

Write-Step '檢查 URL Rewrite 和 Application Request Routing(ARR)'
$missing = @()
if (-not (Test-Path (Join-Path $env:windir 'system32\inetsrv\rewrite.dll'))) { $missing += 'URL Rewrite:https://www.iis.net/downloads/microsoft/url-rewrite' }
if ((Invoke-Native $appcmd @('list', 'config', '-section:system.webServer/proxy')).Code -ne 0) { $missing += 'ARR:https://www.iis.net/downloads/microsoft/application-request-routing' }
if ($missing.Count -gt 0) {
    Stop-Setup ("先從 Microsoft 安裝以下模組,裝完再跑一次:`n  " + ($missing -join "`n  "))
}
Write-Ok 'URL Rewrite 和 ARR 都在'

Write-Step '判斷版本(一般版 / Pro 版)'
$exeNames = @{ Standard = 'sqllookout.exe'; Pro = 'sqllookout-pro.exe' }
$serviceNames = @{ Standard = 'SqlLookout'; Pro = 'SqlLookoutPro' }
if ($ExePath) {
    if (-not (Test-Path $ExePath)) { Stop-Setup "找不到 $ExePath。" }
    $detected = if ((Split-Path $ExePath -Leaf) -ieq $exeNames.Pro) { 'Pro' } else { 'Standard' }
    if ($Edition -eq 'Auto') { $Edition = $detected }
    elseif ($Edition -ne $detected) { Stop-Setup "-Edition $Edition 和 -ExePath $ExePath 不一致。" }
} else {
    $editions = if ($Edition -eq 'Auto') { @('Pro', 'Standard') } else { @($Edition) }
    $found = foreach ($ed in $editions) {
        foreach ($folder in $PSScriptRoot, (Split-Path $PSScriptRoot)) {
            $candidate = Join-Path $folder $exeNames[$ed]
            if (Test-Path $candidate) { [pscustomobject]@{ Edition = $ed; Exe = $candidate } }
        }
    }
    $found = @($found)
    if (@($found.Edition | Select-Object -Unique).Count -gt 1) { Stop-Setup '腳本旁邊兩個版本都有,用 -Edition Standard 或 -Edition Pro 指定。' }
    if ($found.Count -gt 0) { $Edition = $found[0].Edition; $ExePath = $found[0].Exe }
    elseif ($Edition -eq 'Auto') {
        # 沒有程式檔時,看這台已經裝了哪一版的服務(例如只想補 IIS 設定)。
        $installed = @('Pro', 'Standard') | Where-Object { Get-Service $serviceNames[$_] -ErrorAction SilentlyContinue }
        if (@($installed).Count -ne 1) { Stop-Setup '找不到 sqllookout.exe 或 sqllookout-pro.exe。把腳本放在解壓縮的資料夾裡,或用 -ExePath 指定。' }
        $Edition = @($installed)[0]
    }
}
$serviceName = $serviceNames[$Edition]
if (-not $SiteName) { $SiteName = $serviceName }
if (-not $SitePath) { $SitePath = Join-Path $env:SystemDrive "inetpub\$($SiteName.ToLowerInvariant())" }
if (-not $DataDir) { $DataDir = Join-Path $env:ProgramData $serviceName }
Write-Ok "$(if ($Edition -eq 'Pro') { 'Pro 版' } else { '一般版' }):服務 $serviceName,站台 $SiteName"

# ---------------------------------------------------------------- 1. 衝突檢查(不動任何東西)
Write-Step '檢查和現有站台有沒有衝突'
$service = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
$listener = Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue | Select-Object -First 1
if ($listener -and (-not $service -or $listener.OwningProcess -ne $service.ProcessId)) {
    $owner = (Get-Process -Id $listener.OwningProcess -ErrorAction SilentlyContinue).ProcessName
    Stop-Setup "連接埠 $Port 已經被 $owner 使用。換一個,例如 -Port 9443。"
}
Write-Ok "連接埠 $Port 可用"

$existingSite = Get-Website | Where-Object Name -eq $SiteName
if ($existingSite -and $existingSite.PhysicalPath.TrimEnd('\') -ne $SitePath.TrimEnd('\')) {
    Stop-Setup "已經有一個叫 $SiteName 的站台,資料夾是 $($existingSite.PhysicalPath)。用 -SiteName 換個名稱。"
}
foreach ($site in Get-Website) {
    if ($site.Name -eq $SiteName) { continue }
    foreach ($b in $site.Bindings.Collection) {
        if ($b.protocol -eq 'https' -and $b.bindingInformation -like "*:443:$HostName") {
            Stop-Setup "站台 $($site.Name) 已經用了 https://$HostName。換一個主機名稱。"
        }
        # 沒指定主機名稱的 443 綁定會接所有名稱;新站台用 SNI 綁 $HostName 後,原本用這個名稱連進來的人會被轉到 SqlLookout。
        # 只在用機器本身名稱時擋:新的 DNS 名稱以前沒人拿來連舊站台,不會搶到。
        $isMachineName = $HostName -ieq $env:COMPUTERNAME -or $HostName -like "$env:COMPUTERNAME.*"
        if ($isMachineName -and $b.protocol -eq 'https' -and $b.bindingInformation -match ':443:$' -and $site.State -eq 'Started') {
            Stop-Setup ("站台 $($site.Name) 在 443 沒指定主機名稱(接所有名稱)。用 $HostName 建 SqlLookout 站台後," +
                "原本用 https://$HostName/ 連到 $($site.Name) 的人會變成看到 SqlLookout。`n" +
                "  請 IT 另開一個 DNS 名稱(例如 sqllookout.<公司網域>)指到這台,用那個名稱再跑一次。")
        }
    }
}
Write-Ok "主機名稱 $HostName 沒有被其他站台用"

# 公司憑證
if (-not $CertThumbprint) {
    $now = Get-Date
    $candidates = @(Get-ChildItem Cert:\LocalMachine\My | Where-Object {
        $_.HasPrivateKey -and $_.NotAfter -gt $now -and (
            ($_.DnsNameList.Unicode -contains $HostName) -or
            ($_.DnsNameList.Unicode | Where-Object { $_ -like '`*.*' -and $HostName -like $_ -and ($HostName.Split('.').Count -eq $_.Split('.').Count) })
        )
    })
    if ($candidates.Count -ne 1) {
        $list = (Get-ChildItem Cert:\LocalMachine\My | Where-Object HasPrivateKey |
            ForEach-Object { "  $($_.Thumbprint)  $($_.Subject)  到期 $($_.NotAfter.ToString('yyyy-MM-dd'))" }) -join "`n"
        Stop-Setup "找到 $($candidates.Count) 張涵蓋 $HostName 的憑證,請用 -CertThumbprint 指定。本機憑證:`n$list"
    }
    $CertThumbprint = $candidates[0].Thumbprint
}
$CertThumbprint = ($CertThumbprint -replace '\s', '').ToUpperInvariant()
if (-not (Test-Path "Cert:\LocalMachine\My\$CertThumbprint")) { Stop-Setup "LocalMachine\My 裡找不到指紋 $CertThumbprint 的憑證。" }
Write-Ok "公司憑證 $CertThumbprint"

# ---------------------------------------------------------------- 2. SqlLookout 服務
Write-Step '安裝 SqlLookout 服務(只聽 127.0.0.1)'
function Get-CmdOption([string] $cmd, [string] $name) {
    if ($cmd -match "$name\s+`"([^`"]+)`"") { return $Matches[1] }
    if ($cmd -match "$name\s+(\S+)") { return $Matches[1] }
    return $null
}

$installDir = $null
if ($service) {
    $cmd = $service.PathName
    $existingData = Get-CmdOption $cmd '--data'
    if ($existingData) { $DataDir = $existingData }
    $existingPort = Get-CmdOption $cmd '--port'; if (-not $existingPort) { $existingPort = '8443' }
    $localOnly = $cmd -match '--listen\s+"?127\.0\.0\.1'

    if ($localOnly -and $existingPort -eq "$Port") {
        if ($service.State -ne 'Running') { Start-Service $serviceName }
        Write-Skip '服務已經裝好,而且只聽本機'
    } elseif (-not $Reinstall) {
        Stop-Setup ("這台已經裝了 SqlLookout,但不是只聽本機的連接埠 ${Port}:`n  $cmd`n" +
            "加上 -Reinstall 再跑一次:會先解除安裝(資料保留),再用同一個資料資料夾和資料庫重新安裝成只聽本機。")
    } else {
        $existingExe = if ($cmd -match '^"([^"]+)"') { $Matches[1] } else { ($cmd -split '\s+')[0] }
        if ($service.StartName -notmatch '^(LocalSystem|NT AUTHORITY\\SYSTEM)$' -and -not $Account) {
            Stop-Setup "服務是用 $($service.StartName) 執行的,重裝要再給一次:-Account $($service.StartName) -PasswordFile <密碼檔>(受管理服務帳號不用密碼檔)。"
        }
        $existingStore = Get-CmdOption $cmd '--store-connection-file'
        if ($existingStore -and -not $StoreConnectionFile) { $StoreConnectionFile = $existingStore }  # 同一台電腦讀得回加密的連線檔
        $installDir = Split-Path $existingExe
        if (-not $ExePath) { $ExePath = $existingExe }
        Write-Host "   重裝:先解除安裝(資料保留在 $DataDir)" -ForegroundColor Yellow
        & $existingExe uninstall
        if ($LASTEXITCODE -ne 0) { Stop-Setup "sqllookout.exe uninstall 失敗(代碼 $LASTEXITCODE)。" }
        $service = $null
    }
}

if (-not $service) {
    if (-not $ExePath -or -not (Test-Path $ExePath)) { Stop-Setup '找不到 sqllookout.exe。把腳本放在解壓縮的 SqlLookout 資料夾裡,或用 -ExePath 指定。' }
    $installArgs = @('install', '--listen', '127.0.0.1', '--port', "$Port", '--data', $DataDir)
    if ($installDir) { $installArgs += @('--dir', $installDir) }
    if ($StoreConnectionFile) {
        if (-not (Test-Path $StoreConnectionFile)) { Stop-Setup "找不到連線字串檔 $StoreConnectionFile。" }
        $installArgs += @('--store-connection-file', (Resolve-Path $StoreConnectionFile).Path)
    }
    if ($Account) { $installArgs += @('--account', $Account) }
    if ($PasswordFile) { $installArgs += @('--password-file', $PasswordFile) }
    & $ExePath @installArgs
    if ($LASTEXITCODE -ne 0) { Stop-Setup "sqllookout.exe install 失敗(代碼 $LASTEXITCODE),看上面的訊息。" }
    if ($StoreConnectionFile) { Write-Ok "服務已安裝,資料放在 SQL Server(連線字串已加密存進 $DataDir)" }
    else { Write-Ok "服務已安裝,資料放在 $DataDir 的 SQLite 檔" }
}

# ---------------------------------------------------------------- 3. 信任自簽憑證
Write-Step '讓本機信任 SqlLookout 的自簽憑證'
$cer = Join-Path $DataDir 'cert.cer'
for ($i = 0; $i -lt 30 -and -not (Test-Path $cer); $i++) { Start-Sleep -Seconds 1 }
if (-not (Test-Path $cer)) { Stop-Setup "等不到 $cer。確認 $serviceName 服務有在跑,而且是有 IIS 支援的版本。" }
$selfSigned = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($cer)
if (Test-Path "Cert:\LocalMachine\Root\$($selfSigned.Thumbprint)") {
    Write-Skip '已經信任'
} else {
    Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
    Write-Ok "已匯入 $($selfSigned.Thumbprint),到期 $($selfSigned.NotAfter.ToString('yyyy-MM-dd'))(換新後要再跑一次這支腳本)"
}

# ---------------------------------------------------------------- 4. ARR 轉送與標頭
Write-Step '打開 ARR 轉送、允許 X-Forwarded 標頭(全機設定,不影響沒有轉送規則的站台)'
# 改全機設定:先用 appcmd,失敗再用 WebAdministration;兩種都失敗就把兩邊的錯誤原文印出來再停(以前錯誤被吞掉,看不出原因)。
function Invoke-ApphostChange([string] $what, [string[]] $appcmdArgs, [scriptblock] $fallback) {
    $r = Invoke-Native $appcmd $appcmdArgs; $code = $r.Code; $text = $r.Text
    if ($code -eq 0) { return }
    try { & $fallback; return }
    catch { $second = $_.Exception.Message }
    Stop-Setup ("${what}失敗。`n  appcmd(代碼 $code):$text`n  WebAdministration:$second`n" +
        "  常見原因:IIS 管理員或其他程式正開著設定、applicationHost.config 唯讀或被防毒鎖住、這台用了 IIS 共用設定(Shared Configuration)。")
}

$proxyEnabled = (Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter 'system.webServer/proxy' -Name enabled).Value
if ($proxyEnabled) { Write-Skip 'ARR 轉送已經打開' } else {
    Invoke-ApphostChange '打開 ARR 轉送' @('set', 'config', '-section:system.webServer/proxy', '/enabled:True', '/commit:apphost') {
        Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter 'system.webServer/proxy' -Name enabled -Value $true
    }
    Write-Ok 'ARR 轉送已打開'
}
$allowed = @(Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter 'system.webServer/rewrite/allowedServerVariables' -Name Collection | ForEach-Object { $_.name })
foreach ($var in 'HTTP_X_FORWARDED_FOR', 'HTTP_X_FORWARDED_PROTO', 'HTTP_X_FORWARDED_HOST') {
    if ($allowed -contains $var) { Write-Skip "$var 已允許"; continue }
    Invoke-ApphostChange "允許 $var " @('set', 'config', '-section:system.webServer/rewrite/allowedServerVariables', "/+[name='$var']", '/commit:apphost') {
        Add-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter 'system.webServer/rewrite/allowedServerVariables' -Name '.' -Value @{ name = $var }
    }
    Write-Ok "$var 已允許"
}

# ---------------------------------------------------------------- 5. 站台
Write-Step "建立站台 $SiteName(https://$HostName,443 + SNI)"
$webConfig = @'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <system.webServer>
    <rewrite>
      <rules>
        <rule name="SqlLookout" stopProcessing="true">
          <match url="(.*)" />
          <serverVariables>
            <set name="HTTP_X_FORWARDED_FOR" value="{REMOTE_ADDR}" />
            <set name="HTTP_X_FORWARDED_PROTO" value="https" />
            <set name="HTTP_X_FORWARDED_HOST" value="{HTTP_HOST}" />
          </serverVariables>
          <action type="Rewrite" url="https://127.0.0.1:__PORT__{UNENCODED_URL}" appendQueryString="false" />
        </rule>
      </rules>
    </rewrite>
  </system.webServer>
</configuration>
'@.Replace('__PORT__', "$Port")

New-Item -ItemType Directory -Force -Path $SitePath | Out-Null
$configPath = Join-Path $SitePath 'web.config'
if ((Test-Path $configPath) -and ((Get-Content $configPath -Raw) -ne $webConfig)) {
    $backup = "$configPath.bak-$(Get-Date -Format yyyyMMddHHmmss)"
    Copy-Item $configPath $backup
    Write-Ok "原本的 web.config 備份到 $backup"
}
[IO.File]::WriteAllText($configPath, $webConfig, (New-Object Text.UTF8Encoding($false)))
Write-Ok "web.config 已寫到 $SitePath"

if (-not (Test-Path "IIS:\AppPools\$SiteName")) {
    New-WebAppPool -Name $SiteName | Out-Null
    Write-Ok "應用程式集區 $SiteName 已建立"
}
Set-ItemProperty "IIS:\AppPools\$SiteName" -Name managedRuntimeVersion -Value ''

if (-not $existingSite) {
    New-Website -Name $SiteName -PhysicalPath $SitePath -ApplicationPool $SiteName -HostHeader $HostName -Port 443 -Ssl -SslFlags 1 | Out-Null
    Write-Ok "站台 $SiteName 已建立"
} else {
    $hasBinding = Get-WebBinding -Name $SiteName -Protocol https | Where-Object { $_.bindingInformation -like "*:443:$HostName" }
    if (-not $hasBinding) { New-WebBinding -Name $SiteName -Protocol https -Port 443 -HostHeader $HostName -SslFlags 1 }
    Write-Skip "站台 $SiteName 已存在,只確認設定"
}
$binding = Get-WebBinding -Name $SiteName -Protocol https | Where-Object { $_.bindingInformation -like "*:443:$HostName" }
if ($binding.certificateHash -ne $CertThumbprint) {
    $binding.AddSslCertificate($CertThumbprint, 'My')
    Write-Ok '公司憑證已綁到站台'
}
if ((Get-Website -Name $SiteName).State -ne 'Started') { Start-Website -Name $SiteName }

# ---------------------------------------------------------------- 6. 測試
Write-Step '測試'
$curl = Join-Path $env:windir 'system32\curl.exe'
$direct = (Invoke-Native $curl @('-s', '-o', 'NUL', '-w', '%{http_code}', "https://127.0.0.1:$Port/")).Text
if ($direct -match '^[23]') { Write-Ok "SqlLookout 本身有回應(HTTP $direct)" } else { Write-Host "   !!  SqlLookout 本身沒有正常回應(HTTP $direct),看服務是否在跑" -ForegroundColor Yellow }
$viaIis = (Invoke-Native $curl @('-s', '-o', 'NUL', '-w', '%{http_code}', '--resolve', "${HostName}:443:127.0.0.1", "https://$HostName/")).Text
if ($viaIis -match '^[23]') { Write-Ok "經過 IIS 有回應(HTTP $viaIis)" }
elseif ($viaIis -eq '502') { Write-Host '   !!  IIS 回 502:多半是自簽憑證沒被信任,或 SqlLookout 沒在跑' -ForegroundColor Yellow }
else { Write-Host "   !!  經過 IIS 的回應是 HTTP $viaIis" -ForegroundColor Yellow }

Write-Host "`n完成。接下來:" -ForegroundColor Cyan
Write-Host "  1. 請 IT 在 DNS 把 $HostName 指到這台(還沒的話)"
Write-Host "  2. 開 https://$HostName/ 登入;原本的帳號跟著資料庫過來,沒有帳號的話先在這台本機建立管理員"
Write-Host '  3. 重新輸入 SQL 驗證密碼、SMTP 密碼、Teams webhook(舊電腦的加密在這台解不開)'
Write-Host "  4. Claude Code 的遠端 MCP 網址改成 https://$HostName/mcp"
