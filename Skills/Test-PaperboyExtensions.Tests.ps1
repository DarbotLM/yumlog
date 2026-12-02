# Pester tests for the Paperboy discoverable capability/extension contract.

BeforeDiscovery {
    $script:mcpExe = @('Release', 'Debug' | ForEach-Object { Get-ChildItem -Path (Join-Path $PSScriptRoot "..\apps\Yumlog.Native\Paperboy.Mcp\bin\$_\net*-windows\Paperboy.Mcp.exe") -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending }) | Select-Object -First 1 -ExpandProperty FullName
}

BeforeAll {
    $script:repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
    $script:appRoot = Join-Path $script:repoRoot 'apps\Yumlog.Native\Paperboy.Desktop'
    $script:extensionsRoot = Join-Path $script:appRoot 'Assets\Extensions'
    $script:schemaPath = Join-Path $script:extensionsRoot 'paperboy.extension.schema.json'
    $script:cardsPath = Join-Path $script:appRoot 'Assets\AgentCards\paperboy.cards.json'

    $script:extensionKinds = @('app', 'agent', 'tool', 'skill', 'workflow', 'connector', 'plugin', 'extension', 'mcp', 'api')
    $script:capabilityKinds = @('tool', 'skill', 'workflow', 'agent', 'connector', 'resource', 'prompt', 'api')
    $script:transports = @('process', 'http', 'mcp-stdio', 'manual')

    $script:manifestFiles = @(
        Get-ChildItem -Path $script:extensionsRoot -Filter '*.extension.json' -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notlike '*.schema.json' }
    )

    $script:mcpExe = @('Release', 'Debug' | ForEach-Object { Get-ChildItem -Path (Join-Path $script:repoRoot "apps\Yumlog.Native\Paperboy.Mcp\bin\$_\net*-windows\Paperboy.Mcp.exe") -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending }) | Select-Object -First 1 -ExpandProperty FullName

    function script:Invoke-PaperboyMcp {
        param([Parameter(Mandatory)][object[]]$Requests)

        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = $script:mcpExe
        $psi.UseShellExecute = $false
        $psi.RedirectStandardInput = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.CreateNoWindow = $true

        $proc = [System.Diagnostics.Process]::Start($psi)
        $enc = [System.Text.UTF8Encoding]::new($false)
        $stdin = $proc.StandardInput.BaseStream
        $stdout = $proc.StandardOutput.BaseStream
        $responses = @()

        try {
            foreach ($request in $Requests) {
                $json = $request | ConvertTo-Json -Depth 12 -Compress
                $body = $enc.GetBytes($json)
                $header = $enc.GetBytes("Content-Length: $($body.Length)`r`n`r`n")
                $stdin.Write($header, 0, $header.Length)
                $stdin.Write($body, 0, $body.Length)
                $stdin.Flush()

                $headerBytes = [System.Collections.Generic.List[byte]]::new()
                while ($true) {
                    $b = $stdout.ReadByte()
                    if ($b -lt 0) { throw 'Paperboy MCP server closed stdout unexpectedly.' }
                    $headerBytes.Add([byte]$b)
                    $n = $headerBytes.Count
                    if ($n -ge 4 -and $headerBytes[$n - 4] -eq 13 -and $headerBytes[$n - 3] -eq 10 -and $headerBytes[$n - 2] -eq 13 -and $headerBytes[$n - 1] -eq 10) { break }
                }

                $headerText = $enc.GetString($headerBytes.ToArray())
                if ($headerText -notmatch 'Content-Length:\s*(\d+)') { throw "Missing Content-Length header: $headerText" }

                $length = [int]$Matches[1]
                $buffer = New-Object byte[] $length
                $read = 0
                while ($read -lt $length) {
                    $count = $stdout.Read($buffer, $read, $length - $read)
                    if ($count -le 0) { break }
                    $read += $count
                }

                $responses += ($enc.GetString($buffer, 0, $read) | ConvertFrom-Json)
            }
        }
        finally {
            $stdin.Close()
            if (-not $proc.WaitForExit(5000)) { $proc.Kill() }
            $proc.Dispose()
        }

        return $responses
    }
}

