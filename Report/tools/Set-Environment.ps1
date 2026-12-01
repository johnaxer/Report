#Requires -Version 5.1
#Requires -RunAsAdministrator
# 1. script：僅供檢查與流程控制
$AppPoolName = '請填入既有專用集區名稱'
$WebsitePhysicalPath = '請填入 IIS 應用程式實體根目錄'
$ConfigureGoogle = '請填入 true 或 false，是否設定 Google'
$SetPassphrase = '請填入 true 或 false，是否設定通關密語'

# 2. appsettings.json：非機密固定部署參數
$PublicBaseUrl = '請填入完整 HTTPS 網址，可含任意子路徑'
$GoogleDomain = '請填入 Google Workspace 網域'
$GoogleGroup = '請填入授權群組完整 Email'
$GoogleClientId = '請填入 Google OAuth Web application Client ID'
$ServiceAccountCredentialsPath = '請填入網站之外的服務帳戶 JSON 完整路徑'
$DelegatedAdminEmail = '請填入具群組唯讀權限的委派帳號 Email'

# 3. SystemSettings.json：只更新指定欄位，其他既有設定保留
$DocumentRoot = '請填入文件根目錄完整路徑'
$UploadTemporaryDirectory = '請填入同磁碟區或同 share 的上傳暫存完整路徑'
$Passphrase = '請填入通關密語；SetPassphrase 為 false 時可保留此說明'

# 4. environment：指定集區機密
$GoogleClientSecret = '請填入 OAuth Web Client 對應的 Client Secret'

# 自動產生／處理的參數：
# CallbackPath=/signin-google；RedirectUri=完整 PublicBaseUrl（保留子路徑）+/signin-google。
# ASPNETCORE_ENVIRONMENT 與 DOTNET_ENVIRONMENT=Production。
# 首次快照參考 appsettings.json 建立；更新 Revision；根目錄改變才更新 DocumentRootVersion。
# 移除已遷移至 JSON 的舊集區變數，其他變數保留。
# JSON 分別詢問是否更新，預設保留；先暫存、再 .bak、失敗還原。
# 自動建立網站下 .keys，僅授予指定集區該目錄的可繼承修改權限；不刪除既有金鑰。
# 不建立集區、不修改應用程式、不停止/啟動網站；執行前必須停止集區。
# 填有正式秘密的腳本不可放在網站或提交 Git，請用單引號字串填值。


function New-DeploymentSystemSettings($Report) {
    # Build a snapshot object; never interpolate user values into JSON strings.
    $seed = $Report | ConvertTo-Json -Depth 100 | ConvertFrom-Json
    $settings = [pscustomobject][ordered]@{
        Revision = ''
        DocumentRoot = ''
        DocumentRootVersion = 'initial'
        Branding = [pscustomobject]@{ WebsiteName='校內文件服務'; EnglishAbbreviation='Report' }
        LoginSecurity = [pscustomobject]@{ Passphrase='' }
        DisplayTime = [pscustomobject]@{ TimeZone='Asia/Taipei'; Format='yyyy/MM/dd HH:mm' }
        Pop3 = [pscustomobject]@{ Server=''; Port=995; CommunicationMode='POP3S'; ConnectTimeoutSeconds=10; ReadTimeoutSeconds=10 }
        GoogleAuth = [pscustomobject]@{ Enabled=$false }
        StudentAuth = [pscustomobject]@{ Enabled=$false; ClassNameField='DB_Classname'; DefaultPasswordHint='' }
        Upload = [pscustomobject]@{ MaxFileSizeMb=50; TemporaryDirectory='' }
    }
    foreach ($block in @('Branding','LoginSecurity','DisplayTime','Pop3')) {
        if ($null -ne $seed.PSObject.Properties[$block]) {
            if ($null -eq $seed.$block -or $seed.$block -isnot [pscustomobject]) { throw "appsettings.json 區段格式無效：$block" }
            Set-JsonProperty $settings $block $seed.$block
        }
    }
    foreach ($field in @('DocumentRoot','DocumentRootVersion')) {
        if ($null -ne $seed.PSObject.Properties[$field]) { Set-JsonProperty $settings $field $seed.$field }
    }
    foreach ($block in @('GoogleAuth','StudentAuth','Upload')) {
        if ($null -eq $seed.PSObject.Properties[$block]) { continue }
        if ($null -eq $seed.$block -or $seed.$block -isnot [pscustomobject]) { throw "appsettings.json 區段格式無效：$block" }
        $fields = switch ($block) {
            'GoogleAuth' { @('Enabled') }
            'StudentAuth' { @('Enabled','ClassNameField','DefaultPasswordHint') }
            'Upload' { @('MaxFileSizeMb','TemporaryDirectory') }
        }
        foreach ($field in $fields) {
            if ($null -ne $seed.$block.PSObject.Properties[$field]) {
                Set-JsonProperty $settings.$block $field $seed.$block.$field
            }
        }
    }
    return $settings
}

