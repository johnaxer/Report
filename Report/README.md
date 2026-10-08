# Report

## 本機密碼更改

使用 local 認證登入的管理員及超級管理員，可從左側「密碼更改」開啟 `/manage/password`。需輸入目前密碼及兩次相同的新密碼；新密碼至少 8 碼，且英文大寫、英文小寫、數字、特殊符號至少涵蓋其中 3 類。特殊符號指標點或符號，空白及中文字不算此類；沿用最多 255 碼且不可包含控制字元的限制。密碼不做 Trim。這些規則適用此自助更改功能。

頁面、選單與 POST 端點使用 LocalPasswordChange 政策，即時查詢資料庫角色及 local 認證方式；不開放匿名開發預覽。更改時於同一交易驗證目前密碼並寫入新的 ASP.NET Core PasswordHasher 雜湊。POST 驗證防偽權杖且使用登入頻率限制；成功或失敗會寫入不含密碼的稽核紀錄。

## 稽核紀錄

新版紀錄位於 `src/Report.Web/App_Data/Logs/yyyy-MM-dd.jsonl`，依 UTC 日期分檔；UTF-8 無 BOM，每行一筆 JSON。`auditEventId` 與 `operationId` 使用 UUID v7；同一次加入上傳佇列的檔案共用 `operationId`。不記錄密碼、通關密語及 Token。寫入失敗會輸出 Critical 診斷訊息，正式環境須監控此訊息並以 Windows ACL 保護日誌目錄。

目前只有已登入且當下仍為超級管理員的使用者可開啟 `/admin/audit`。日期依系統設定時區解讀，跨 UTC 日期讀取相鄰檔案；查詢結果可分頁並開啟單筆 JSON 詳細。查閱行為不寫入稽核日誌。清理按鈕先預覽與確認，再依 UTC 檔名刪除已完整保存超過 365 日的新版檔案；完成或失敗皆以視窗顯示結果。舊版 `.txt` 檔不會納入查詢或清理。網站不執行日誌備份，需由外部備份工具處理。

## 檔案管理與上傳

`/manage/files` 為管理主頁，以麵包屑顯示目前位置。可切換、建立、重新命名及刪除資料夾；檔案可重新命名、複製、搬移與刪除。複製／搬移使用目的資料夾選擇器，可調整目的檔名，同名時拒絕操作並保留原檔。複製預填「原檔名 - 複本」。

刪除前會顯示確認視窗。資料夾先檢查所有層級的檔案及子資料夾數量；內容於確認期間變更時，拒絕刪除並要求重新檢查。含隱藏、系統、連結或資料庫等受保護項目的資料夾拒絕刪除。刪除無網站內復原功能，取消確認不變更資料。中途遇到檔案占用或外部異動可能部分完成，畫面會提示重新整理確認結果。

點選「上傳檔案」前往 `/manage/files/upload?path=目前位置`，沿用既有上傳介面；「返回檔案管理」回到相同資料夾。管理操作與上傳端點使用 FileManagement 政策，每次管理操作在服務端檢查權限。既有 Development 匿名測試開關亦允許管理操作；正式環境需登入且具有管理員或超級管理員角色。

檔案下載與檔案管理清單皆採伺服器端分頁，可選每頁 10、20、50 或 100 筆；目前尚無批次選取。頁碼與每頁筆數保存在網址查詢參數中，切換資料夾時保留每頁筆數並回到第一頁。

可在專案根目錄執行以下獨立檢查，測試資料僅建立於 `output/management-checks`：

```powershell
dotnet build Report/tests/Report.ManagementChecks/Report.ManagementChecks.csproj -o output/management-tests -p:UseAppHost=false
dotnet output/management-tests/Report.ManagementChecks.dll $PWD.Path
```

## 第一階段檔案上傳

