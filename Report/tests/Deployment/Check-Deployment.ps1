#Requires -Version 5.1
$ErrorActionPreference='Stop'
$scriptDirectory=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\tools'))
$tokens=$null; $errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Join-Path $scriptDirectory 'Set-Environment.ps1'),[ref]$tokens,[ref]$errors)
if($errors.Count) { throw 'Deployment script syntax failed.' }
# Load the exact production function definitions, without invoking its admin entry.
foreach($definition in $ast.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.FunctionDefinitionAst] }) {
    Invoke-Expression $definition.Extent.Text
}
$sourceApp=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\src\appsettings.json'))
$base=Join-Path $env:TEMP ('ReportDeploymentChecks-'+[guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($base) | Out-Null
$checks=0
function Check($ok,$label) { if (-not $ok) { throw "FAIL: $label" }; $script:checks++; Write-Host "PASS: $label" }
function New-Fixture {
    $dir=Join-Path $base ([guid]::NewGuid().ToString('N'))
    $web=Join-Path $dir 'website'
    [IO.Directory]::CreateDirectory($web) | Out-Null
    $app=Read-DeploymentJson $sourceApp
    $app.Report.GoogleAuth.ClientSecret=''
    $app.Report.LoginSecurity.Passphrase=''
    $app.Report.Branding.WebsiteName='FixtureBrand'
    $app.Report.Pop3.Server='mail.fixture.example'
    $app.Report.Upload.MaxFileSizeMb=23
    $appPath=Join-Path $web 'appsettings.json'
    [IO.File]::WriteAllText($appPath,($app | ConvertTo-Json -Depth 100))
    $config=@{
        AppPoolName='ArbitraryPool'; WebsitePhysicalPath=$web; PublicBaseUrl='https://example.edu.tw/Documents/'
        DocumentRoot=(Join-Path $dir 'content'); UploadTemporaryDirectory=(Join-Path $dir 'upload')
        ConfigureGoogle='false'; SetPassphrase='true'; Passphrase='TEST-PASSPHRASE'
        GoogleDomain='school.edu.tw'; GoogleGroup='allowed@school.edu.tw'; GoogleClientId='test-web-client'
        ServiceAccountCredentialsPath=(Join-Path $dir 'credential.json'); DelegatedAdminEmail='reader@school.edu.tw'
        GoogleClientSecret='TEST-CLIENT-SECRET'
    }
    $adapter=[pscustomobject]@{
        State='Stopped'; PhysicalPath=$web; ApplicationPath='/Documents'
        Environment=[ordered]@{ OTHER='keep'; Report__PublicBaseUrl='old'; Report__DocumentRoot='old' }
        Writes=0; FailWrites=0
    }
    $adapter | Add-Member ScriptMethod Read {
        param($name)
        $copy=[ordered]@{}
        foreach($key in $this.Environment.Keys) { $copy[$key]=$this.Environment[$key] }
        return [pscustomobject]@{ State=$this.State; PhysicalPath=$this.PhysicalPath; ApplicationPath=$this.ApplicationPath; Environment=$copy }
    }
    $adapter | Add-Member ScriptMethod Write {
        param($name,$values)
        $this.Writes++
        if ($null -ne $this.PSObject.Properties['RaceMode'] -and $this.RaceMode) {
            $this.Environment['OTHER']='external-change'
            $failure=New-Object InvalidOperationException('concurrent change')
            $failure.Data['DeploymentWriteNotStarted']=$true
            throw $failure
        }
        $copy=[ordered]@{}
        foreach($key in $values.Keys) { $copy[$key]=$values[$key] }
        $this.Environment=$copy
        if ($this.FailWrites -gt 0) { $this.FailWrites--; throw 'TEST-CLIENT-SECRET low level commit failure' }
    }
    return [pscustomobject]@{ Dir=$dir; Config=$config; Adapter=$adapter; App=$appPath; AppHash=(Get-FileHash $appPath).Hash; System=(Join-Path $web 'App_Data\SystemSettings.json') }
}
function Run($f,$confirm={param($message) $true}) {
    Invoke-DeploymentConfiguration -Config $f.Config -ScriptDirectory $scriptDirectory -Adapter $f.Adapter -Confirm $confirm -KeyDirectoryIdentity ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
}
function Expect-Failure($f,$label) {
    $failed=$false
    try { Run $f } catch { $failed=$true; Check (-not $_.Exception.Message.Contains('TEST-CLIENT-SECRET')) "$label hides secrets" }
    Check $failed $label
}
try {
    $f=New-Fixture
    Run $f {param($message) $false}
    Check ((Get-FileHash $f.App).Hash -eq $f.AppHash -and $f.Adapter.Writes -eq 0) 'cancel without changes'
    $f=New-Fixture
    $f.Config.PublicBaseUrl='請填入網址'; $f.Config.DocumentRoot=''
    try { Run $f; throw 'missing validation' } catch {
        Check ($_.Exception.Message -match 'PublicBaseUrl' -and $_.Exception.Message -match 'DocumentRoot') 'lists all missing variables'
    }
    $f=New-Fixture
    Run $f
    $app=Read-DeploymentJson $f.App; $settings=Read-DeploymentJson $f.System
    Check ($app.Report.PublicBaseUrl -ceq 'https://example.edu.tw/Documents') 'arbitrary subpath preserved and trailing slash removed'
    Check ($settings.LoginSecurity.Passphrase -eq 'TEST-PASSPHRASE') 'new snapshot passphrase'
    Check ($settings.StudentAuth.ClassNameField -eq 'DB_Classname') 'new snapshot defaults to full class name'
    $shortNameSeed=Read-DeploymentJson $f.App
    $shortNameSeed.Report.StudentAuth.ClassNameField='DB_Classname_S'
    Check ((New-DeploymentSystemSettings $shortNameSeed.Report).StudentAuth.ClassNameField -eq 'DB_Classname_S') 'new snapshot inherits short class name selection'
    Check ($settings.Branding.WebsiteName -eq 'FixtureBrand' -and $settings.Pop3.Server -eq 'mail.fixture.example' -and $settings.Upload.MaxFileSizeMb -eq 23) 'new snapshot inherits deployment app settings'
    Check (($settings.GoogleAuth.PSObject.Properties.Name -join ',') -eq 'Enabled' -and $settings.StudentAuth.PSObject.Properties.Name -notcontains 'DatabasePath') 'snapshot excludes Google deployment fields and student database path'
    Check ($app.Report.LoginSecurity.Passphrase -eq '') 'snapshot password does not mutate appsettings'
    Check (-not $f.Adapter.Environment.Contains('Report__PublicBaseUrl') -and $f.Adapter.Environment.OTHER -eq 'keep') 'legacy env removed and unrelated env preserved'
    Check ($f.Adapter.Environment.DOTNET_ENVIRONMENT -eq 'Production') 'production environment'
    Set-JsonProperty $settings 'CustomField' 'preserved'
    $version=$settings.DocumentRootVersion
    [IO.File]::WriteAllText($f.System,($settings | ConvertTo-Json -Depth 100))
    $f.Config.SetPassphrase='false'
    Run $f
    $updated=Read-DeploymentJson $f.System
    Check ($updated.CustomField -eq 'preserved' -and $updated.DocumentRootVersion -eq $version) 'preserves other settings, passphrase and unchanged-root version'
    $f.Config.DocumentRoot=Join-Path $f.Dir 'other-content'
    Run $f
    Check ((Read-DeploymentJson $f.System).DocumentRootVersion -ne $version) 'root change rotates version'
    $beforeApp=(Get-FileHash $f.App).Hash; $beforeSystem=(Get-FileHash $f.System).Hash
    $f.Config.PublicBaseUrl='https://different.example.edu.tw/not-used'
    $script:confirmNumber=0
    Run $f {param($message) $script:confirmNumber++; $script:confirmNumber -eq 1}
    Check ((Get-FileHash $f.App).Hash -eq $beforeApp -and (Get-FileHash $f.System).Hash -eq $beforeSystem) 'keep JSON unchanged and use actual effective URL'
    $f=New-Fixture; $f.Adapter.State='Started'
    Expect-Failure $f 'running pool rejected before writes'
    Check ((Get-FileHash $f.App).Hash -eq $f.AppHash -and -not (Test-Path $f.System)) 'running pool leaves JSON unchanged'
    $f=New-Fixture; $f.Adapter.ApplicationPath='/Other'
    Expect-Failure $f 'IIS path mismatch rejected'
    $f=New-Fixture; $f.Config.ConfigureGoogle='true'
    [IO.File]::WriteAllText($f.Config.ServiceAccountCredentialsPath,'{}')
    Run $f
    $app=Read-DeploymentJson $f.App
    Check ($app.Report.GoogleAuth.RedirectUri -ceq 'https://example.edu.tw/Documents/signin-google') 'Google callback includes subpath'
    Check ($app.Report.GoogleAuth.ClientSecret -eq '' -and $f.Adapter.Environment.Report__GoogleAuth__ClientSecret -eq 'TEST-CLIENT-SECRET') 'Google secret stored only in environment'
    $f=New-Fixture; $f.Adapter.FailWrites=1
    Expect-Failure $f 'failed first commit rolls back newly-created files and env'
    Check ((Get-FileHash $f.App).Hash -eq $f.AppHash -and -not (Test-Path $f.System) -and $f.Adapter.Environment.Report__PublicBaseUrl -eq 'old') 'new snapshot rollback and original app restored'
    $f=New-Fixture; Run $f
    $beforeApp=(Get-FileHash $f.App).Hash; $beforeSystem=(Get-FileHash $f.System).Hash
    $f.Adapter.FailWrites=1; $f.Config.PublicBaseUrl='https://new.example.edu.tw/Documents'
    Expect-Failure $f 'failed update restores backups'
    Check ((Get-FileHash $f.App).Hash -eq $beforeApp -and (Get-FileHash $f.System).Hash -eq $beforeSystem) 'original JSON restored byte-for-byte'
    Check (-not (Test-Path ($f.App+'.bak')) -and -not (Test-Path ($f.System+'.bak'))) 'rollback returns backups to originals'
    $script:hashTriggerPath=$f.System; $script:hashCalls=0
    function Get-FileHash {
        param([string]$LiteralPath)
        if ($LiteralPath -eq $script:hashTriggerPath) {
            $script:hashCalls++
            if ($script:hashCalls -eq 2) { throw 'injected second-file failure' }
        }
        Microsoft.PowerShell.Utility\Get-FileHash -LiteralPath $LiteralPath
    }
    try { Expect-Failure $f 'second JSON failure restores first JSON' }
    finally { Remove-Item Function:\Get-FileHash }
    Check ((Get-FileHash $f.App).Hash -eq $beforeApp -and (Get-FileHash $f.System).Hash -eq $beforeSystem) 'mid-file failure restores originals'
    [IO.File]::WriteAllText(($f.App+'.bak'),'previous backup')
    Expect-Failure $f 'preexisting bak rejected'
    Check ([IO.File]::ReadAllText($f.App+'.bak') -eq 'previous backup') 'preexisting backup preserved'
    $f=New-Fixture; $f.Config.SetPassphrase='false'
    Expect-Failure $f 'new snapshot requires passphrase'
    $f=New-Fixture; $f.Config.PublicBaseUrl='https://example.edu.tw/'
    $f.Adapter.ApplicationPath='/'; Run $f
    Check ((Read-DeploymentJson $f.App).Report.PublicBaseUrl -eq 'https://example.edu.tw') 'root deployment supported'
    $f=New-Fixture; $f.Config.PublicBaseUrl='https://example.edu.tw/Documents?bad=1'
    Expect-Failure $f 'query URL rejected'
    $f=New-Fixture
    [IO.File]::WriteAllText((Join-Path $f.Config.WebsitePhysicalPath 'appsettings.Production.json'),'{"Report":{"PublicBaseUrl":"https://override.invalid"}}')
    Expect-Failure $f 'separate production override rejected'
    $f=New-Fixture; $f.Adapter.FailWrites=2
    $reported=$false
    try { Run $f } catch { $reported=$_.Exception.Message -match '還原未完成' }
    Check $reported 'rollback failure explicitly reported'
    $f=New-Fixture; Run $f
    $beforeApp=(Get-FileHash $f.App).Hash; $beforeSystem=(Get-FileHash $f.System).Hash
    $f.Adapter | Add-Member NoteProperty RaceMode $true
    $writes=$f.Adapter.Writes
    Expect-Failure $f 'concurrent environment update rejected without replacing external values'
    Check ($f.Adapter.Environment.OTHER -eq 'external-change' -and $f.Adapter.Writes -eq ($writes+1)) 'no environment rollback over external changes'
    Check ((Get-FileHash $f.App).Hash -eq $beforeApp -and (Get-FileHash $f.System).Hash -eq $beforeSystem) 'concurrency rejection restores JSON'
    $f=New-Fixture; Remove-Item -LiteralPath $f.App
    Expect-Failure $f 'missing deployment appsettings rejected without template fallback'
    Check (-not (Test-Path $f.System) -and $f.Adapter.Writes -eq 0) 'missing appsettings creates no snapshot or environment'
    $f=New-Fixture; [IO.File]::WriteAllText($f.App,'not valid JSON')
    Expect-Failure $f 'invalid deployment appsettings rejected'
    $access=New-Object UnauthorizedAccessException('TEST-CLIENT-SECRET private exception message')
    $access.Data['DeploymentIisOperation']='提交 IIS 設定'
    $wrapped=New-Object Exception('TEST-CLIENT-SECRET wrapper',$access)
    $safe=Get-DeploymentFailureDiagnostics $wrapped
    Check ($safe -match '0x80070005' -and $safe -match 'UnauthorizedAccessException') 'diagnostics retain underlying type and HRESULT'
    Check ($safe -match '提交 IIS 設定') 'diagnostics identify IIS substep'
    Check (-not $safe.Contains('TEST-CLIENT-SECRET')) 'diagnostics hide all exception messages'
    $access.Data['DeploymentIisOperation']='TEST-CLIENT-SECRET'
    Check (-not (Get-DeploymentFailureDiagnostics $access).Contains('TEST-CLIENT-SECRET')) 'diagnostics reject untrusted operation labels'
    Add-Type -TypeDefinition @'
public sealed class StrictIisEnvironmentEntry {
    public string Name;
    public string Value;
    public void SetAttributeValue(string key, object value) {
        if (value == null || value.GetType() != typeof(string))
            throw new System.InvalidOperationException("IIS attribute requires a CLR string.");
        if (key == "name") Name = (string)value;
        else if (key == "value") Value = (string)value;
        else throw new System.InvalidOperationException("Unexpected attribute.");
    }
}
'@
    $entry=New-Object StrictIisEnvironmentEntry
    Set-DeploymentIisEnvironmentEntry $entry 'ASPNETCORE_ENVIRONMENT' 'Production'
    Check ($entry.Name -eq 'ASPNETCORE_ENVIRONMENT' -and $entry.Value -eq 'Production') 'IIS writer passes CLR string attributes'
    Set-DeploymentIisEnvironmentEntry $entry 123 456
    Check ($entry.Name -ceq '123' -and $entry.Value -ceq '456') 'IIS writer normalizes incoming attribute types'
    Set-DeploymentIisEnvironmentEntry $entry 'OTHER' ''
    Check ($entry.Value -ceq '') 'IIS writer preserves empty string environment values'
    $f=New-Fixture
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $webAcl=(Get-Acl -LiteralPath $f.Config.WebsitePhysicalPath).Sddl
    $keyPlan=New-DeploymentKeyDirectoryPlan $f.Config.WebsitePhysicalPath $identity
    Set-DeploymentKeyDirectory $keyPlan
    Check (Test-Path -LiteralPath $keyPlan.Path -PathType Container) 'keys directory created'
    $acl=Get-Acl -LiteralPath $keyPlan.Path
    $matching=@($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {
        $_.IdentityReference.Value -eq $identity -and $_.AccessControlType -eq 'Allow' -and
        ($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::Modify) -eq [Security.AccessControl.FileSystemRights]::Modify -and
        ($_.InheritanceFlags -band [Security.AccessControl.InheritanceFlags]::ObjectInherit) -and
        ($_.InheritanceFlags -band [Security.AccessControl.InheritanceFlags]::ContainerInherit)
    })
    Check ($matching.Count -gt 0) 'keys modify permission inherits to child files and directories'
    Check ((Get-Acl -LiteralPath $f.Config.WebsitePhysicalPath).Sddl -eq $webAcl) 'website root ACL remains unchanged'
    $keyFile=Join-Path $keyPlan.Path 'existing-key.xml'
    [IO.File]::WriteAllText($keyFile,'TEST-KEY-CONTENT')
    $keyHash=(Get-FileHash -LiteralPath $keyFile).Hash
    $originalKeysAcl=(Get-Acl -LiteralPath $keyPlan.Path).Sddl
    $secondPlan=New-DeploymentKeyDirectoryPlan $f.Config.WebsitePhysicalPath $identity
    Set-DeploymentKeyDirectory $secondPlan
    Check ((Get-Acl -LiteralPath $keyPlan.Path).Sddl -eq $originalKeysAcl) 'repeated keys provisioning is idempotent'
    $f.Adapter.FailWrites=1
    Expect-Failure $f 'keys permission provisioning rolls back with failed IIS write'
    Check ((Get-Acl -LiteralPath $keyPlan.Path).Sddl -eq $originalKeysAcl -and (Get-FileHash -LiteralPath $keyFile).Hash -eq $keyHash) 'rollback preserves existing keys and restores their directory ACL'
    $f=New-Fixture; $f.Adapter.FailWrites=1
    Expect-Failure $f 'new keys directory rolls back after failed IIS write'
    Check (-not (Test-Path -LiteralPath (Join-Path $f.Config.WebsitePhysicalPath '.keys'))) 'rollback removes only newly created empty keys directory'
    $f=New-Fixture
    [IO.File]::WriteAllText((Join-Path $f.Config.WebsitePhysicalPath '.keys'),'not a directory')
    Expect-Failure $f 'keys file conflict rejected'
    Check ((Get-FileHash -LiteralPath $f.App).Hash -eq $f.AppHash -and $f.Adapter.Writes -eq 0) 'keys validation failure leaves JSON and IIS unchanged'
    Write-Host "Completed $checks deployment checks."
} finally {
    $resolved=[IO.Path]::GetFullPath($base)
    $tempRoot=[IO.Path]::GetFullPath($env:TEMP).TrimEnd('\')+'\'
    if ($resolved.StartsWith($tempRoot,[StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($resolved).StartsWith('ReportDeploymentChecks-')) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    } else { throw 'Refusing unsafe cleanup path.' }
}
