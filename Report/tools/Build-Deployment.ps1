#Requires -Version 5.1
[CmdletBinding()]
param([switch]$SkipPublish)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$delivery=Join-Path $repo 'Publish\setup'
$website=Join-Path $repo 'Publish\website'
$source=Join-Path $PSScriptRoot 'Set-Environment.ps1'
$copy=Join-Path $delivery 'Set-Environment.ps1'
function Assert-UnconfiguredScript([string]$Path) {
    $t=$null; $e=$null
    $ast=[Management.Automation.Language.Parser]::ParseFile($Path,[ref]$t,[ref]$e)
    if($e.Count) { throw 'Deployment script syntax is invalid.' }
    $filled=@($ast.FindAll({param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
        $node.Left.VariablePath.UserPath -in @('AppPoolName','WebsitePhysicalPath','PublicBaseUrl','ConfigureGoogle',
            'SetPassphrase','SetInitialPassphrase','GoogleDomain','GoogleGroup','GoogleClientId','GoogleClientSecret',
            'ServiceAccountCredentialsPath','DelegatedAdminEmail','DocumentRoot','UploadTemporaryDirectory',
            'Passphrase','InitialPassphrase') -and $node.Right.Extent.Text -ne '$null' -and
        $node.Right.Extent.Text -notmatch "^'請填入"
    },$true))
    if($filled.Count) { throw 'Configured values found. Safely move the private copy before rebuilding; secrets will not be packaged.' }
}
Assert-UnconfiguredScript $source
if(Test-Path -LiteralPath $copy) { Assert-UnconfiguredScript $copy }
New-Item -ItemType Directory -Path $delivery -Force | Out-Null
if(-not $SkipPublish) {
    Push-Location (Join-Path $repo 'Report')
    try {
        dotnet publish .\src\Report.Web.csproj -c Release -p:PublishProfile=IISProduction -o $website
        if($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
    } finally { Pop-Location }
}
foreach($name in @('Report.Web.dll','appsettings.json')) {
    if(-not (Test-Path -LiteralPath (Join-Path $website $name) -PathType Leaf)) { throw 'Required publish output is missing.' }
}
foreach($relative in @('css\app.css','css\home.css','css\theme.css','css\theme-blue.css','css\theme-orange.css','css\theme-green.css')) {
    if(-not (Test-Path -LiteralPath (Join-Path $website ('wwwroot\'+$relative)) -PathType Leaf)) {
        throw 'Theme assets are missing. Rebuild without -SkipPublish.'
    }
}
foreach($relative in @('index.htm','css\home.css','css\theme.css','css\theme-blue.css','css\theme-orange.css','css\theme-green.css')) {
    foreach($suffix in @('.br','.gz')) {
        if(Test-Path -LiteralPath (Join-Path $website ('wwwroot\'+$relative+$suffix))) {
            throw 'Editable assets contain obsolete compressed copies. Rebuild without -SkipPublish.'
        }
    }
}
# Delete only explicitly named obsolete artifacts, never an unknown folder recursively.
foreach($relative in @('Deployment.Core.ps1','IIS部署操作.md','IIS部署操作.pdf','templates\appsettings.json.template','templates\SystemSettings.json.template')) {
    $legacy=[IO.Path]::GetFullPath((Join-Path $delivery $relative))
    if(-not $legacy.StartsWith($delivery.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to clean outside the delivery directory.'
    }
    if(Test-Path -LiteralPath $legacy -PathType Leaf) { Remove-Item -LiteralPath $legacy -Force }
}
$legacyFolder=Join-Path $delivery 'templates'
if((Test-Path -LiteralPath $legacyFolder -PathType Container) -and
    @(Get-ChildItem -LiteralPath $legacyFolder -Force).Count -eq 0) { [IO.Directory]::Delete($legacyFolder) }
Copy-Item -LiteralPath $source -Destination $copy
if((Get-FileHash -LiteralPath $source).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) { throw 'Delivery script hash mismatch.' }
$guide=Join-Path $repo 'docs\應用程式安裝指南.md'
$pdf=Join-Path $delivery '應用程式安裝指南.pdf'
python (Join-Path $PSScriptRoot 'Convert-InstallGuide.py') $guide $pdf
if($LASTEXITCODE -ne 0) { throw 'Installation guide PDF conversion failed.' }
$data=Join-Path $website 'App_Data'
New-Item -ItemType Directory -Path $data -Force | Out-Null
$dataSources=[ordered]@{
    'FileType.txt' = Join-Path $repo 'Report\src\App_Data\FileType.txt'
    'News.md' = Join-Path $repo 'Report\src\App_Data\News.md'
    'Users.accdb' = Join-Path $repo 'Report\Template\Users.accdb'
    'Student.accdb' = Join-Path $repo 'Report\Template\Student.accdb'
}
foreach($name in $dataSources.Keys) {
    $target=Join-Path $data $name
    Copy-Item -LiteralPath $dataSources[$name] -Destination $target -Force
    if((Get-FileHash -LiteralPath $dataSources[$name]).Hash -ne (Get-FileHash -LiteralPath $target).Hash) {
        throw "Initial data hash mismatch: $name"
    }
}
$extras=@(Get-ChildItem -LiteralPath $delivery -Recurse -Force -File | Where-Object {
    $_.FullName.Substring($delivery.Length+1) -notin @('Set-Environment.ps1','應用程式安裝指南.pdf')
})
if($extras.Count) { throw 'Unknown delivery files found. Move them out before packaging.' }
$excluded=@(Get-ChildItem -LiteralPath $website -Recurse -Force -File | Where-Object {
    $relative=$_.FullName.Substring($website.Length+1)
    $allowed=$relative -in @('App_Data\FileType.txt','App_Data\News.md','App_Data\Users.accdb','App_Data\Student.accdb')
    -not $allowed -and $_.FullName -match '[\\/](App_Data|\.keys)[\\/]|appsettings\.Development\.json$|service-account.*\.json$|\.(accdb|laccdb)$'
})
if($excluded.Count) { throw 'Publish output contains local state or credentials.' }
$settings=[IO.File]::ReadAllText((Join-Path $website 'appsettings.json')) | ConvertFrom-Json
if(-not [string]::IsNullOrWhiteSpace($settings.Report.GoogleAuth.ClientSecret) -or
    -not [string]::IsNullOrWhiteSpace($settings.Report.LoginSecurity.Passphrase)) { throw 'Published settings contain secrets.' }
Compress-Archive -Path $delivery,$website -DestinationPath (Join-Path $repo 'Publish\report-iis-win-x64.zip') -Force
Write-Host 'setup and website packaged with installation PDF and template data. output was not modified.'