`/manage/files/upload` 會醒目顯示目前上傳位置，並將大型拖曳區與「選取檔案」按鈕分開。頁面下方的「上傳資料夾」只列出目前位置的子資料夾；非根目錄的第一列固定為「回上一層」。切換後，畫面顯示及後續加入佇列的上傳目標會同步更新。

上傳使用獨立 HTTP 串流端點 `/files/upload`，每次傳送一個檔案，批次依序處理。每個檔案在加入佇列時固定當時的目標資料夾；同名檔案完整接收後直接覆蓋。

此階段依使用者要求，只依 `App_Data/FileType.txt` 檢查最後一段副檔名（不分大小寫），不檢查 MIME、檔案內容或執行 Defender 掃描，參數設定完成後已套用可調整的單檔上限，預設 50 MB，頁面可設定 1–99 MB，Kestrel／ASP.NET Core IIS 請求上限為 100,000,000 bytes；未來若使用 IIS 或其他反向代理，仍須另行配合主機限制。這些是目前測試階段的行為，尚未完成原需求的正式上傳安全與容量驗收。

清單遺失、空白或無效時拒絕上傳。上傳暫存資料夾可由超級管理員在「系統設定 → 檔案儲存」指定；既有設定未指定時沿用網站內容根目錄下的 `App_Data/UploadTemp`。暫存資料夾與文件根資料夾必須位於同一磁碟區，使用 UNC 路徑時必須位於同一網路共享。暫存檔成功或失敗後清理；需重試的檔案目前可重新選取。此階段尚未提供單檔取消／重試按鈕及服務中斷後的殘留暫存清理。

校內文件下載系統的 ASP.NET Core 10 Blazor Web App。

## 開發環境

- .NET SDK 10.0.401 或相容的 10.0 功能版本
- Windows（正式環境為 Windows Server 2022 與 IIS 10）

## 啟動

```powershell
dotnet run --project .\src\Report.Web\Report.Web.csproj
```

首頁 `/` 不須登入，依序提供網站標題與登入入口、介紹橫幅、網站公告及版權頁尾。公告尚未提供內容，目前顯示空狀態。登入頁位於 `/login`，受登入保護的文件根目錄清單移至 `/files`。

首頁使用 `src/Report.Web/wwwroot/index.htm` 的 HTML 模板，樣式位於 `src/Report.Web/wwwroot/css/home.css`。`/` 與 `/index.htm` 都會以目前「網站標示」設定輸出首頁，不載入 Blazor；設定中的文字會做 HTML 編碼。可直接編輯模板與樣式調整版面；版權年份仍為 HTML 內的固定文字，需手動更新。登入與檔案頁繼續使用 Blazor。

目前已完成登入頁面、圖形驗證碼、POP3／本機密碼／學生資料庫驗證及受保護主版面。登入票證透過 Cookie Authentication 的 `ITicketStore` 保存於伺服器端工作階段快取；瀏覽器的非持久性 Session Cookie 僅保存不透明索引，登出時會移除伺服器端票證。Google Workspace 登入仍待接入。

管理名單新增、修改或撤銷後，作用中的 Blazor circuit 會依帳號接收角色異動通知，強制要求 `/auth/refresh-session` 重新查詢 Access 並更新或撤銷伺服器端票證。降權後若原頁面已不再允許，管理員導向檔案管理，一般使用者導向檔案下載。畫面同步不取代服務及端點的即時授權檢查。

設定集中在 `src/Report.Web/appsettings.json` 的 `Report` 區段。正式部署時，敏感資料應由 IIS 環境變數或外部設定來源提供，不應提交到版本控制。`Report:PublicBaseUrl` 必須設定為使用者實際開啟網站的可信任 HTTPS 公開基底網址（不含查詢字串或片段），供複製下載連結組成完整網址。

## Google Workspace 認證部署

