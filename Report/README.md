# Report 開發注意事項

By JohnAxer. 2026.10.13 19:20

校內文件服務網站，使用 ASP.NET Core 10、Blazor Web App（Interactive Server）及 Microsoft Access。提供登入、文件瀏覽與下載、檔案管理、系統設定及稽核紀錄；同一份程式可部署於網站根目錄或 IIS 子應用程式。

## 文件入口

| 文件 | 用途 |
| --- | --- |
| [網站開發需求文件](../docs/網站開發需求文件.md) | 功能規則、技術架構、部署契約與驗收條件 |
| [應用程式安裝指南](../docs/應用程式安裝指南.md) | IIS 準備、Google 認證設定與伺服器安裝步驟 |
| [PasswordHasher 轉換工具指南](../docs/PasswordHasher轉換工具指南.md) | 通用 CSV 密碼雜湊轉換工具的使用方式與設計原則 |
| [App_Data 說明](src/App_Data/README.md) | 資料目錄說明 |

## 專案結構

```text
Report/
  Report.slnx
  src/                         網站專案與程式
    Report.Web.csproj
    App_Data/                  本機執行資料
    wwwroot/                   靜態資源
  Template/                    部署初始化資料庫
  tools/                       建置、安裝設定與資料維護工具
  tests/                       自動化檢查
```

## 開發環境與啟動

開發端需要 Windows、.NET 10 SDK，以及與網站程序位元架構一致的 Access Runtime／ACE provider。以下命令均在 **Report 資料夾**執行。

```powershell
dotnet build .\Report.slnx -c Release
dotnet run --project .\src\Report.Web.csproj --launch-profile http
```

測試網址為 `http://localhost:5055`。需要監看程式變更時：

```powershell
dotnet watch --project .\src\Report.Web.csproj run --launch-profile http
```

按 Ctrl + C 停止網站。服務註冊、啟動管線或專案位置變更後，須完整重啟；若編譯時執行檔被占用，先停止舊網站程序。

本機非機密設定位於 `src/appsettings.json`；開發機密使用以下 ASP.NET Core User Secrets。正式環境設定與開發資料分開管理。

## 開發機密：ASP.NET Core User Secrets

接手開發時，不要把真實 Client Secret、私鑰或其他機密填入會提交的 `appsettings.json`、`appsettings.Development.json`、程式碼或腳本。專案已設定 `UserSecretsId`，不需再執行 `dotnet user-secrets init`；以 Development 啟動時，`WebApplication.CreateBuilder` 會自動載入目前 Windows 使用者的 User Secrets。

若要測試 Google Workspace 登入，啟動網站前先設定以下本機參數。非機密的網域、Client ID 與路徑也放入 User Secrets，避免將個人測試環境寫回共用設定檔。

| 設定鍵 | 要填入的內容 |
| --- | --- |
| `Report:PublicBaseUrl` | 本機實際網址；使用上述 http 啟動方式時為 `http://localhost:5055` |
| `Report:GoogleAuth:Domain` | 純 Workspace 網域，例如 `school.edu.tw` |
| `Report:GoogleAuth:Group` | 該網域內唯一授權群組的完整 Email |
| `Report:GoogleAuth:ClientId` | OAuth Web application Client ID，不是服務帳戶數字 Client ID |
| `Report:GoogleAuth:ClientSecret` | 同一 OAuth Web Client 的 Client Secret，屬機密 |
| `Report:GoogleAuth:RedirectUri` | 完整回呼網址；此例為 `http://localhost:5055/signin-google`，須在 Google Console 登錄相同值 |
| `Report:GoogleAuth:ServiceAccountCredentialsPath` | 網站與 Git 工作區之外的服務帳戶 JSON 私鑰完整路徑 |
| `Report:GoogleAuth:DelegatedAdminEmail` | 同網域且具有群組唯讀管理權限的 Workspace 委派帳號完整 Email |