# Implementation functions; tests load these definitions through the PowerShell AST.
Set-StrictMode -Version Latest

function Read-DeploymentJson([string]$Path) {
    try {
        $value = [IO.File]::ReadAllText($Path) | ConvertFrom-Json
        if ($null -eq $value -or $value -isnot [pscustomobject]) { throw 'not an object' }
        return $value
    } catch { throw "JSON 檔案無法讀取或格式無效：$Path" }
}
function Set-JsonProperty($Object, [string]$Name, $Value) {
    if ($null -eq $Object -or $Object -isnot [pscustomobject]) { throw "JSON 缺少物件：$Name" }
    $Object | Add-Member -NotePropertyName $Name -NotePropertyValue $Value -Force
}
function Get-JsonObject($Object, [string]$Name) {
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) {
        $child = [pscustomobject]@{}
        Set-JsonProperty $Object $Name $child
        return $child
    }
    if ($null -eq $property.Value -or $property.Value -isnot [pscustomobject]) { throw "JSON 物件格式無效：$Name" }
    return $property.Value
}
function Test-DeploymentInside([string]$Path, [string]$Parent) {
    return $Path.Equals($Parent, [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith($Parent.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
}
function Get-DeploymentPath([string]$Value) {
    if ($Value -notmatch '^(?:[A-Za-z]:\\|\\\\[^\\]+\\[^\\]+)') { throw '資料夾與金鑰必須使用完整磁碟或 UNC 路徑。' }
    return [IO.Path]::GetFullPath($Value).TrimEnd('\')
}
function Get-PublicDeploymentUrl([string]$Value) {
    $uri = $null
    if (-not [Uri]::TryCreate($Value, [UriKind]::Absolute, [ref]$uri) -or
        $uri.Scheme -ne 'https' -or $uri.UserInfo -or $uri.Query -or $uri.Fragment -or
        $Value -match '[?#]' -or $uri.AbsolutePath -match '(?i)%2f|%5c' -or $Value.Contains('\')) {
        throw 'PublicBaseUrl 必須為 HTTPS 網址，可含子路徑，但不可含帳密、query 或 fragment。'
    }
    return $uri.AbsoluteUri.TrimEnd('/')
}
function Confirm-Deployment([string]$Message) {
    return (Read-Host "$Message 輸入 Y 確認，其他輸入取消或略過") -match '^[Yy]$'
}
function Test-SameDeploymentEnvironment($Left, $Right) {
    if ($Left.Count -ne $Right.Count) { return $false }
    foreach ($name in $Left.Keys) {
        if (-not $Right.Contains($name) -or [string]$Left[$name] -cne [string]$Right[$name]) { return $false }
    }
    return $true
}
function Assert-DeploymentVariables([hashtable]$Config) {
    $required = @('AppPoolName','WebsitePhysicalPath','PublicBaseUrl','DocumentRoot',
        'UploadTemporaryDirectory','ConfigureGoogle','SetPassphrase')
    foreach ($switch in @('ConfigureGoogle','SetPassphrase')) {
        if ($Config[$switch] -eq 'true') {
            if ($switch -eq 'ConfigureGoogle') {
                $required += @('GoogleDomain','GoogleGroup','GoogleClientId','ServiceAccountCredentialsPath',
                    'DelegatedAdminEmail','GoogleClientSecret')
            } else { $required += 'Passphrase' }
        }
    }
    $missing = @($required | Where-Object {
        [string]::IsNullOrWhiteSpace([string]$Config[$_]) -or ([string]$Config[$_]).TrimStart().StartsWith('請填入')
    })
    if ($missing.Count) { throw ('尚未設定的變數：' + ($missing -join ', ')) }
    foreach ($switch in @('ConfigureGoogle','SetPassphrase')) {
        if ($Config[$switch] -notin @('true','false')) { throw "$switch 必須填入 true 或 false。" }
    }
}
function Assert-StorageConfiguration([string]$Root, [string]$Temp, [string]$Web) {
    $rootPath = Get-DeploymentPath $Root
    $tempPath = Get-DeploymentPath $Temp
    if ([IO.Path]::GetPathRoot($rootPath) -ne [IO.Path]::GetPathRoot($tempPath) -or
        (Test-DeploymentInside $rootPath $tempPath) -or (Test-DeploymentInside $tempPath $rootPath)) {
        throw '文件與暫存資料夾必須同磁碟區或同 share，且不可互相包含。'
    }
    foreach ($path in @($rootPath,$tempPath)) {
        if ((Test-DeploymentInside $path $Web) -or (Test-DeploymentInside $Web $path)) {
            throw '網站不得與文件或暫存資料夾互相包含。'
        }
    }
}
function New-DeploymentKeyDirectoryPlan([string]$Web, [string]$Identity) {
    $path=Join-Path (Get-DeploymentPath $Web) '.keys'
    $exists=Test-Path -LiteralPath $path
    if ($exists) {
        $item=Get-Item -LiteralPath $path -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw '.keys 必須是實體資料夾，不可為檔案或連結。'
        }
    }
    $sid = if ($Identity -match '^S-1-') { New-Object Security.Principal.SecurityIdentifier($Identity) }
        else { (New-Object Security.Principal.NTAccount($Identity)).Translate([Security.Principal.SecurityIdentifier]) }
    return [pscustomobject]@{
        Path=$path; Sid=$sid; Existed=$exists; Started=$false
        OriginalAcl=$(if ($exists) { Get-Acl -LiteralPath $path })
    }
}
function Set-DeploymentKeyDirectory($Plan) {
    $Plan.Started=$true
    [IO.Directory]::CreateDirectory($Plan.Path) | Out-Null
    $acl=Get-Acl -LiteralPath $Plan.Path
    $rule=New-Object Security.AccessControl.FileSystemAccessRule($Plan.Sid,
        [Security.AccessControl.FileSystemRights]::Modify,
        ([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit),
        [Security.AccessControl.PropagationFlags]::None,[Security.AccessControl.AccessControlType]::Allow)
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $Plan.Path -AclObject $acl
}
function Restore-DeploymentKeyDirectory($Plan) {
    if (-not $Plan.Started) { return }
    if ($Plan.Existed) { Set-Acl -LiteralPath $Plan.Path -AclObject $Plan.OriginalAcl }
    elseif (Test-Path -LiteralPath $Plan.Path) {
        # Delete only our newly created empty directory, never recursively delete keys.
        [IO.Directory]::Delete($Plan.Path,$false)
    }
}
function Set-DeploymentIisEnvironmentEntry($Entry, [string]$Name, [string]$Value) {
    # Explicit strings avoid passing PowerShell-wrapped objects to the IIS COM layer.
    $Entry.SetAttributeValue('name', [string]$Name)
    $Entry.SetAttributeValue('value', [string]$Value)
}
function Get-DeploymentFailureDiagnostics([Exception]$Failure) {
    # Report only types, error codes and our own operation labels, never messages/values.
    $details=New-Object 'System.Collections.Generic.List[string]'
    while ($null -ne $Failure) {
        $code='0x'+$Failure.HResult.ToString('X8')
        $details.Add($Failure.GetType().FullName+' ('+$code+')')
        if ($Failure.Data.Contains('DeploymentIisOperation')) {
            $operation=[string]$Failure.Data['DeploymentIisOperation']
            if ($operation -in @('開啟 IIS 管理連線','檢查集區狀態','取得集區變數','核對既有變數','清除集區變數','建立集區變數','提交 IIS 設定')) {
                $details.Add('IIS 步驟：'+$operation)
            }
        }
        switch ($code) {
            '0x80070005' { $details.Add('拒絕存取：檢查提升權限與 IIS 設定檔／共用設定 ACL。') }
            '0x80070020' { $details.Add('檔案占用：檢查是否有其他程序正在寫入 IIS 設定。') }
            '0x80070021' { $details.Add('設定或資源鎖定：檢查 IIS 設定鎖定狀態。') }
            '0x8007000D' { $details.Add('設定資料無效：檢查 IIS schema 與組態格式。') }
            '0x800700B7' { $details.Add('重複項目：檢查集區變數與設定繼承。') }
        }
        $Failure=$Failure.InnerException
    }
    return '診斷：'+($details -join ' → ')
}
function New-DeploymentIisAdapter {
    $assembly = Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll'
    if (-not (Test-Path -LiteralPath $assembly)) { throw '需要 IIS Management Tools。' }
    Add-Type -Path $assembly
    $adapter = [pscustomobject]@{}
    $adapter | Add-Member ScriptMethod Read {
        param($poolName)
        $manager = New-Object Microsoft.Web.Administration.ServerManager
        try {
            $pool = $manager.ApplicationPools[$poolName]
            if ($null -eq $pool) { throw '指定集區不存在。' }
            $apps = @(
                foreach ($site in $manager.Sites) {
                    foreach ($app in $site.Applications) {
                        if ($app.ApplicationPoolName -eq $poolName) { $app }
                    }
                }
            )
            if ($apps.Count -ne 1) { throw '集區必須只指派給一個應用程式。' }
            $environment = [ordered]@{}
            foreach ($entry in $pool.GetCollection('environmentVariables')) {
                $environment[[string]$entry['name']] = [string]$entry['value']
            }
            return [pscustomobject]@{
                State = [string]$pool.State
                PhysicalPath = [Environment]::ExpandEnvironmentVariables($apps[0].VirtualDirectories['/'].PhysicalPath)
                ApplicationPath = [string]$apps[0].Path
                Environment = $environment
            }
        } finally { $manager.Dispose() }
    }
    $adapter | Add-Member ScriptMethod Write {
        param($poolName, $environment, $expected)
        $manager=$null
        $operation='開啟 IIS 管理連線'
        try {
            $manager = New-Object Microsoft.Web.Administration.ServerManager
            $operation='檢查集區狀態'
            $pool = $manager.ApplicationPools[$poolName]
            if ($null -eq $pool -or [string]$pool.State -ne 'Stopped') { throw '寫入時集區必須存在且停止。' }
            $operation='取得集區變數'
            $collection = $pool.GetCollection('environmentVariables')
            if ($null -ne $expected) {
                $operation='核對既有變數'
                $current=[ordered]@{}
                foreach ($entry in $collection) { $current[[string]$entry['name']]=[string]$entry['value'] }
                if (-not (Test-SameDeploymentEnvironment $current $expected)) {
                    $failure=New-Object InvalidOperationException('集區變數在檢查後已變更。')
                    $failure.Data['DeploymentWriteNotStarted']=$true
                    throw $failure
                }
            }
            $operation='清除集區變數'
            $collection.Clear()
            $operation='建立集區變數'
            foreach ($name in $environment.Keys) {
                $entry = $collection.CreateElement('add')
                Set-DeploymentIisEnvironmentEntry $entry ([string]$name) ([string]$environment[$name])
                $collection.Add($entry)
            }
            $operation='提交 IIS 設定'
            $manager.CommitChanges()
        } catch {
            $_.Exception.Data['DeploymentIisOperation']=$operation
            throw
        } finally { if ($null -ne $manager) { $manager.Dispose() } }
    }
    return $adapter
}

function Invoke-DeploymentConfiguration {
    param([hashtable]$Config, [string]$ScriptDirectory, $Adapter,
        [scriptblock]$Confirm = { param($message) Confirm-Deployment $message },
        [string]$KeyDirectoryIdentity)
    $ErrorActionPreference = 'Stop'
    $stage = '檢查設定變數'
    $plans = New-Object 'System.Collections.Generic.List[object]'
    $environmentAttempted = $false
    $committed = $false
    $baseline = $null
    $keysPlan = $null
    try {
        Write-Host '必須先填妥腳本開頭的變數才能執行。'
        if (-not (& $Confirm '是否繼續設定？')) { Write-Host '已取消，未修改設定。'; return }
        Write-Host "$stage……"
        Assert-DeploymentVariables $Config
        $web = Get-DeploymentPath $Config.WebsitePhysicalPath
        $publicUrl = Get-PublicDeploymentUrl $Config.PublicBaseUrl
        Assert-StorageConfiguration $Config.DocumentRoot $Config.UploadTemporaryDirectory $web
        if (Test-DeploymentInside (Get-DeploymentPath $ScriptDirectory) $web) {
            throw '部署腳本必須放在網站目錄之外。'
        }
        $appPath = Join-Path $web 'appsettings.json'
        $systemPath = Join-Path $web 'App_Data\SystemSettings.json'
        $productionPath = Join-Path $web 'appsettings.Production.json'
        if (Test-Path -LiteralPath $productionPath) {
            $production = Read-DeploymentJson $productionPath
            if ($null -ne $production.PSObject.Properties['Report']) {
                throw 'appsettings.Production.json 含 Report 覆蓋設定；請先統一到 appsettings.json，腳本不修改此檔。'
            }
        }
        $stage = '檢查 JSON 檔案與覆蓋選擇'
        Write-Host "$stage……"
        if (-not (Test-Path -LiteralPath $appPath -PathType Leaf)) {
            throw '部署目錄缺少 appsettings.json，請先完整複製網站發布檔案。'
        }
        $writeApp = [bool](& $Confirm "已存在 $appPath，是否更新指定欄位？")
        $writeSystem = -not (Test-Path -LiteralPath $systemPath)
        if (-not $writeSystem) { $writeSystem = [bool](& $Confirm "已存在 $systemPath，是否更新指定欄位？") }
        $originalHashes=@{}
        foreach ($path in @($appPath,$systemPath)) {
            $originalHashes[$path]=if (Test-Path -LiteralPath $path) { (Get-FileHash -LiteralPath $path).Hash } else { '' }
        }
        $app = Read-DeploymentJson $appPath
        $settings = if (Test-Path -LiteralPath $systemPath) { Read-DeploymentJson $systemPath } else {
            New-DeploymentSystemSettings (Get-JsonObject $app 'Report')
        }
        $report = Get-JsonObject $app 'Report'
        $google = Get-JsonObject $report 'GoogleAuth'
        if ($writeApp) {
            Set-JsonProperty $report 'PublicBaseUrl' $publicUrl
            if ($Config.ConfigureGoogle -eq 'true') {
                foreach ($field in @('Domain','Group','ClientId','ServiceAccountCredentialsPath','DelegatedAdminEmail')) {
                    $variable = if ($field -in @('Domain','Group','ClientId')) { 'Google' + $field } else { $field }
                    Set-JsonProperty $google $field $Config[$variable]
                }
                Set-JsonProperty $google 'CallbackPath' '/signin-google'
                Set-JsonProperty $google 'RedirectUri' ($publicUrl + '/signin-google')
            }
            Set-JsonProperty $google 'ClientSecret' ''
        }
        if ($writeSystem) {
            $oldRoot = [string]$settings.DocumentRoot
            $newRoot = Get-DeploymentPath $Config.DocumentRoot
            if ([string]::IsNullOrWhiteSpace($oldRoot) -or (Get-DeploymentPath $oldRoot) -ne $newRoot) {
                Set-JsonProperty $settings 'DocumentRootVersion' ([guid]::NewGuid().ToString('N'))
            }
            Set-JsonProperty $settings 'DocumentRoot' $newRoot
            Set-JsonProperty (Get-JsonObject $settings 'Upload') 'TemporaryDirectory' (Get-DeploymentPath $Config.UploadTemporaryDirectory)
            if ($Config.SetPassphrase -eq 'true') {
                Set-JsonProperty (Get-JsonObject $settings 'LoginSecurity') 'Passphrase' $Config.Passphrase
            }
            if ([string]::IsNullOrWhiteSpace([string]$settings.LoginSecurity.Passphrase)) {
                throw '建立或更新的 SystemSettings.json 必須有通關密語；新檔請將 SetPassphrase 設為 true 並填值。'
            }
            Set-JsonProperty $settings 'Revision' ([guid]::NewGuid().ToString('N'))
        }
        $stage = '檢查有效設定與 IIS'
        Write-Host "$stage……"
        $effectiveUrl = Get-PublicDeploymentUrl ([string]$report.PublicBaseUrl)
        Assert-StorageConfiguration $settings.DocumentRoot $settings.Upload.TemporaryDirectory $web
        if ([string]::IsNullOrWhiteSpace([string]$settings.DocumentRootVersion)) { throw '設定快照缺少根目錄版本。' }
        foreach ($field in @('Branding','LoginSecurity','DisplayTime','Pop3','GoogleAuth','StudentAuth','Upload','Revision')) {
            if ($null -eq $settings.PSObject.Properties[$field]) { throw "設定快照缺少必要欄位：$field" }
        }
        if ($settings.Upload.MaxFileSizeMb -lt 1 -or $settings.Upload.MaxFileSizeMb -gt 99 -or
            $settings.Pop3.Port -lt 1 -or $settings.Pop3.Port -gt 65535 -or
            $settings.Pop3.CommunicationMode -notin @('POP3S','STLS','None')) { throw '快照的上傳或 POP3 設定無效。' }
        $deploymentFields=@($settings.GoogleAuth.PSObject.Properties | Where-Object { $_.Name -ne 'Enabled' })
        if ($deploymentFields.Count) { throw 'SystemSettings.json 的 GoogleAuth 僅能包含 Enabled；部署參數須放在 appsettings.json 或集區。' }
        if (-not [string]::IsNullOrWhiteSpace([string]$google.ClientSecret)) {
            throw 'appsettings.json 含 ClientSecret；請選擇更新 appsettings.json，讓機密只存於集區。'
        }
        if ($Config.ConfigureGoogle -eq 'true') {
            $domain = ([string]$google.Domain).Trim().ToLowerInvariant()
            if ($domain.Contains('@') -or [Uri]::CheckHostName($domain) -ne [UriHostNameType]::Dns) { throw '有效 Google 網域無效。' }
            foreach ($email in @([string]$google.Group,[string]$google.DelegatedAdminEmail)) {
                if ($email -notmatch '^[^\s@]+@[^\s@]+$' -or
                    -not $email.EndsWith('@' + $domain, [StringComparison]::OrdinalIgnoreCase)) { throw '有效 Google 群組或委派帳號網域無效。' }
            }
            if ([string]::IsNullOrWhiteSpace([string]$google.ClientId) -or
                $google.CallbackPath -ne '/signin-google' -or
                $google.RedirectUri -cne ($effectiveUrl + '/signin-google')) { throw '有效 Google Client ID 或回呼網址無效。' }
            $keyPath = Get-DeploymentPath $google.ServiceAccountCredentialsPath
            if (-not (Test-Path -LiteralPath $keyPath -PathType Leaf)) { throw '有效設定的服務帳戶 JSON 不存在。' }
            foreach ($parent in @($web,$settings.DocumentRoot,$settings.Upload.TemporaryDirectory,$ScriptDirectory)) {
                if (Test-DeploymentInside $keyPath (Get-DeploymentPath $parent)) { throw '私鑰檔不可位於網站、文件、暫存或部署範本目錄。' }
            }
        }
        if ($null -eq $Adapter) { $Adapter = New-DeploymentIisAdapter }
        try { $baseline = $Adapter.Read($Config.AppPoolName) }
        catch { throw '無法讀取 IIS 集區或應用程式設定，請確認專用集區與 IIS 組態。' }
        if ($baseline.State -ne 'Stopped') { throw '請先由維運人員停止指定集區，腳本不會停止或啟動網站。' }
        if ((Get-DeploymentPath $baseline.PhysicalPath) -ne $web) { throw 'IIS 實際實體路徑不符。' }
        $urlPath = [Uri]::UnescapeDataString(([uri]$effectiveUrl).AbsolutePath).TrimEnd('/')
        if ($urlPath -ine ([string]$baseline.ApplicationPath).TrimEnd('/')) { throw '有效 PublicBaseUrl 子路徑與 IIS 應用程式路徑不符。' }
        $desired = [ordered]@{}
        foreach ($name in $baseline.Environment.Keys) { $desired[$name] = $baseline.Environment[$name] }
        # Remove obsolete bootstrap environment values only after verifying effective JSON.
        foreach ($name in @('Report__PublicBaseUrl','Report__DocumentRoot','Report__Upload__TemporaryDirectory','Report__LoginSecurity__Passphrase')) {
            $desired.Remove($name)
        }
        if ($Config.ConfigureGoogle -eq 'true') {
            foreach ($field in @('Domain','Group','ClientId','CallbackPath','RedirectUri','ServiceAccountCredentialsPath','DelegatedAdminEmail')) {
                $desired.Remove('Report__GoogleAuth__' + $field)
            }
            $desired['Report__GoogleAuth__ClientSecret'] = $Config.GoogleClientSecret
        }
        $desired['ASPNETCORE_ENVIRONMENT'] = 'Production'
        $desired['DOTNET_ENVIRONMENT'] = 'Production'
        foreach ($spec in @(@($appPath,$app,$writeApp),@($systemPath,$settings,$writeSystem))) {
            if (-not $spec[2]) { continue }
            $path = [string]$spec[0]
            if (Test-Path -LiteralPath ($path + '.bak')) { throw "已有備份檔，請先確認及處理：$path.bak" }
            $exists = Test-Path -LiteralPath $path
            $plans.Add([pscustomobject]@{
                Path=$path; Backup=$path+'.bak'; Temp=$path+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
                HadOriginal=$exists; Hash=$originalHashes[$path]
                BackedUp=$false; Installed=$false; Value=$spec[1]
            })
        }
        if ([string]::IsNullOrWhiteSpace($KeyDirectoryIdentity)) { $KeyDirectoryIdentity='IIS AppPool\'+$Config.AppPoolName }
        $stage = '檢查 .keys 目錄與集區身分'
        Write-Host "$stage……"
        $keysPlan=New-DeploymentKeyDirectoryPlan $web $KeyDirectoryIdentity
        $stage = '建立 .keys 並設定集區修改權限'
        Write-Host "$stage……"
        Set-DeploymentKeyDirectory $keysPlan
        $stage = '準備及驗證暫存 JSON'
        Write-Host "$stage……"
        foreach ($plan in $plans) {
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($plan.Path)) | Out-Null
            [IO.File]::WriteAllText($plan.Temp, ($plan.Value | ConvertTo-Json -Depth 100), (New-Object Text.UTF8Encoding($false)))
            $null = Read-DeploymentJson $plan.Temp
            if ($plan.HadOriginal) { Set-Acl -LiteralPath $plan.Temp -AclObject (Get-Acl -LiteralPath $plan.Path) }
        }
        # All validation and staging finish before any original file is renamed.
        foreach ($plan in $plans) {
            $stage = '設定 ' + [IO.Path]::GetFileName($plan.Path)
            Write-Host "$stage……"
            if ($plan.HadOriginal) {
                if ((Get-FileHash -LiteralPath $plan.Path).Hash -ne $plan.Hash) { throw '正式設定在檢查後已變更，停止覆寫。' }
                [IO.File]::Move($plan.Path,$plan.Backup)
                $plan.BackedUp = $true
            }
            [IO.File]::Move($plan.Temp,$plan.Path) # No overwrite; detects newly-created files.
            $plan.Installed = $true
        }
        if (-not $writeApp) { Write-Host '設定 appsettings.json：使用者選擇保留，略過。' }
        if (-not $writeSystem) { Write-Host '設定 SystemSettings.json：使用者選擇保留，略過。' }
        foreach ($path in @($appPath,$systemPath)) {
            if (($path -eq $appPath -and -not $writeApp) -or ($path -eq $systemPath -and -not $writeSystem)) {
                if ((Get-FileHash -LiteralPath $path).Hash -ne $originalHashes[$path]) { throw '選擇保留的 JSON 在檢查後已變更。' }
            }
        }
        $stage = '設定應用程式集區環境變數'
        Write-Host "$stage……"
        $environmentAttempted = $true
        $Adapter.Write($Config.AppPoolName,$desired,$baseline.Environment)
        $committed = $true
        $stage = '清除本次備份'
        Write-Host "$stage……"
        foreach ($plan in $plans) { if ($plan.BackedUp) { [IO.File]::Delete($plan.Backup) } }
        Write-Host '設定成功'
        Write-Host '請由維運人員啟動集區，並依應用程式安裝指南.pdf 驗證網站、登入與上傳下載。'
    } catch {
        $diagnostics=Get-DeploymentFailureDiagnostics $_.Exception
        $failure=$_.Exception
        while ($null -ne $failure) {
            if ($failure.Data.Contains('DeploymentWriteNotStarted')) { $environmentAttempted=$false; break }
            $failure=$failure.InnerException
        }
        # Do not expose low-level exceptions that may contain JSON or secret values.
        $reason = if ($plans.Count -eq 0 -and -not $environmentAttempted) { $_.Exception.Message } else { '寫入或清理失敗。' }
        $restoreFailures = New-Object 'System.Collections.Generic.List[string]'
        if (-not $committed) {
            if ($environmentAttempted) {
                try { $Adapter.Write($Config.AppPoolName,$baseline.Environment) }
                catch { $restoreFailures.Add('IIS 環境變數') }
            }
            for ($i=$plans.Count-1; $i -ge 0; $i--) {
                $plan=$plans[$i]
                try {
                    if ($plan.Installed) { [IO.File]::Delete($plan.Path) }
                    if ($plan.BackedUp) { [IO.File]::Move($plan.Backup,$plan.Path) }
                } catch { $restoreFailures.Add($plan.Path + '（備份保留於 ' + $plan.Backup + '）') }
            }
            if ($null -ne $keysPlan) {
                try { Restore-DeploymentKeyDirectory $keysPlan }
                catch { $restoreFailures.Add('.keys 權限／新目錄；既有金鑰不刪除') }
            }
        }
        $status = if ($committed) { '設定已寫入，但備份清理未完成；不回復設定，請確認剩餘 .bak。' }
            elseif ($restoreFailures.Count) { '還原未完成：' + ($restoreFailures -join ', ') }
            else { '本次已修改的設定已還原；未修改項目保持原樣。' }
        throw "設定失敗，階段：$stage。$reason $status $diagnostics"
    } finally {
        foreach ($plan in $plans) {
            if (Test-Path -LiteralPath $plan.Temp) {
                try { Remove-Item -LiteralPath $plan.Temp -Force }
                catch { Write-Warning ('暫存檔清理失敗，請維運確認：' + $plan.Temp) }
            }
        }
    }
}

$ErrorActionPreference = 'Stop'
try {
    $configuration = @{}
    foreach ($name in @('AppPoolName','WebsitePhysicalPath','ConfigureGoogle','SetPassphrase',
        'PublicBaseUrl','GoogleDomain','GoogleGroup','GoogleClientId','ServiceAccountCredentialsPath',
        'DelegatedAdminEmail','DocumentRoot','UploadTemporaryDirectory','Passphrase','GoogleClientSecret')) {
        $configuration[$name] = Get-Variable -Name $name -ValueOnly
    }
    Invoke-DeploymentConfiguration -Config $configuration -ScriptDirectory $PSScriptRoot
} catch {
    Write-Error $_.Exception.Message -ErrorAction Continue
    exit 1
} finally { $GoogleClientSecret=$null; $Passphrase=$null }
