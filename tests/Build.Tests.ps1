Describe 'Build launcher exit contract' -Tag Build {
    It 'removes stale files and publishes matching versions during a direct build' {
        $fixture = Join-Path $TestDrive 'rebuild'
        $project = Join-Path $fixture 'src' 'PowerShell'
        $source = Join-Path $fixture 'module'
        $output = Join-Path $fixture 'output'
        $null = New-Item -ItemType Directory -Path $project, $source, $output -Force
        Copy-Item -LiteralPath "$PSScriptRoot/../StatusLine.build.ps1", "$PSScriptRoot/../build.ps1" -Destination $fixture
        Copy-Item -LiteralPath "$PSScriptRoot/../module/StatusLine.psd1" -Destination $source
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>' |
            Set-Content -LiteralPath (Join-Path $project 'StatusLine.csproj')
        $version = (Import-PowerShellDataFile (Join-Path $source 'StatusLine.psd1')).ModuleVersion
        $powerShellPath = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
        $obsolete = Join-Path $output 'obsolete' 'nested.txt'
        $null = New-Item -ItemType Directory -Path (Split-Path $obsolete) -Force
        'stale' | Set-Content -LiteralPath $obsolete
        & $powerShellPath -NoProfile -File (Join-Path $fixture 'build.ps1') -Task Build *> $null
        $LASTEXITCODE | Should -Be 0
        Test-Path -LiteralPath (Join-Path $output 'obsolete') | Should -BeFalse
        (Import-PowerShellDataFile (Join-Path $output 'StatusLine.psd1')).ModuleVersion | Should -Be $version
        [Reflection.AssemblyName]::GetAssemblyName((Join-Path $output 'StatusLine.dll')).Version.ToString(3) | Should -Be $version
    }

    It 'excludes built-in parameter descriptions from command-help sources' {
        $builtIn = @([System.Management.Automation.PSCmdlet]::CommonParameters) +
            @([System.Management.Automation.PSCmdlet]::OptionalCommonParameters) + 'CommonParameters'
        foreach ($page in Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot '..' 'docs' 'en-US') -Filter '*.md') {
            $content = Get-Content -LiteralPath $page.FullName -Raw
            foreach ($heading in [regex]::Matches($content, '(?m)^### -?([A-Za-z]+)\r?$')) {
                $builtIn | Should -Not -Contain $heading.Groups[1].Value -Because "$($page.Name) only authors module parameters"
            }
        }
    }

    It 'propagates task success and failure with CI=<CiValue>' -ForEach @(
        @{ CiValue = '' }
        @{ CiValue = 'true' }
    ) {
        $savedCi = $env:CI
        $powerShellPath = Join-Path $PSHOME 'pwsh.exe'
        if (-not $IsWindows) { $powerShellPath = Join-Path $PSHOME 'pwsh' }
        try {
            $env:CI = $CiValue
            & $powerShellPath -NoProfile -File "$PSScriptRoot/../build.ps1" -Task '?' *> $null
            $LASTEXITCODE | Should -Be 0
            & $powerShellPath -NoProfile -File "$PSScriptRoot/../build.ps1" -Task MissingReviewTask *> $null
            $LASTEXITCODE | Should -Be 1
        }
        finally { $env:CI = $savedCi }
    }
}
