param(
    [Parameter(Mandatory=$true)][string]$DatabasePath,
    [Parameter(Mandatory=$true)][string]$BackupDirectory
)

$ErrorActionPreference = 'Stop'
$database = [IO.Path]::GetFullPath($DatabasePath)
$backupRoot = [IO.Path]::GetFullPath($BackupDirectory)
New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
$backupPath = Join-Path $backupRoot ('student-before-auth-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-ffff') + '.accdb')

# Take a consistent backup before obtaining the exclusive DAO connection.
$source = [IO.File]::Open($database, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    $backup = [IO.File]::Open($backupPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $source.CopyTo($backup); $backup.Flush($true) } finally { $backup.Dispose() }
} finally { $source.Dispose() }

$requiredFields = @('DB_Classname','DB_SeatNo','DB_Id','DB_Name','DB_Sex','DB_Password','DB_Year')
$engine = New-Object -ComObject DAO.DBEngine.120
$db = $engine.OpenDatabase($database, $true, $false)
try {
    $table = $db.TableDefs.Item('Student')
    $available = @($table.Fields | ForEach-Object Name)
    foreach ($name in $requiredFields + @('DB_Description')) {
        if ($available -notcontains $name) { throw "Required field '$name' is missing from Student." }
    }

    foreach ($name in $requiredFields) {
        $escaped = $name.Replace(']', ']]')
        $missing = $db.OpenRecordset("SELECT Count(*) AS N FROM Student WHERE [$escaped] Is Null OR [$escaped] = ''")
        try {
            if ($missing.Fields.Item('N').Value -ne 0) { throw "Field '$name' contains null or empty data; schema was not changed." }
        } finally { $missing.Close() }
    }

    $passwords = $db.OpenRecordset('SELECT DB_Id, DB_Password FROM Student')
    try {
        while (-not $passwords.EOF) {
            $value = [string]$passwords.Fields.Item('DB_Password').Value
            $valid = $false
            try {
                $decoded = [Convert]::FromBase64String($value)
                $valid = $decoded.Length -gt 1 -and $decoded[0] -eq 1
            } catch { $valid = $false }
            if (-not $valid) { throw "DB_Password contains data that is not ASP.NET Core PasswordHasher format." }
            $passwords.MoveNext()
        }
    } finally { $passwords.Close() }

    foreach ($name in $requiredFields) {
        $field = $table.Fields.Item($name)
        $field.Required = $true
        $field.AllowZeroLength = $false
    }
    $description = $table.Fields.Item('DB_Description')
    $description.Required = $false
    $description.AllowZeroLength = $true

    $passwordField = $table.Fields.Item('DB_Password')
    $passwordField.ValidationRule = 'Len([DB_Password]) Between 80 And 255 And [DB_Password] Not Like "*[!A-Za-z0-9+/=]*"'
    $passwordField.ValidationText = 'DB_Password must contain ASP.NET Core PasswordHasher data.'

    $indexNames = @($table.Indexes | ForEach-Object Name)
    if ($indexNames -contains 'DB_Pid') { $table.Indexes.Delete('DB_Pid') }
    if ($indexNames -notcontains 'IX_Student_DB_Name') {
        $nameIndex = $table.CreateIndex('IX_Student_DB_Name')
        $nameIndex.Fields.Append($nameIndex.CreateField('DB_Name'))
        $nameIndex.Primary = $false
        $nameIndex.Unique = $false
        $nameIndex.IgnoreNulls = $false
        $table.Indexes.Append($nameIndex)
    }

    [pscustomobject]@{
        Database = $database
        Backup = $backupPath
        Status = 'Student fields required; password index removed; DB_Name non-unique index created'
    }
} finally { $db.Close() }
