# Pester tests for Paperboy bundle utilities.

BeforeAll {
    $script:testDir = Join-Path ([System.IO.Path]::GetTempPath()) ("paperboy-tests-" + [System.Guid]::NewGuid().ToString('N'))
    $script:bundlePath = Join-Path $script:testDir "sample.paperboy.zip"
    $script:unpackDir = Join-Path $script:testDir "unpacked"

    . "$PSScriptRoot\Paperboy.Bundle.ps1"

    New-Item -ItemType Directory -Path $script:testDir -Force | Out-Null
    Set-Content -Path (Join-Path $script:testDir "hello.txt") -Value "hello paperboy" -Encoding UTF8
}

AfterAll {
    Remove-Item -LiteralPath $script:testDir -Recurse -Force -ErrorAction SilentlyContinue
}

Describe "Paperboy bundle utilities" {
    It "Creates a bundle with a manifest" {
        $result = New-PaperboyBundle -Path (Join-Path $script:testDir "hello.txt") -OutFile $script:bundlePath -Force

        (Test-Path $script:bundlePath) | Should -Be $true
        $result.files | Should -Be 1
        $result.manifest.totalFiles | Should -Be 1
    }

    Describe "Native Paperboy payload integrity" -Skip:([Environment]::Version.Major -lt 11) {
        BeforeAll {
            $nativeOutput = Join-Path $script:testDir 'native'
            & dotnet build (Join-Path $PSScriptRoot '..\apps\Yumlog.Native\Paperboy.Bundles\Paperboy.Bundles.csproj') -c Release -o $nativeOutput --nologo -v quiet
            if ($LASTEXITCODE -ne 0) { throw 'Native Paperboy bundle build failed.' }
            [Reflection.Assembly]::LoadFrom((Join-Path $nativeOutput 'Paperboy.Bundles.dll')) | Out-Null
            $script:nativeBundler = [Paperboy.Desktop.Services.PaperboyBundleService]::new()
            $script:nativeBundle = Join-Path $script:testDir 'native.paperboy.zip'
            $script:nativeBundler.CreateBundleAsync(
                [string[]]@((Join-Path $script:testDir 'hello.txt')), $script:nativeBundle,
                [IO.Compression.CompressionLevel]::Optimal, $true, $false, $null, $null,
                [Threading.CancellationToken]::None).GetAwaiter().GetResult() | Out-Null
        }

        It "Recomputes the actual payload hash and byte count" {
            $verification = $script:nativeBundler.VerifyBundleAsync($script:nativeBundle, [Threading.CancellationToken]::None).GetAwaiter().GetResult()
            $verification.Verified | Should -BeTrue
            $verification.TotalFiles | Should -Be 1
            $verification.VerifiedBytes | Should -Be (Get-Item (Join-Path $script:testDir 'hello.txt')).Length
            $verification.Errors.Count | Should -Be 0
        }

        It "Rejects altered payloads before extraction writes anything" {
            $tampered = Join-Path $script:testDir 'tampered.paperboy.zip'
            Copy-Item -LiteralPath $script:nativeBundle -Destination $tampered
            $archive = [IO.Compression.ZipFile]::Open($tampered, [IO.Compression.ZipArchiveMode]::Update)
            try {
                $archive.GetEntry('payload/hello.txt').Delete()
                $entry = $archive.CreateEntry('payload/hello.txt')
                $writer = [IO.StreamWriter]::new($entry.Open())
                try { $writer.Write('altered fixture payload') } finally { $writer.Dispose() }
            } finally { $archive.Dispose() }
            $verification = $script:nativeBundler.VerifyBundleAsync($tampered, [Threading.CancellationToken]::None).GetAwaiter().GetResult()
            $verification.Verified | Should -BeFalse
            ($verification.Errors -join ';') | Should -Match 'SHA-256 or length mismatch'
            $destination = Join-Path $script:testDir 'rejected-extraction'
            { $script:nativeBundler.ExtractBundleAsync($tampered, $destination, $false, [Threading.CancellationToken]::None).GetAwaiter().GetResult() } | Should -Throw '*integrity verification failed*'
            Test-Path -LiteralPath $destination | Should -BeFalse
        }
    }

    It "Lists a bundle manifest" {
        $manifest = Get-PaperboyBundleManifest -Path $script:bundlePath

        $manifest.totalFiles | Should -Be 1
        $manifest.entries[0].bundlePath | Should -Be "payload/hello.txt"
    }

    It "Expands a bundle payload" {
        $result = Expand-PaperboyBundle -Path $script:bundlePath -Destination $script:unpackDir -Force

        $result.files | Should -Be 1
        (Test-Path (Join-Path $script:unpackDir "payload\hello.txt")) | Should -Be $true
    }
}