在 **Report 資料夾**執行下列命令前，先將示例值替換成自己的開發設定；請勿將填入真實值的命令存回此文件或其他版本控制檔案。

```powershell
dotnet user-secrets set "Report:PublicBaseUrl" "http://localhost:5055" --project .\src\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:Domain" "school.edu.tw" --project .\src\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:Group" "report-users@school.edu.tw" --project .\src\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:ClientId" "請替換為開發用 OAuth Client ID" --project .\src\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:ClientSecret" "請替換為開發用 OAuth Client Secret" --project .\src\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:RedirectUri" "http://localhost:5055/signin-google" --project .\src\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:ServiceAccountCredentialsPath" "D:\ReportSecrets\google-service-account-test.json" --project .\src\Report.Web.csproj
dotnet user-secrets set "Report:GoogleAuth:DelegatedAdminEmail" "report-api@school.edu.tw" --project .\src\Report.Web.csproj
```

- `CallbackPath` 保持共用設定的 `/signin-google`；若改用 HTTPS、不同連接埠或子路徑，須同步更新 PublicBaseUrl、RedirectUri 與 Google Console。PublicBaseUrl 本身不會替本機主機建立子應用程式前綴。
- 私鑰 JSON 本體不放入 User Secrets，只記錄其路徑；開發帳號須能讀取該檔。Google 專案的 Admin SDK API、服務帳戶 DWD 及委派帳號權限也須先備妥，細節見安裝指南。
- 提供憑證不等於啟用 Google 登入。`Report:GoogleAuth:Enabled` 由超級管理員在系統設定驗證後開啟，保存於 `App_Data/SystemSettings.json`，不以 User Secrets 取代日常開關。不測試 Google 時，可保持停用並略過這組參數。
- 通關密語已存在快照時由系統設定管理。若開發環境尚無快照、需要設定初始值，可另以 User Secrets 設定 `Report:LoginSecurity:Passphrase`；快照建立後以快照為準。不要為套用 User Secrets 而刪除既有設定檔。
- POP3 登入密碼由使用者登入時提供；本機管理員與學生密碼以 PasswordHasher 雜湊存於各自資料庫，不將這些登入密碼寫成 User Secrets 的固定設定。

User Secrets 存於 `%APPDATA%\Microsoft\UserSecrets\<UserSecretsId>\secrets.json`，在 Git 工作區之外，但**內容未加密，只供開發使用**。`dotnet user-secrets list` 會顯示完整值，不要將輸出貼到 GitHub、聊天或日誌。正式 IIS 依安裝指南使用部署 JSON、指定集區環境變數及外部私鑰檔，不使用開發者 User Secrets。

## 全站色調與樣式

共用樣式已移至 `src/wwwroot/css/app.css`；元件專用的 `.razor.css` 留在元件旁。首頁、登入、功能頁與 404 均使用 `src/wwwroot/css/theme.css` 選擇色調，預設白藍色。不新增系統設定參數，也不修改登入或認證流程。

管理員可直接編輯部署站台 `wwwroot/css/theme.css`，只保留一行有效的 `@import`：

```css
/* 白藍色 */
@import url("./theme-blue.css");
/* 淡橘色：改為 @import url("./theme-orange.css"); */
/* 淡綠色：改為 @import url("./theme-green.css"); */
```

儲存後重新載入頁面即可，不需編譯或重啟；已開啟的頁面不會自動切換。新增色調時複製一份主題 CSS，維持相同變數名稱，再由 `theme.css` 載入。主題檔只管理色票；圖片、文字與排版分別由圖片、`index.htm` 與 `home.css` 管理。錯誤／警告／成功、檔案類型圖示與校徽保留辨識色。

`index.htm`、`css/home.css`、`css/theme*.css` 不預壓縮，亦不使用指紋端點；首頁動態回應及可編輯 CSS 使用 `Cache-Control: no-store`。`app.css` 及其他編譯資源維持既有指紋及壓縮流程。主題入口須在版面與元件樣式之後載入，保留白藍預設色票供載入失敗時使用。

