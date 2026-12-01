# 工具發佈

工具統一發佈到儲存庫根目錄的 `Publish/Tools/<工具名稱>/`。

## CsvHasher

在儲存庫根目錄執行：

```powershell
dotnet publish Report/tools/CsvHasher/CsvHasher.csproj -c Release
```

預設產生 `Publish/Tools/CsvHasher/CsvHasher.exe`，為 Windows x64 的單檔、自包含版本，使用端不必安裝 .NET。執行時部分內含元件會解壓到系統暫存目錄。

```powershell
.\Publish\Tools\CsvHasher\CsvHasher.exe accounts.csv Password
```

輸入需為 UTF-8 BOM CSV。輸出位於輸入檔旁，名稱為 `accounts.hashed.csv`；既有輸出檔不會被覆寫。

執行時會顯示讀取、解析檢查、雜湊及完成輸出的階段。雜湊進度約每 0.75 秒更新，包含處理筆數、已雜湊及略過筆數、耗時、平均速度與預估剩餘時間。互動終端會更新同一行；重新導向時則逐行記錄。進度送至 stderr，原有結果摘要保留於 stdout。預估時間會隨資料內容及執行速度變動，完成輸出後才顯示 100%。

驗證發佈成品、CSV 轉換、進度回報及隔離執行：

```powershell
python Report/tests/Test-CsvHasher.py
```
