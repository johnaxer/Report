# 本機資料庫

## 上傳類型清單

`FileType.txt` 使用 UTF-8，一行一個允許的副檔名（例如 `.pdf`）。設定 `Report:Upload:AllowedFileTypesFile` 為 `App_Data/FileType.txt`，相對於網站內容根目錄。每次上傳會重新讀取清單；空白、遺失或無效清單拒絕上傳。第一階段只檢查副檔名，不檢查檔案內容及大小。既有設定未指定上傳暫存資料夾時使用 `UploadTemp`；超級管理員可改指向與文件根資料夾位於同一磁碟區或同一 UNC share 的其他受保護目錄。暫存目錄不公開下載，也不納入 Git。

`users.accdb` 為 Access 管理名單資料庫，結構依需求文件第 8.2 節建立。

- 資料表：`users`。
- 欄位：`Id`（自動編號主鍵）、`UserId`（30 字元、必填、唯一索引）、`UserName`（50 字元）、`UserRole`（20 字元、必填）、`Description`（長文字）、`CreatedAtUtc`、`UpdatedAtUtc`（必填日期／時間）。
- 角色驗證規則只允許「超級管理員」與「管理員」。
- `UserPassword` 僅接受 ASP.NET Core `PasswordHasher` 格式，不保存明文密碼；POP3 帳號不使用此欄驗證。
- 首位超級管理員為 `admin631`，顯示姓名暫用帳號，認證類型為 `local`。
- 建立與更新時間保存 UTC；Access 欄位本身不帶時區。
- `Student.accdb` 已提供，資料表為 `Student`，網站以唯讀方式接入。`DB_Id` 是唯一學生登入帳號，`DB_Name` 有非唯一搜尋索引，`DB_Password` 保存 ASP.NET Core `PasswordHasher` 完整字串且不建立索引；除 `DB_Description` 外所有欄位均為必填且不得為空字串。
- `Logs` 存放每日一份、UTF-8（無 BOM）的 JSON Lines 稽核檔，檔名為 UTC 日期 `yyyy-MM-dd.jsonl`，每行一筆 JSON。舊版 `.txt` 不納入新版查詢及清理。

資料庫、鎖定檔及稽核日誌不納入 Git。此目錄位於 `wwwroot` 之外，不提供靜態下載。
