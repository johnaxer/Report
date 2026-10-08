param(
    [Parameter(Mandatory=$true)][string]$DatabasePath,
    [Parameter(Mandatory=$true)][string]$BackupDirectory
)
$ErrorActionPreference = 'Stop'
$database = [IO.Path]::GetFullPath($DatabasePath)
$backupRoot = [IO.Path]::GetFullPath($BackupDirectory)
New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
$backupPath = Join-Path $backupRoot ('users-before-auth-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-ffff') + '.accdb')
$engine = New-Object -ComObject DAO.DBEngine.120
# Run with the website stopped and Access closed. Deny writers while copying the backup.
$source = [IO.File]::Open($database, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    $backup = [IO.File]::Open($backupPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $source.CopyTo($backup); $backup.Flush($true) } finally { $backup.Dispose() }
} finally { $source.Dispose() }
# Exclusive Access connection prevents concurrent database edits during migration.
$db = $engine.OpenDatabase($database, $true, $false)
try {
    $table = $db.TableDefs.Item('Users')
    foreach ($name in @('UserPassword','UserAuthType')) {
        if (@($table.Fields | ForEach-Object Name) -notcontains $name) {
            $size = if ($name -eq 'UserPassword') { 255 } else { 20 }
            $table.Fields.Append($table.CreateField($name, 10, $size))
        }
    }
    $invalid = $db.OpenRecordset("SELECT Count(*) AS N FROM Users WHERE UserAuthType Is Not Null AND Trim(UserAuthType) <> '' AND LCase(Trim(UserAuthType)) Not In ('local','pop3')")
    try { if ($invalid.Fields.Item('N').Value -ne 0) { throw 'Unknown authentication types exist; no existing authentication values will be overwritten.' } } finally { $invalid.Close() }
    $passwords = $db.OpenRecordset("SELECT Id, UserPassword FROM Users WHERE UserPassword Is Not Null AND UserPassword <> ''")
    try {
        while (-not $passwords.EOF) {
            $value = [string]$passwords.Fields.Item('UserPassword').Value
            $identity = $false
            try {
                $decoded = [Convert]::FromBase64String($value)
                $identity = $decoded.Length -gt 1 -and $decoded[0] -eq 1
            } catch { $identity = $false }
            if (-not $identity) {
                throw "UserPassword for Id $($passwords.Fields.Item('Id').Value) is not ASP.NET Core PasswordHasher data."
            }
            $passwords.MoveNext()
        }
    } finally { $passwords.Close() }
    $missing = $db.OpenRecordset("SELECT Count(*) AS N FROM Users WHERE UserPassword Is Null OR UserPassword = ''")
    try { if ($missing.Fields.Item('N').Value -ne 0) { throw 'Accounts without UserPassword require explicit application provisioning before PasswordHasher migration.' } } finally { $missing.Close() }
    $workspace = $engine.Workspaces.Item(0)
    $workspace.BeginTrans()
    try {
        $db.Execute("UPDATE Users SET UserAuthType = 'pop3' WHERE UserAuthType Is Null OR Trim(UserAuthType) = ''", 128)
        $db.Execute("UPDATE Users SET UserAuthType = LCase(Trim(UserAuthType))", 128)
        $workspace.CommitTrans()
    } catch { $workspace.Rollback(); throw }
    $auth = $table.Fields.Item('UserAuthType')
    $auth.Required = $true
    $auth.AllowZeroLength = $false
    $auth.DefaultValue = '"pop3"'
    $auth.ValidationRule = 'In ("local","pop3")'
    $auth.ValidationText = 'UserAuthType must be local or pop3.'
    $passwordField = $table.Fields.Item('UserPassword')
    $passwordField.Required = $true
    $passwordField.AllowZeroLength = $false
    $passwordField.DefaultValue = ''
    $passwordField.ValidationRule = 'Len([UserPassword]) Between 80 And 255 And [UserPassword] Not Like "*[!A-Za-z0-9+/=]*"'
    $passwordField.ValidationText = 'UserPassword must contain ASP.NET Core PasswordHasher data.'
    [pscustomobject]@{ Database=$database; Backup=$backupPath; Status='PasswordHasher-only schema enabled' }
} finally { $db.Close() }
