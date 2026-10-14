# PasswordHasher 轉換工具指南

## 第一部分：使用方式

### 1. 工具用途與環境

`CsvHasher.exe` 可將任意 CSV 中指定欄位的明文密碼轉換成 ASP.NET Core 10 `PasswordHasher` 雜湊，將結果新增於最後一欄 `hash_txt`。工具不限定學生資料、資料庫欄名或帳號欄位；資料庫匯入由管理者自行處理。

交付版本為 **Windows x64 自包含單檔命令列工具**。使用者只需取得發布後的 `CsvHasher.exe`，不需安裝 .NET 10 SDK、.NET Runtime、ASP.NET Core Runtime、Access 或 ACE provider，也不需攜帶原始碼、DLL 或 PowerShell 腳本。

執行時會自動將內含的必要原生元件解壓至使用者暫存目錄，因此該目錄須可寫入。這些是執行階段自動管理的快取，不需管理者另行安裝套件。CSV 所在目錄也需有寫入權限，以產生結果檔。

### 2. 執行命令

在 EXE 所在目錄開啟 PowerShell 或命令提示字元：

```powershell
.\CsvHasher.exe .\accounts.csv Password
```

兩個參數依序為 CSV 檔名（可含路徑）及欲轉換的欄位名稱。相對路徑以目前工作目錄為準，含空白的路徑或欄名請加上引號：

```powershell
.\CsvHasher.exe "C:\Import Data\accounts.csv" "初始密碼"
```

僅執行 `CsvHasher.exe`，或加上 `--help`／`-h` 時，會顯示用法並以結束碼 `0` 結束，不要求互動輸入參數。參數不完整、空白或過多時，顯示用法並以結束碼 `1` 結束；轉換完成的結束碼為 `0`。請從終端機執行；直接雙擊 EXE 時，用法顯示後視窗可能立即關閉。

### 3. CSV 與輸出規則

- 輸入副檔名須為 `.csv`，編碼須為 **UTF-8 BOM**，使用逗號分隔，第一筆記錄為欄名。
- 欄名不可為空白或重複；欄名比對不區分英文大小寫，不自動刪除前後空白。
- 支援雙引號包覆的欄位、欄位內逗號及換行；欄位內的雙引號以兩個雙引號表示。各筆資料的欄位數須與標頭一致。
- 輸出位於來源檔同一目錄，例如 `accounts.csv` 轉成 `accounts.hashed.csv`，編碼同為 **UTF-8 BOM**。
- 保留原有欄位順序與解析後的字串值，最後新增 `hash_txt`；輸出統一以雙引號包覆欄位，記錄間使用 CRLF 換行，並非保留來源檔的逐位元格式。
- 原始檔不修改。來源已有 `hash_txt`，或輸出路徑已存在時，提示錯誤並停止，不覆寫。

例如來源：

```csv
帳號,Password
user01,001234
user02,
user03,"   "
```

輸出會有 `帳號`、`Password`、`hash_txt` 三欄。第 1 筆會產生雜湊，第 2、3 筆的 `hash_txt` 為空字串；完成時會提示略過資料列 `2, 3`。

### 4. 缺值、錯誤與完成提示

指定欄位為空字串或全部由空白字元組成時，略過雜湊，保留該筆資料，`hash_txt` 留空。其他密碼完整保留前導零、大小寫與前後空白，不轉成數字、不執行 Trim。

列號從第一筆資料的 `1` 開始，不含標頭。引號內有換行仍算同一筆資料，不以實體檔案行數計算。

檔案不存在、指定欄位不存在、標頭不合法、CSV 結構錯誤、編碼不符或無法讀寫時，提示錯誤並以結束碼 `1` 停止。整列缺少欄位屬結構錯誤；空密碼請以空欄位表示，例如 `user02,`。

成功時顯示輸出路徑、成功雜湊筆數、略過筆數及所有略過的資料列號。只有標頭而無資料的 CSV 會產出含 `hash_txt` 的標頭，成功與略過筆數皆為零。

### 5. 管理者後續作業

