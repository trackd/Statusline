BeforeAll {
    $versionScript = Join-Path $PSScriptRoot '../.github/Get-NextReleaseVersion.ps1'
}

Describe 'Release version selection' {
    It 'increments the build for a small bugfix' {
        (& $versionScript -Version 0.5.7 -Increment Build).ToString() | Should -Be '0.5.8'
    }

    It 'resets the build when incrementing the minor version' {
        (& $versionScript -Version 0.5.7 -Increment Minor).ToString() | Should -Be '0.6.0'
    }

    It 'increments the highest stable published version and ignores prereleases' {
        $published = @('0.5.9', '0.6.2+metadata', '1.0.0-preview1')
        (& $versionScript -Version 0.5.7 -PublishedVersion $published -Increment Build).ToString() | Should -Be '0.6.3'
        (& $versionScript -Version 0.5.7 -PublishedVersion $published -Increment Minor).ToString() | Should -Be '0.7.0'
    }

    It 'keeps the manifest as the baseline when published versions are older or absent' {
        (& $versionScript -Version 0.5.7 -PublishedVersion @('0.4.9') -Increment Build).ToString() | Should -Be '0.5.8'
        (& $versionScript -Version 0.5.7 -PublishedVersion @() -Increment Minor).ToString() | Should -Be '0.6.0'
    }
}