更新正式站台前備份並保留自行選定的 `theme.css`、新增色票與客製首頁；新的部署包使用標準白藍預設值，請勿直接覆蓋客製選擇。升級時移除舊根目錄的 `app.css` 及其壓縮副本、舊 `index.htm`／`home.css`／主題 CSS 的 `.br`、`.gz`，避免舊副本被伺服器沿用。發佈流程會清理發佈目錄中對應的舊檔，不會自動清理正式站台。

`Publish/SHCH` 與 `Publish/Career` 為獨立首頁套件，分別預設白藍與淡橘；將各自的 `index.htm`、`css/`、圖片複製至新版本網站的 `wwwroot/`，即可讓全站使用該套件選定的色調。這些套件不包含完整網站，正式部署 ZIP 不會自動套用它們。

## 學生班級登入格式

超級管理員可於「系統設定 → 學生帳號認證 → 班級代碼欄位」選擇「班級全稱」（`DB_Classname`）或「班級簡稱」（`DB_Classname_S`）。登入頁範例隨選項切換，只比對所選欄位；教師及管理員的通關密語驗證不變。選項保存於 `SystemSettings.json` 的 `StudentAuth.ClassNameField`，舊設定缺值時預設班級全稱。

啟用學生登入或啟用中切換時，會檢查所選欄位存在且為文字型別。使用簡稱前須由資料來源維運流程提供該欄位及資料，並確認本機、部署範本與正式資料庫結構；網站不會修改資料庫結構。

## 登入入口與找不到頁面

有效登入工作階段再次進入 `/login` 時，一般使用者直接前往 `/files`，管理員及超級管理員前往 `/manage/files`。合法且符合角色限制的功能頁 `returnUrl` 優先使用；登入頁、認證端點及站外網址不可作為此次返回目的地。過期工作階段仍須重新登入，不變更既有帳密、教師通關密語或學生驗證規則。

不存在的頁面（包含舊版 `/Account/Login` 與雙斜線形式）保留 HTTP 404，不轉至首頁。錯誤頁使用獨立版型，顯示「找不到此頁面」與「回到首頁」，無論是否登入都不顯示內頁選單。首頁連結與登入導向支援 IIS 子應用程式路徑。

## 自動化檢查

在 **Report 資料夾**執行：

```powershell
dotnet run --project .\tests\Report.PathBaseChecks\Report.PathBaseChecks.csproj -c Release
dotnet run --project .\tests\Report.SecurityChecks\Report.SecurityChecks.csproj -c Release
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\Deployment\Check-Deployment.ps1
```

以上分別驗證基底路徑、登入安全與隔離的安裝設定流程。其他檢查位於 `tests/`；GoogleChecks 會連線驗證實際 Google 設定，不能視為離線測試。正式 IIS、Workspace 權限及容量驗收依需求文件辦理。

## 產生部署檔

在 **Report 資料夾**執行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tools\Build-Deployment.ps1
```

建置端另需 Python、PyMuPDF、markdown 及 pymdown-extensions，以產生安裝指南 PDF。產物位於工作區的 `Publish/report-iis-win-x64.zip`，僅包含 `setup/` 與 `website/`。`-SkipPublish` 只更新安裝配套、初始資料及封裝，不重新編譯網站；`output/` 不由建置清除。

`setup/Set-Environment.ps1` 是伺服器設定入口，來源維護於 `tools/Set-Environment.ps1`；正式參數只填在伺服器私有副本。安裝順序、四類參數及失敗還原規則見安裝指南與需求文件第 12 節。

首次部署的資料庫取自 `Template/`。更新正式網站時保留既有資料庫、設定、公告、副檔名清單、金鑰與文件，不以初始化檔案覆蓋正式資料。機密、金鑰與執行資料不得提交版本控制或混入部署包。