Google 認證包含兩條彼此獨立的流程：OAuth Web Client 讓使用者在瀏覽器完成 Google 登入；服務帳戶透過 Domain-wide Delegation（DWD）模擬具群組唯讀權限的 Workspace 帳號，呼叫 Admin SDK Directory API `members.hasMember`，確認登入 Email 是否為單一授權群組的直接或同網域巢狀成員。建立服務帳戶的人不必是被模擬的 Workspace 帳號，兩者不應共用權限。

目前版本尚未接入 Google 登入端點，系統設定會維持 Google 開關關閉。以下步驟可先完成部署準備；只有安裝包含正式 Google 串接的版本、通過設定驗證及群組查詢後，才可由超級管理員啟用 Google 登入。

### 1. 準備授權群組

1. 在 Google Workspace 建立或選定一個授權群組，例如 `report-users@school.edu.tw`。
2. `Report:GoogleAuth:Group` 必須使用群組的完整 Email，不使用顯示名稱或只有 `@` 前段的簡稱。
3. 將允許登入的帳號直接加入此群組，或加入同一 Workspace 網域內的子群組。`members.hasMember` 可判斷直接及巢狀成員；巢狀查詢要求使用者與目標群組位於同一網域。
4. 系統只應查詢設定中的這一個群組，不接受瀏覽器指定其他 `groupKey`。Groups Reader 權限本身可能讀取組織內其他群組，無法限制成只讀取單一群組，因此應由應用程式設定固定查詢範圍。

### 2. 建立 Workspace 專用委派帳號

1. 由 Workspace 管理員建立專用個別帳號，例如 `report-api@school.edu.tw`。此帳號不是 Google Cloud 服務帳戶，也不要使用 Google Group 取代。
2. 以 Workspace 超級管理員進入「目錄 → 使用者 → 該帳號 → 管理員角色與權限」，指派內建 **Groups Reader**；亦可建立只包含 `Groups → Read` Admin API 權限的自訂管理員角色。
3. 不授予超級管理員、群組寫入、使用者管理或 Google Cloud 專案管理權限。Groups 權限通常是組織層級，不能用機構單位限制到單一群組。
4. 帳號必須保持啟用，否則 DWD 模擬與群組查詢可能失敗。不要把帳號密碼交給網站；程式只使用完整 Email 作為委派對象。
5. 為互動登入設定唯一高強度密碼及安全金鑰／Passkey 兩步驟驗證，不作日常郵件、Drive 或 Cloud Console 使用。兩步驟驗證不會保護 DWD 私鑰被盜用的情境，服務帳戶憑證仍須另外嚴格保護。

### 3. 建立 Google Cloud 專案及 OAuth Web Client

1. 由既有且受信任的 Google Cloud 專案管理員建立或選擇專案；不需要讓 `report-api@school.edu.tw` 管理 Cloud 專案。
2. 在「API 和服務 → 程式庫」啟用 **Admin SDK API**。
3. 設定 OAuth 同意畫面。只供同一 Workspace 機構使用時，應選擇組織內部應用，並填妥應用程式名稱、支援 Email 及管理員要求的資訊。
4. 在「API 和服務 → 憑證 → 建立憑證」建立 **OAuth Client ID**，應用程式類型選擇 **Web application**。
5. 登錄授權重新導向 URI。正式環境必須是完整 HTTPS 網址，且路徑與 `CallbackPath` 完全相同，例如：

   ```text
   https://report.school.edu.tw/signin-google
   ```

   本機測試可另外登錄 Google 允許的 localhost URI，例如：

   ```text
   http://localhost:5055/signin-google
   ```

6. 保存 OAuth Client ID 與 Client Secret。Client ID 是公開識別碼，但仍建議與其他環境專用值一併由部署設定提供；Client Secret 絕不可提交至 Git。

### 4. 建立服務帳戶

