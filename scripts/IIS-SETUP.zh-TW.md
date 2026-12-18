# 把 SqlLookout 放在 IIS 後面(安裝步驟)

在 IIS 主機上用瀏覽器打開這一頁,直接從這裡複製指令,貼到「以系統管理員身分執行」的 PowerShell(按右鍵貼上,再按 Enter)。

SqlLookout 仍是 Windows 服務,只聽本機 127.0.0.1;IIS 只負責轉送。這台 IIS 要先裝好 **URL Rewrite** 和 **ARR** 兩個模組。

> **一般版和 Pro 版的差別:** 下面指令以 Pro 版為準。一般版請把 `sqllookout-pro.exe` 換成 `sqllookout.exe`,把 `SqlLookoutPro` 換成 `SqlLookout`,把 `sqllookoutpro` 換成 `sqllookout`。
>
> **從別台搬過來:** 舊電腦先跑 `sqllookout.exe uninstall`(資料保留),不然兩台用同一個資料庫,每則警示會發兩次。

---

## 方法 A:一鍵腳本

1. 下載腳本,放到 `sqllookout-pro.exe` 同一個資料夾:

```powershell
iwr https://raw.githubusercontent.com/caiderek/SqlLookout/master/scripts/setup-iis.ps1 -OutFile setup-iis.ps1
```

2. 資料放 SQL Server 的話,先把連線字串存成檔案(引號裡換成你的連線字串):

```powershell
New-Item -ItemType Directory -Force C:\temp | Out-Null; Set-Content C:\temp\store.txt 'Server=你的SQL;Database=你的DB;Integrated Security=True;TrustServerCertificate=True'
```

3. 執行(`sqllookout.公司.com` 換成你的主機名稱;資料放 SQLite 就拿掉 `-StoreConnectionFile ...`):

```powershell
powershell -ExecutionPolicy Bypass -File .\setup-iis.ps1 -HostName sqllookout.公司.com -StoreConnectionFile C:\temp\store.txt
```

腳本會自己檢查衝突、裝服務、信任憑證、設 ARR、建站台、測試。哪一步有問題它會停下來說原因。

---

## 方法 B:手動,一段一段貼

**1. 連線字串存成檔案**(資料放 SQLite 就跳過這段,第 2 段拿掉 `--store-connection-file ...`)

```powershell
New-Item -ItemType Directory -Force C:\temp | Out-Null; Set-Content C:\temp\store.txt 'Server=你的SQL;Database=你的DB;Integrated Security=True;TrustServerCertificate=True'
```

**2. 安裝服務,只聽本機**(先 `cd` 到 `sqllookout-pro.exe` 所在的資料夾)

```powershell
.\sqllookout-pro.exe install --listen 127.0.0.1 --port 8443 --store-connection-file C:\temp\store.txt
```

**3. 信任 SqlLookout 的自簽憑證**(服務啟動後等約 10 秒)

```powershell
Import-Certificate -FilePath C:\ProgramData\SqlLookoutPro\cert.cer -CertStoreLocation Cert:\LocalMachine\Root
```

**4. 打開 ARR 轉送,允許 3 個標頭**(出現「已存在」可忽略)

```powershell
$a="$env:windir\system32\inetsrv\appcmd.exe"; & $a set config -section:system.webServer/proxy /enabled:"True" /commit:apphost; foreach($v in 'HTTP_X_FORWARDED_FOR','HTTP_X_FORWARDED_PROTO','HTTP_X_FORWARDED_HOST'){ & $a set config -section:system.webServer/rewrite/allowedServerVariables /+"[name='$v']" /commit:apphost }
```

**5. 建站台資料夾和 web.config**(整段一起貼;游標停在 `>>` 就再按一次 Enter)

```powershell
New-Item -ItemType Directory -Force C:\inetpub\sqllookoutpro | Out-Null
Set-Content C:\inetpub\sqllookoutpro\web.config -Encoding UTF8 -Value @'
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
          <action type="Rewrite" url="https://127.0.0.1:8443{UNENCODED_URL}" appendQueryString="false" />
        </rule>
      </rules>
    </rewrite>
  </system.webServer>
</configuration>
'@
```

**6. 建應用程式集區和站台**(`sqllookout.公司.com` 換成你的主機名稱)

```powershell
Import-Module WebAdministration; New-WebAppPool SqlLookoutPro | Out-Null; Set-ItemProperty IIS:\AppPools\SqlLookoutPro managedRuntimeVersion ''; New-Website -Name SqlLookoutPro -PhysicalPath C:\inetpub\sqllookoutpro -ApplicationPool SqlLookoutPro -HostHeader sqllookout.公司.com -Port 443 -Ssl -SslFlags 1
```

**7. 綁公司憑證:** IIS 管理員 → 點站台 SqlLookoutPro →「繫結」→ 編輯 https 那筆 → SSL 憑證選公司的憑證。

---

## 裝完之後

1. 請 IT 把主機名稱的 DNS 指到這台 IIS。
2. 開 `https://主機名稱/` 登入。原本的帳號跟著資料庫過來。
3. 重新輸入 SQL 驗證密碼、SMTP 密碼、Teams webhook(舊電腦加密的內容在這台解不開)。
4. Claude Code 的遠端 MCP 網址改成 `https://主機名稱/mcp`。
5. 監控用 Windows 驗證的 SQL Server 時,這台的電腦帳號(`網域\IIS主機名稱$`)要有登入權限。

## 常見問題

- **IIS 回 502:** 多半是第 3 段沒做(自簽憑證沒被信任),或服務沒在跑。
- **SqlLookout 換了新的自簽憑證後又 502:** 重跑第 3 段。