Describe "Paperboy extension manifest schema" {
    It "Ships a parsable manifest schema" {
        (Test-Path $script:schemaPath) | Should -Be $true
        { Get-Content -LiteralPath $script:schemaPath -Raw | ConvertFrom-Json } | Should -Not -Throw
    }

    It "Declares the Paperboy extension contract" {
        $schema = Get-Content -LiteralPath $script:schemaPath -Raw | ConvertFrom-Json

        $schema.'$id' | Should -Be 'https://darbotlabs.github.io/yumlog/paperboy-extension.schema.json'
        $schema.required | Should -Contain 'schemaVersion'
        $schema.required | Should -Contain 'id'
        $schema.required | Should -Contain 'kind'
        $schema.properties.kind.enum | Should -Be $script:extensionKinds
        $schema.'$defs'.capability.properties.transport.enum | Should -Be $script:transports
    }
}

Describe "Paperboy extension manifests" {
    It "Ships at least one app-trusted manifest" {
        $script:manifestFiles.Count | Should -BeGreaterThan 0
    }

    It "Declares required package metadata" {
        foreach ($file in $script:manifestFiles) {
            $manifest = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json

            $manifest.schemaVersion | Should -Not -BeNullOrEmpty
            $manifest.id | Should -Match '^[A-Za-z0-9][A-Za-z0-9._-]*$'
            $manifest.name | Should -Not -BeNullOrEmpty
            $manifest.version | Should -Not -BeNullOrEmpty
            $script:extensionKinds | Should -Contain $manifest.kind
        }
    }

    It "Declares valid capability transports" {
        foreach ($file in $script:manifestFiles) {
            $manifest = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json

            foreach ($capability in @($manifest.capabilities)) {
                $capability.id | Should -Match '^[A-Za-z0-9][A-Za-z0-9._-]*$'
                $script:capabilityKinds | Should -Contain $capability.kind
                $script:transports | Should -Contain $capability.transport

                if ($capability.transport -eq 'process') {
                    $capability.command | Should -Not -BeNullOrEmpty
                }

                if ($capability.transport -eq 'http') {
                    [Uri]::IsWellFormedUriString($capability.url, [UriKind]::Absolute) | Should -Be $true
                }
            }
        }
    }

    It "Keeps capability ids unique across shipped manifests" {
        $ids = @()
        foreach ($file in $script:manifestFiles) {
            $manifest = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
            $ids += @($manifest.capabilities | ForEach-Object { $_.id })
        }

        ($ids | Sort-Object -Unique).Count | Should -Be $ids.Count
    }
}

Describe "Paperboy agent-card catalog" {
    It "Publishes the paperboy.extensions card" {
        $cards = Get-Content -LiteralPath $script:cardsPath -Raw | ConvertFrom-Json
        $card = $cards | Where-Object { $_.id -eq 'paperboy.extensions' }

        $card | Should -Not -BeNullOrEmpty
        $card.role | Should -Be 'capability-registry'
        $card.actions | Should -Contain 'listCapabilities'
        $card.actions | Should -Contain 'invokeCapability'
    }
}