1. 在同一 Cloud 專案進入「IAM 與管理 → 服務帳戶 → 建立服務帳戶」。名稱可使用 `report-group-membership-reader`。
2. Admin SDK 的 Workspace 權限不是 Cloud IAM 專案角色；此服務帳戶通常不需 Owner、Editor 或其他廣泛 Cloud 專案角色。
3. 開啟服務帳戶詳細資料，展開進階設定，在 Domain-wide delegation 區域取得服務帳戶的**數字 Client ID**。不要使用服務帳戶 Email，也不要誤用以 `.apps.googleusercontent.com` 結尾的 OAuth Web Client ID。

### 5. 由 Workspace 超級管理員授權 DWD

1. 以 Workspace 超級管理員登入 [Google 管理控制台](https://admin.google.com/)。
2. 前往「安全性 → 存取權與資料控管 → API 控制項 → 管理全網域委派」。看不到「安全性」時先展開「顯示更多」。
3. 點選「新增」，在用戶端 ID 填入服務帳戶的數字 Client ID。
4. OAuth 範圍只授予群組成員唯讀權限：

   ```text
   https://www.googleapis.com/auth/admin.directory.group.member.readonly
   ```

5. 點選「授權」。權限通常數分鐘內生效，部分環境可能需要最多 24 小時。
6. DWD 畫面不會指定 `report-api@school.edu.tw`；應用程式在取得存取權杖時，才以 `DelegatedAdminEmail` 作為 JWT 的 `sub`，把服務帳戶與該 Workspace 帳號建立執行期關聯。

實際有效權限是 DWD OAuth scope、被模擬帳號的 Workspace 管理角色，以及程式實際呼叫 API 三者的交集。DWD 技術上可在已授權 scope 內模擬網域使用者，因此不得擴大 scope，並須限制誰可以管理服務帳戶、建立金鑰或修改 DWD。

### 6. 建立與保護服務帳戶金鑰

若 IIS 主機沒有使用 Workload Identity Federation、`signJwt` 或其他無長期金鑰方案，才建立 JSON 金鑰：

1. 在 Cloud Console 開啟服務帳戶的「金鑰」頁籤。
2. 選擇「新增金鑰 → 建立新的金鑰 → JSON」。瀏覽器只在建立時下載私鑰；遺失時應建立新金鑰並撤銷舊金鑰，不能再次下載同一把私鑰。
3. 下載後立即移出 Downloads，不透過 Email、聊天訊息或一般共享目錄傳遞。
4. 金鑰必須放在專案、發布目錄、`wwwroot`、文件根目錄及 Git 工作區之外，例如：

   ```text
   D:\ReportSecrets\google-service-account.json
   ```

5. 使用 NTFS ACL 關閉不必要的繼承，只允許指定維運管理員、`SYSTEM` 與正式 IIS App Pool 身分存取；網站身分只需讀取，不需修改或刪除權限。主機磁碟應啟用加密，必要時啟用檔案存取稽核。
6. 測試與正式主機使用不同金鑰。建立或輪替新金鑰並確認服務正常後，立即撤銷不再使用的舊金鑰。

Google 建議能不用服務帳戶長期 JSON 私鑰時，優先採用 Workload Identity Federation 或 `signJwt`。目前 Windows Server／IIS 部署模型以受 ACL 保護的 JSON 路徑為既定設定；若日後導入無金鑰方案，須同步修改部署與應用程式憑證載入方式。

### 7. 開發環境使用 User Secrets

`src/Report.Web/appsettings.json` 只保留空白欄位及 `CallbackPath`，不得放入真實 Google 設定。專案已包含 `UserSecretsId`，在 `Report` 目錄執行以下命令設定本機開發值：

```powershell
dotnet user-secrets set "Report:GoogleAuth:Domain" "school.edu.tw" --project .\src\Report.Web\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:Group" "report-users@school.edu.tw" --project .\src\Report.Web\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:ClientId" "OAuth Web Client ID" --project .\src\Report.Web\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:ClientSecret" "OAuth Client Secret" --project .\src\Report.Web\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:RedirectUri" "http://localhost:5055/signin-google" --project .\src\Report.Web\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:ServiceAccountCredentialsPath" "D:\ReportSecrets\google-service-account-test.json" --project .\src\Report.Web\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:DelegatedAdminEmail" "report-api@school.edu.tw" --project .\src\Report.Web\Report.Web.csproj
```

User Secrets 儲存在目前 Windows 使用者設定檔的 `%APPDATA%\Microsoft\UserSecrets\<UserSecretsId>\secrets.json`，位於 Git 工作區外，但內容未加密，只適合開發測試。`dotnet user-secrets list` 會顯示實際值，不應把輸出貼入問題追蹤、日誌或維運文件。

### 8. 正式 IIS 部署設定

正式環境不使用開發者 User Secrets。由主機部署或受保護的秘密來源提供以下 ASP.NET Core 設定鍵；環境變數使用雙底線表示巢狀設定：

```text
Report__GoogleAuth__Domain
Report__GoogleAuth__Group
Report__GoogleAuth__ClientId
Report__GoogleAuth__ClientSecret
Report__GoogleAuth__RedirectUri
Report__GoogleAuth__ServiceAccountCredentialsPath
Report__GoogleAuth__DelegatedAdminEmail
```

正式值範例規則：

- `Domain`：純 Workspace 網域，不含 `https://`、路徑、服務埠或 `@`。
- `Group`：同網域授權群組的完整 Email。
- `ClientId`／`ClientSecret`：OAuth Web Client 憑證，不是服務帳戶的數字 Client ID。
- `RedirectUri`：完整 HTTPS URI，必須與 Google Cloud Console 登錄值逐字一致，路徑為 `/signin-google`。
- `ServiceAccountCredentialsPath`：IIS 主機上 JSON 私鑰的完整實體路徑。
- `DelegatedAdminEmail`：具有 Groups Reader 或等效 `Groups → Read` 權限的啟用中個別 Workspace 帳號。

避免將真實環境變數直接寫入會進入版本控制的 `web.config`。部署後確認 IIS App Pool 身分能讀取金鑰，但一般網站內容、靜態檔案處理及文件下載功能無法取得該檔案。

### 9. 啟用前驗證清單

- Google Cloud 專案已啟用 Admin SDK API。
- OAuth Web Client 的 Redirect URI 與實際網站 URI 完全相同。
- DWD 清單使用服務帳戶數字 Client ID，scope 只有 `admin.directory.group.member.readonly`。
- `DelegatedAdminEmail` 帳號啟用且具有群組唯讀管理權限。
- 服務帳戶 JSON 存在、格式為 `service_account`，IIS 身分可讀且其他非必要帳號不可讀。
- `Group` 是完整 Email，直接成員及同網域巢狀成員可通過；非成員、個人 Gmail 與其他網域帳號被拒絕。
- Google Token、網域或群組查詢任一失敗時直接拒絕，不轉入學生資料庫備援。
- `appsettings.json`、Git staged diff、發布包及網站可下載範圍均不含 Client Secret、JSON 私鑰或 Token。
- 完成正式串接版本的啟用前檢查後，才由超級管理員在「系統設定 → Google 認證」開啟 Google 登入。

常見錯誤：`redirect_uri_mismatch` 表示 Redirect URI 未逐字一致；`unauthorized_client` 通常是 DWD 未登錄正確的服務帳戶數字 Client ID 或尚未生效；`access_denied`／403 通常是 scope、委派帳號管理角色、API 控制政策或 Admin SDK API 設定不足。診斷日誌不得記錄 Client Secret、JSON 私鑰、存取權杖或完整 ID Token。

官方參考：[Google OpenID Connect](https://developers.google.com/identity/openid-connect/openid-connect)、[Google 服務帳戶與 DWD](https://developers.google.com/identity/protocols/oauth2/service-account)、[Admin SDK `members.hasMember`](https://developers.google.com/workspace/admin/directory/reference/rest/v1/members/hasMember)、[服務帳戶金鑰安全建議](https://cloud.google.com/iam/docs/best-practices-for-managing-service-account-keys)、[ASP.NET Core User Secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets?view=aspnetcore-10.0)。

目前開發環境暫時允許免登入瀏覽 `/files`，由 `appsettings.Development.json` 的 `Report:Development:AllowAnonymousFileBrowsing` 控制。改為 `false` 並重新啟動即可恢復登入檢查；此開關只在 `Development` 環境生效。匿名瀏覽時右上角顯示「匿名」，登出按鈕可見但停用。

點選資料夾名稱或「進入」可切換資料夾，路徑導覽及「返回上層」可返回父目錄；網址以 `path` 查詢參數保存相對位置，支援重新整理及瀏覽器上一頁。每層僅列出前 200 個可見項目，拒絕上層跳脫路徑、Hidden／System 資料夾及目錄連結。點選檔名以受防偽保護的 POST `/files/direct-download` 串流單一檔案，不產生可分享網址或定位紀錄；依副檔名顯示不同圖示，Access 資料庫、鎖定檔及其附加副檔名備份不列出也不允許下載。

單檔另有「複製下載連結」操作。第一次使用時才在 `App_Data/FileLinkLocations.json` 建立路徑定位版本，並複製有效180日的受保護下載準備頁網址；所有分享下載仍須登入及通過當下授權。登入成功後顯示檔名、期限、「下載檔案」與「回到系統的檔案列表頁」，只有按下下載才呼叫支援 Range 的串流端點。超級管理員可由「系統設定 → 檔案定位連結」前往 `/admin/file-links` 查詢與分頁、逐筆刪除定位紀錄，或預覽並清理不存在或不再允許下載的定位紀錄；兩種刪除都不移除實體檔案。逐筆刪除會使該路徑所有既有分享 token 失效，再次複製時建立新定位版本。

## 系統設定（2026-09-14）

超級管理員由 `/admin/settings` 分區儲存：文件根目錄、單檔大小、通關密語、時間顯示、POP3、Google／學生啟用開關及副檔名清單。開發環境沿用既有暫時超級管理員政策；正式環境不開放匿名設定。

「網站標示」包含網站名稱（預設「校內文件服務」）及英文簡稱（預設 `Report`），兩欄一起儲存至 `App_Data/SystemSettings.json`。更新後首頁、登入頁、側邊欄及瀏覽器標題使用新值；既有設定檔未含此組時沿用預設值。

首次從 appsettings／環境參數初始化；第一次儲存後建立 `App_Data/SystemSettings.json`，後續優先載入。通關密語依需求明文保存並可由設定頁讀回，不記錄於日誌。檔案須以 Windows ACL 限制服務帳號與維運人員，勿放進 wwwroot、文件根目錄或版本控制。部署時保留此檔、FileType.txt 及金鑰；無法登入時停止網站，備份後由維運修復設定並重新啟動。檔案錯誤時不回退預設；已儲存的設定遺失應還原外部備份。

Google 除 Enabled 外，其餘參數預留於 appsettings.json，真實 ClientSecret 等由環境變數／受保護部署設定提供。Google 認證尚未接入，目前開關預設關閉，嘗試啟用會拒絕並說明原因；停用時登入頁隱藏入口，端點回傳 404。學生資料庫驗證已接入，啟用前會檢查資料庫可讀及必要登入欄位。

根目錄切換不搬移原檔，上傳或檔案異動進行中禁止切換。分享連結及佇列包含 rootVersion；切換後舊版本拒絕。分享 token 另含逐檔定位版本及 UTC 到期時間，只負責定位與防竄改，不取代登入授權。`FileLinkLocations.json`、其 `.bak`、Data Protection 金鑰、系統設定及文件根目錄應納入一致的外部備份。

設定檢查（資料只建立於 output）：

```powershell
dotnet run --project Report/tests/Report.SettingsChecks/Report.SettingsChecks.csproj -- $PWD.Path
```
