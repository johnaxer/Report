# 網站安裝設定

**適用環境：Windows Server／IIS／.NET 10／64 位元 Access Runtime**
**By JohnAxer, 2026/10/13 17:00**

本文件以既有網站 `https://www.example.edu.tw` 下的 `/Report` 應用程式為例。應用程式名稱、網址與資料夾可依實際需求更換；也可部署為網站根目錄。

## 一、IIS 環境準備

請參考 [Windows Server IIS 安全設定](https://hackmd.io/@JohnAxer/server)，完成 IIS 環境準備。

## 二、建立應用程式集區

1. 開啟 **IIS 管理員**，選取「應用程式集區」。
2. 按「新增應用程式集區」，設定如下：

   | 項目 | 設定值 |
   | --- | --- |
   | 名稱 | `ReportPool`，可自行命名 |
   | .NET CLR 版本 | 沒有 Managed 程式碼 |
   | Managed 管線模式 | 整合式 |

3. 選取新集區，開啟「進階設定」：

   | 項目 | 設定值 |
   | --- | --- |
   | 啟用 32 位元應用程式 | `False` |
   | 識別 | `ApplicationPoolIdentity` |
   | 載入使用者設定檔 | `True` |

4. 停止該集區，待第五步設定完成後再啟動。

> 每個應用程式使用自己的專用集區，不與其他應用程式共用。設定腳本不會建立、停止或啟動集區。

## 三、解壓部署檔案

### 1. 解壓與複製網站

將 `report-iis-win-x64.zip` 複製到伺服器，解壓至網站之外，例如：放置於 `C:\Deploy\Report`

```text
C:\Deploy\Report\
  website\
  setup\
    Set-Environment.ps1
    應用程式安裝指南.pdf
```

假設 IIS 的根資料夾為 `C:\wwwroot`，則建立 `C:\wwwroot\Report`，將 **`website` 內全部檔案與資料夾**複製進去。複製完成後，應直接看到：

```text
C:\wwwroot\Report\
  appsettings.json
  web.config
  Report.Web.dll
  wwwroot\
  ……其他部署檔案
```

> 不要複製成 `C:\wwwroot\Report\website`。設定腳本留在 `C:\Deploy\Report\setup`，不要放進網站。

### 2. 在 IIS 新增應用程式

在既有網站上按右鍵，選「新增應用程式」：

| 項目 | 設定值 |
| --- | --- |
| 別名 | `Report` |
| 應用程式集區 | `ReportPool` |
| 實體路徑 | `C:\wwwroot\Report` |
| 對外網址 | `https://www.example.edu.tw/Report` |

若部署在網站根目錄，直接設定該網站的實體路徑與專用集區，對外網址改為 `https://www.example.edu.tw`。

### 3. 準備資料與存取權限

以下位置供本機磁碟部署參考：

| 用途 | 建議位置 | `IIS AppPool\ReportPool` 權限 |
| --- | --- | --- |
| 網站程式 | `C:\wwwroot\Report` | 讀取及執行 |
| 系統設定、管理員資料庫及執行資料 | `C:\wwwroot\Report\App_Data` | 修改 |
| 網站自動產生的保護金鑰 | `C:\wwwroot\Report\.keys` | 修改；安裝腳本自動建立目錄並授權指定集區 |
| 提供下載的文件* | `C:\ReportData\Root` | 修改 |
| 上傳暫存* | `C:\ReportData\Temp` | 修改 |
| Google 服務帳戶 JSON 金鑰 | `C:\ReportData\Secrets\service-account.json` | 讀取 |

網站程式目錄只需讀取／執行，不必為了建立 `.keys` 而授予整個網站修改權限。`Set-Environment.ps1` 會依 `$WebsitePhysicalPath` 建立 `.keys`，授予 `IIS AppPool\$AppPoolName` 修改權限，並讓子檔案與子資料夾繼承；重跑不清空目錄，也不覆寫或刪除既有金鑰。若該位置為檔案或連結，腳本會停止。App_Data、文件、暫存及 Google 私鑰的其他權限仍須依表格準備。

安裝過程失敗時，腳本會還原既有 `.keys` 目錄的原權限；本次新建且仍為空的目錄才移除，不遞迴刪除金鑰。還原失敗會另外提示，請由維運確認後再啟動集區。

不要在 C:\ReportData 上授予集區帳號可繼承的修改權限，應分別設定 Root、Temp 與 Secrets。Secrets 僅供管理員、SYSTEM 與指定集區帳號存取，不要映射為 IIS 網站或虛擬目錄。

在資料夾「內容 → 安全性 → 編輯 → 新增」中輸入集區身分 `IIS AppPool\ReportPool`，依表格授權。若使用不同集區名稱，請一併替換。

:::danger
**文件與上傳暫存目錄必須位於同一磁碟區；使用 UNC 時，須在同一 share。兩者不可互相包含，也不可位於網站內或包含網站目錄。Google 金鑰不可放在網站、文件、暫存或設定腳本目錄中。**
:::

部署 ZIP 已包含 App_Data\FileType.txt、News.md，以及從 Report/Template 複製的 Users.accdb、Student.accdb 範本。首次安裝可使用這些初始檔案；啟用學生認證前，請先完成正式學生資料匯入，並設定網站帳號所需讀取權限。SystemSettings.json 由設定腳本建立。

> 更新既有網站時，不要以部署包的 Users.accdb、Student.accdb、FileType.txt 或 News.md 覆蓋既有資料。保留正式 App_Data、.keys、文件與其他執行資料，請勿直接清空網站目錄。

## 四、啟用 Google 認證準備

若本次不設定 Google，略過本節，並在第五步將 `$ConfigureGoogle` 設為 `'false'`。

### 1. 建立授權群組

在 Google Workspace 建立供網站使用的群組，例如 `report-users@example.edu.tw`，加入允許登入網站的成員。記下 Workspace 網域與群組完整 Email。

### 2. 建立登入用 OAuth 憑證

1. 開啟 [Google Cloud Console](https://console.cloud.google.com/)，選取或建立專案。
2. 設定 Google Auth Platform 的應用程式品牌、使用者對象與同意畫面；限校內使用時，選擇組織內部使用者。
3. 在「用戶端」新增 **網頁應用程式（Web application）**。
4. 在「已授權的重新導向 URI」填入完整回呼網址：

   ```text
   https://www.example.edu.tw/Report/signin-google
   ```

5. 記下該 OAuth 用戶端的 **Client ID** 與 **Client Secret**，供第五步填入。

回呼網址必須與實際部署的協定、網域、子路徑及大小寫完全一致。例如：

| 網站網址 `$PublicBaseUrl` | Google 回呼網址 |
| --- | --- |
| `https://www.example.edu.tw` | `https://www.example.edu.tw/signin-google` |
| `https://www.example.edu.tw/Report` | `https://www.example.edu.tw/Report/signin-google` |
| `https://www.example.edu.tw/example` | `https://www.example.edu.tw/example/signin-google` |

建立方式參考 [Google OAuth 網頁應用程式憑證說明](https://developers.google.com/identity/protocols/oauth2/web-server)。

### 3. 建立群組查詢用服務帳戶

1. 在同一 Google Cloud 專案啟用 **Admin SDK API**。
2. 在「IAM 與管理 → 服務帳戶」建立服務帳戶，準備全網域委派所需的**數字 Client ID**。
3. 為服務帳戶建立 JSON 金鑰，下載後放到：

   ```text
   C:\ReportData\Secrets\service-account.json
   ```

4. 使用 Google Workspace 超級管理員帳號，開啟「安全性 → 存取權與資料控管 → API 控制項 → 管理全網域委派」。
5. 新增服務帳戶的**數字 Client ID**，OAuth 範圍僅填入：

   ```text
   https://www.googleapis.com/auth/admin.directory.group.member.readonly
   ```

6. 準備一個啟用中的 Workspace 委派管理帳號，授予群組唯讀查詢所需權限，例如 Groups Reader 或等效管理角色，記下其 Email。

> OAuth 網頁用戶端的 Client ID 用於使用者登入；服務帳戶的數字 Client ID 用於全網域委派，兩者不要混用。第五步的 `$DelegatedAdminEmail` 填 Workspace 委派管理帳號，不是服務帳戶 Email，也不需要填該帳號密碼。

操作參考 [服務帳戶建立說明](https://developers.google.com/workspace/guides/create-credentials)與[全網域委派設定](https://knowledge.workspace.google.com/admin/apps/control-api-access-with-domain-wide-delegation)。群組查詢使用的範圍見 [members.hasMember](https://developers.google.com/workspace/admin/directory/reference/rest/v1/members/hasMember)。

## 五、設定並執行 Set-Environment.ps1

全站色調由管理員直接編輯 `wwwroot/css/theme.css`，一次只啟用一個 `@import`：`theme-blue.css`（白藍，預設）、`theme-orange.css`（淡橘）或 `theme-green.css`（淡綠）。儲存後重新載入頁面即可，不需重啟或編譯；不在 SystemSettings.json 中設定。自訂色票須沿用現有主題的變數名稱，檔名以 `theme-` 開頭並放在同一 CSS 目錄。

更新站台前另備份並保留客製首頁、`css/home.css`、`css/theme.css` 及自訂色票。共用 `app.css` 現位於 `wwwroot/css/`，升級時移除舊 `wwwroot/app.css` 及其壓縮副本，以及舊首頁模板、`home.css`、主題 CSS 的 `.br`、`.gz`；新版程式以不快取的原始路徑提供可編輯 CSS，請勿再維護其預壓縮副本。更新後確認 `/`、`/login`、功能頁及 404 使用一致色調。使用 SHCH／Career 套件時，將套件首頁、整個 `css/` 與圖片套用至 `wwwroot/`，兩者預設分別為白藍及淡橘。

### 1. 填寫腳本開頭參數

編輯：

```text
C:\Deploy\Report\Setup\Set-Environment.ps1
```

使用單引號填值；值包含單引號時，以兩個單引號表示。請勿保留本次必填參數的「請填入」文字。

| 參數 | 填寫內容／範例 |
| --- | --- |
| `$AppPoolName` | `'ReportPool'` |
| `$WebsitePhysicalPath` | `'C:\wwwroot\Report'` |
| `$ConfigureGoogle` | 本次設定 Google 填 `'true'`，略過填 `'false'` |
| `$SetPassphrase` | 本次設定通關密語填 `'true'`，保留既有值填 `'false'`；首次部署須填 `'true'` |
| `$PublicBaseUrl` | `'https://www.example.edu.tw/Report'`，根網站不含子路徑 |
| `$DocumentRoot` | `'C:\ReportData\Root'` |
| `$UploadTemporaryDirectory` | `'C:\ReportData\Temp'` |
| `$Passphrase` | 自訂通關密語；`$SetPassphrase='true'` 時必填 |

當 `$ConfigureGoogle='true'` 時，另外填寫：

| 參數 | 填寫內容 |
| --- | --- |
| `$GoogleDomain` | Workspace 網域，例如 `'example.edu.tw'` |
| `$GoogleGroup` | 授權群組完整 Email，例如 `report-group@example.edu.tw` |
| `$GoogleClientId` | OAuth 網頁用戶端 Client ID |
| `$GoogleClientSecret` | 同一 OAuth 網頁用戶端的 Client Secret |
| `$ServiceAccountCredentialsPath` | `'C:\ReportData\Secrets\service-account.json'` |
| `$DelegatedAdminEmail` | 具有群組唯讀權限的 Workspace 委派管理帳號 Email |

> `$ConfigureGoogle` 控制本次是否寫入 Google 部署參數；設為 `'false'` 會保留原設定，不會停用既有 Google 登入。

### 2. 執行設定

1. 確認 IIS 專用集區已停止，且只指派給本應用程式。
2. 以系統管理員身分開啟 **Windows PowerShell**。
3. 執行：

   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\Deploy\Report\setup\Set-Environment.ps1
   ```

4. 出現「必須先設定好變數」提示後，輸入 `Y` 繼續。
5. 腳本會列出尚未填寫的必要參數；若停止，修正後再執行。
6. 詢問是否更新 `appsettings.json` 時，**首次安裝請輸入 `Y`**。若已有 `SystemSettings.json`，依是否要更新本次設定選擇；直接按 Enter 會保留原檔設定。
7. 確認最後顯示 **「設定成功」**。若出現錯誤，依提示處理後再執行，不要直接啟動網站。

腳本會更新所選的 JSON 設定、將 Google Client Secret 寫入指定集區的環境變數，並設定 Production 環境。回呼網址由 `$PublicBaseUrl` 自動產生，不需另外填寫。

### 3. 啟動與驗證

1. 在 IIS 啟動專用集區。
2. 開啟 `https://www.example.edu.tw/Report/`，確認首頁與登入頁正常。
3. 使用正式管理員帳號登入，檢查系統設定。若需要 Google 登入，在系統設定中啟用 Google 認證並儲存；腳本填入憑證不等於已啟用登入。
4. 使用授權群組成員驗證 Google 登入，再確認非授權帳號無法通過。
5. 測試文件瀏覽、上傳、下載與分享網址，確認網址均使用實際應用程式路徑。
6. 安裝完成建議刪除安裝部署資料，例如：`C:\Deploy\Report` 資料夾。

> 填好機密的 `Set-Environment.ps1` 僅供管理員存取，不要放進網站、重新打包或提交版本控制。