Describe "Paperboy MCP capability surface" {
    It "Advertises capability and extension tools" -Skip:(-not $script:mcpExe) {
        $responses = script:Invoke-PaperboyMcp @(
            @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'pester'; version = '1.0' } } },
            @{ jsonrpc = '2.0'; id = 2; method = 'tools/list'; params = @{} }
        )

        $toolNames = @($responses[1].result.tools | ForEach-Object { $_.name })
        $toolNames | Should -Contain 'paperboy.capabilities.list'
        $toolNames | Should -Contain 'paperboy.extensions.list'
        $toolNames | Should -Contain 'paperboy.extensions.describe'
        $toolNames | Should -Contain 'paperboy.extensions.invoke'

        # Existing tool contract must stay intact.
        $toolNames | Should -Contain 'paperboy.bundle.pack'
        $toolNames | Should -Contain 'paperboy.cards.list'
        $toolNames | Should -Contain 'paperboy.cards.videoSchema'

        $extensionMetadata = $responses[0].result.capabilities.experimental.paperboy.extensions
        $extensionMetadata.schemaVersion | Should -Be '1.0'
        $extensionMetadata.manifestPattern | Should -Be '*.extension.json'
        $extensionMetadata.externalInvocationAllowed | Should -Be $false
    }

    It "Exposes capability and extension resources" -Skip:(-not $script:mcpExe) {
        $responses = script:Invoke-PaperboyMcp @(
            @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'pester'; version = '1.0' } } },
            @{ jsonrpc = '2.0'; id = 2; method = 'resources/list'; params = @{} },
            @{ jsonrpc = '2.0'; id = 3; method = 'resources/read'; params = @{ uri = 'paperboy://extensions/schema' } }
        )

        $uris = @($responses[1].result.resources | ForEach-Object { $_.uri })
        $uris | Should -Contain 'paperboy://capabilities'
        $uris | Should -Contain 'paperboy://extensions'
        $uris | Should -Contain 'paperboy://extensions/schema'
        $uris | Should -Contain 'paperboy://cards'
        $uris | Should -Contain 'paperboy://cards/video-schema'

        $responses[2].result.contents[0].mimeType | Should -Be 'application/schema+json'
        ($responses[2].result.contents[0].text | ConvertFrom-Json).'$id' | Should -Be 'https://darbotlabs.github.io/yumlog/paperboy-extension.schema.json'
    }

    It "Indexes shipped extension capabilities" -Skip:(-not $script:mcpExe) {
        $responses = script:Invoke-PaperboyMcp @(
            @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'pester'; version = '1.0' } } },
            @{ jsonrpc = '2.0'; id = 2; method = 'tools/call'; params = @{ name = 'paperboy.capabilities.list'; arguments = @{ includeBuiltIn = $false; refresh = $true } } },
            @{ jsonrpc = '2.0'; id = 3; method = 'tools/call'; params = @{ name = 'paperboy.extensions.list'; arguments = @{} } }
        )

        $index = $responses[1].result.content[0].text | ConvertFrom-Json
        $index.schemaVersion | Should -Be '1.0'
        $index.count | Should -BeGreaterThan 0
        @($index.capabilities | ForEach-Object { $_.id }) | Should -Contain 'yumlog.apim.status'
        @($index.capabilities | ForEach-Object { $_.id }) | Should -Contain 'yumlog.yumshot.mcp'

        $extensions = $responses[2].result.content[0].text | ConvertFrom-Json
        @($extensions.extensions | ForEach-Object { $_.id }) | Should -Contain 'yumlog.local-bridges'
        @($extensions.diagnostics).Count | Should -Be 0
    }

    It "Refuses to invoke descriptive transports" -Skip:(-not $script:mcpExe) {
        $responses = script:Invoke-PaperboyMcp @(
            @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'pester'; version = '1.0' } } },
            @{ jsonrpc = '2.0'; id = 2; method = 'tools/call'; params = @{ name = 'paperboy.extensions.invoke'; arguments = @{ capabilityId = 'yumlog.paperboy.mcpStdio' } } },
            @{ jsonrpc = '2.0'; id = 3; method = 'tools/call'; params = @{ name = 'paperboy.extensions.invoke'; arguments = @{ capabilityId = 'yumlog.native.ocr' } } }
        )

        # Strict-mode safe: a successful JSON-RPC result carries no error member.
        @($responses[1].PSObject.Properties.Name) | Should -Not -Contain 'error'
        $responses[1].result.isError | Should -BeTrue
        $responses[1].result.content[0].text | Should -BeLike '*not invocable*'

        $responses[2].error | Should -Not -BeNullOrEmpty
        $responses[2].error.message | Should -BeLike "*requires argument 'imagePath'*"
    }

    It "Keeps paperboy.cards.list backward compatible" -Skip:(-not $script:mcpExe) {
        $responses = script:Invoke-PaperboyMcp @(
            @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'pester'; version = '1.0' } } },
            @{ jsonrpc = '2.0'; id = 2; method = 'tools/call'; params = @{ name = 'paperboy.cards.list'; arguments = @{} } },
            @{ jsonrpc = '2.0'; id = 3; method = 'tools/call'; params = @{ name = 'paperboy.cards.list'; arguments = @{ includeExtensions = $true } } }
        )

        $defaultIds = @(($responses[1].result.content[0].text | ConvertFrom-Json) | ForEach-Object { $_.id })
        $mergedIds = @(($responses[2].result.content[0].text | ConvertFrom-Json) | ForEach-Object { $_.id })

        $defaultIds | Should -Contain 'paperboy.payload'
        $defaultIds | Should -Not -Contain 'paperboy.connector.yumlog-bridges'
        $mergedIds | Should -Contain 'paperboy.connector.yumlog-bridges'
        $mergedIds.Count | Should -BeGreaterThan $defaultIds.Count
    }
}

