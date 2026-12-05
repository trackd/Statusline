#!/usr/bin/env pwsh
#Requires -Version 7.6
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$SkipHelp,
    [switch]$SkipTests,
    [switch]$BuildAndTestOnly,
    [string]$Task,
    [ValidateSet('linux-x64', 'linux-arm64', 'win-x64', 'win-arm64', 'osx-x64', 'osx-arm64')]
    [string]$RuntimeIdentifier,
    [string]$NativeOutputPath,
    [ValidateSet('Size', 'Speed')]
    [string]$OptimizationPreference = 'Speed',
    [switch]$VerifyTerminalIntegration
)

$ErrorActionPreference = 'Stop'
$requiredModules = @{
    InvokeBuild = '5.14.23'
    'Microsoft.PowerShell.PlatyPS' = '1.0.3'
    Pester = '6.3.0'
    PSReadLine = '2.4.5'
    'Microsoft.PowerShell.PSResourceGet' = '1.3.1'
}
$modulePath = Join-Path $PSScriptRoot '.tools' 'Modules'
$env:PSModulePath = $modulePath + [IO.Path]::PathSeparator + $env:PSModulePath
# PowerShell 7.6 includes PSResourceGet; use it to restore the build tools at or above their minimum versions.
# Reuse a loaded bootstrap version; the fresh worker imports the selected build version.
if (-not (Get-Module Microsoft.PowerShell.PSResourceGet)) {
    Import-Module Microsoft.PowerShell.PSResourceGet -ErrorAction Stop
}
$mirror = Get-PSResourceRepository -Name pwsh.gallery -ErrorAction SilentlyContinue
if (-not $mirror) {
    Register-PSResourceRepository -Name pwsh.gallery -Uri https://pwsh.gallery/index.json -Priority 1 -Trusted
}
elseif ($mirror.Uri -ne [uri]'https://pwsh.gallery/index.json') {
    throw 'The pwsh.gallery repository must use https://pwsh.gallery/index.json.'
}
elseif ($mirror.Priority -ne 1 -or -not $mirror.Trusted) {
    Set-PSResourceRepository -Name pwsh.gallery -Priority 1 -Trusted
}
if (-not (Get-PSResourceRepository -Name PSGallery -ErrorAction SilentlyContinue)) {
    Register-PSResourceRepository -PSGallery -Priority 50
}
foreach ($module in $requiredModules.GetEnumerator()) {
    if (Get-Module -ListAvailable -FullyQualifiedName @{
        ModuleName = $module.Key
        ModuleVersion = $module.Value
    } | Where-Object { -not $_.PrivateData.PSData.Prerelease }) { continue }
    $null = New-Item -ItemType Directory -Path $modulePath -Force
    Save-PSResource -Name $module.Key -Version "[$($module.Value),)" -Path $modulePath `
        -Repository pwsh.gallery, PSGallery -TrustRepository -Quiet -ErrorAction Stop
}
$moduleImports = @(
    foreach ($module in $requiredModules.GetEnumerator()) {
        $installed = Get-Module -ListAvailable -FullyQualifiedName @{
            ModuleName = $module.Key
            ModuleVersion = $module.Value
        } | Where-Object { -not $_.PrivateData.PSData.Prerelease } | Sort-Object Version -Descending | Select-Object -First 1
        if (-not $installed) {
            throw "Build dependency $($module.Key) requires version $($module.Value) or newer after bootstrap."
        }
        $installed.Path
    }
)

$buildParameters = @{
    Configuration             = $Configuration
    SkipHelp                  = $SkipHelp.IsPresent
    SkipTests                 = $SkipTests.IsPresent
    NativeOutputPath          = $NativeOutputPath
    OptimizationPreference    = $OptimizationPreference
    VerifyTerminalIntegration = $VerifyTerminalIntegration.IsPresent
    File                      = Join-Path $PSScriptRoot 'StatusLine.build.ps1'
    Task                      = 'All'
    Result                    = 'buildResult'
    Safe                      = $true
}

if ($RuntimeIdentifier) { $buildParameters.RuntimeIdentifier = $RuntimeIdentifier }

if ($Task) {
    $buildParameters.Task = $Task
}
elseif ($BuildAndTestOnly.IsPresent) {
    $buildParameters.Task = 'BuildAndTest'
}

# Keep the module assembly out of the calling session so it can be rebuilt.
$worker = {
    param($parameters, $moduleImports)
    $ErrorActionPreference = 'Stop'
    foreach ($module in $moduleImports) {
        Import-Module -Name $module -ErrorAction Stop
    }
    Invoke-Build @parameters
    if ($buildResult.Error) { exit 1 }
}
$powerShellPath = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
& $powerShellPath -NoProfile -Command $worker -args $buildParameters, $moduleImports
exit $LASTEXITCODE