輸出檔仍含原明文欄位，須與來源檔一樣妥善保管，不應放入網站可下載目錄或版本控制。匯入 Access 或其他系統時，管理者應將 `hash_txt` 對應至目標系統的密碼雜湊欄位，並檢查略過的空白值是否可接受。

本工具不連接資料庫、不判斷帳號是否重複，也不處理新增帳號、更新既有資料或密碼重設的業務規則。指定的來源欄位應是明文；工具不自動辨識已有雜湊，避免把既有雜湊再次當成密碼處理。

## 第二部分：工具設計原則

1. **通用且職責單純**：僅接受 CSV 路徑及指定欄名，新增固定欄名 `hash_txt`；不綁定網站專案、學生資料結構或資料庫名稱。匯入資料庫由管理者負責。
2. **獨立 Console 工具與官方實作**：由 .NET 10 C# Console 專案統一處理參數、檔案檢查、CSV 解析、雜湊與結果回報。使用 `Microsoft.AspNetCore.Identity.PasswordHasher<string>`，不自行拼裝摘要或 Salt 格式；不引用網站專案，亦不透過 PowerShell 包裝。
3. **符合既有驗證方式**：採用官方預設 Identity V3 格式，每筆由框架產生獨立隨機 Salt，輸出為完整雜湊字串。內建實作不將使用者 ID 納入雜湊計算，因此工具不需要額外帳號參數。每筆生成後以 `VerifyHashedPassword` 驗證；相同密碼可產生不同結果，不以雜湊字串相等判斷密碼是否正確。
4. **先檢查再輸出**：完整解析並檢查 CSV、標頭及欄位數後才開始雜湊。缺值或全空白依約略過；其他資料或結構錯誤停止，不發布部分完成的 CSV。
5. **保留原始資料**：不自動修整密碼、不改變前導零或大小寫、不移除其他欄位，也不修改來源檔。欄名與資料值均不套用資料庫命名規則。
6. **避免意外覆寫**：先在同目錄寫入隨機名稱暫存檔，全部完成後才以不覆寫方式移至 `*.hashed.csv`。處理失敗時嘗試清理暫存檔；遇到程序被強制終止等情況，可能留下暫存檔，須按來源資料相同標準保管及清除。
7. **回報必要資訊**：操作訊息僅顯示用法、錯誤原因、筆數、輸出路徑與列號，不輸出密碼、雜湊或完整資料列。缺值不是整批失敗，但必須在完成提示中揭露。
8. **相容性驗證**：以官方驗證器及端到端檢查確認雜湊可驗證、特殊字元可往返、列號正確，以及錯誤情境不產出或覆寫目標檔。

### 開發者建置、發布與驗證

開發者電腦需要 .NET 10 SDK；使用者電腦不需要。於儲存庫根目錄執行：

```powershell
dotnet publish .\Report\tools\CsvHasher\CsvHasher.csproj -c Release -o .\output\CsvHasher\win-x64
```

交付檔案為 `output/CsvHasher/win-x64/CsvHasher.exe`。`dotnet build` 產生的 EXE 與發布單檔不同，請交付 **publish 輸出目錄**中的版本。

專案已預設 `RuntimeIdentifier=win-x64`、`SelfContained=true`、`PublishSingleFile=true`、`IncludeNativeLibrariesForSelfExtract=true`；偵錯資訊內嵌，發布不需要附帶 PDB。此版本針對 Windows x64，其他平台需另行發布對應版本。

.NET 執行環境隨 EXE 打包；日後更新內含執行環境時，開發者需使用更新的 SDK／執行階段套件重新發布並交付 EXE。

端到端測試需另外安裝 Python，於儲存庫根目錄執行：

```powershell
python .\Report\tests\Test-CsvHasher.py
```

測試會重新發布 EXE，檢查雜湊、CSV、錯誤處理與略過列號，並將單一 EXE 複製至獨立目錄，清空 PATH、指定不存在的 .NET 搜尋目錄，驗證其使用內含元件完成轉換。這是本機隔離驗證，未取代於全新 Windows 電腦的部署測試。

參考：[Microsoft PasswordHasher API](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.identity.passwordhasher-1?view=aspnetcore-10.0)。

發布參考：[Microsoft .NET 單檔發布文件](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)。