Describe "Yumlog adaptive Agent Cards" {
    It "Ships all nine bottom modes as Agent Cards" {
        $cardsPath = Join-Path $script:repoRoot 'apps\Yumlog.Native\Assets\yumlog_agent_cards.json'
        $cards = Get-Content -LiteralPath $cardsPath -Raw | ConvertFrom-Json

        @($cards.title) | Should -Be @(
            'Video',
            'Screenshot',
            'Audio',
            'Transcript',
            'Agents',
            'Voices',
            'Insights',
            'Harvest',
            'Settings'
        )
        @($cards.id) | Should -Be @(
            'yumlog.video',
            'yumlog.screenshot',
            'yumlog.audio',
            'yumlog.transcript',
            'yumlog.agents',
            'yumlog.voices',
            'yumlog.insights',
            'yumlog.harvest',
            'yumlog.settings'
        )
    }

    It "Defines the full adaptive Paperboy video card shell" {
        $schemaPath = Join-Path $script:appRoot 'Assets\AgentCards\paperboy.video-agent-card.schema.json'
        $schema = Get-Content -LiteralPath $schemaPath -Raw | ConvertFrom-Json

        $schema.required | Should -Contain 'shell'
        $schema.required | Should -Contain 'adaptiveSizes'
        $schema.required | Should -Contain 'media'
        $schema.required | Should -Contain 'provenance'
        @($schema.properties.adaptiveSizes.items.properties.name.enum) | Should -Be @('small', 'medium', 'large', 'presentation')
        $schema.properties.shell.properties.aspectRatio.const | Should -Be '4:3'
    }

    It "Wires shipped extension contracts to real local surfaces" {
        $manifestPath = Join-Path $script:extensionsRoot 'yumlog.local-bridges.extension.json'
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        $status = $manifest.capabilities | Where-Object id -eq 'yumlog.apim.status'
        $ocr = $manifest.capabilities | Where-Object id -eq 'yumlog.native.ocr'

        $status.url | Should -Be 'http://127.0.0.1:5118/health'
        $ocr.command | Should -Be 'Yumlog.Native.Cli.exe'
        @($ocr.args) | Should -Be @('analyze', '--input', '{{imagePath}}', '--ocr', 'auto')
    }

    It "Keeps installed MCP and media resolution package-relative" {
        $recording = Get-Content -LiteralPath (Join-Path $script:repoRoot 'apps\Yumlog.Native\Recording.fs') -Raw
        $library = Get-Content -LiteralPath (Join-Path $script:repoRoot 'apps\Yumlog.Native\DesktopLibrary.fs') -Raw
        $paperboyUi = Get-Content -LiteralPath (Join-Path $script:appRoot 'MainWindow.xaml.cs') -Raw
        $recording | Should -Match 'AppContext\.BaseDirectory, "\.tools", "ffmpeg"'
        $library | Should -Match 'let private descriptor \(item: Artifact\)'
        $library | Should -Not -Match 'artifacts = artifacts video \|> Array\.map \(fun item -> item\.Path\)'
        $paperboyUi | Should -Match 'ResolveSiblingPath\("Paperboy\.Mcp", "Paperboy\.Mcp\.exe"\)'
        $paperboyUi | Should -Not -Match 'Copied MCP stdio launch command.*dotnet run --project'
    }
}
