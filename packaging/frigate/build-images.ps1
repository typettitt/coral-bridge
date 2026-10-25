<#
.SYNOPSIS
Build the CoralBridge adapter into immutable full Frigate bases.
.DESCRIPTION
Assembles a temporary allowlisted build context: only Dockerfile and seven
production Python files. No fixtures, local configuration, tests or secrets.
Does not publish images or start services. Preserves upstream runtime packages.
#>
[CmdletBinding()]
param(
    [ValidateSet('all', 'stable', 'stable-no-deepstack', 'development')]
    [string]$Flavor = 'all',
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$lock = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'base-images.lock.json') -Raw | ConvertFrom-Json
$adapterRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../integrations/frigate'))
$sourceFiles = @('coralbridge/__init__.py', 'coralbridge/settings.py', 'coralbridge/protocol.py', 'coralbridge/transport.py', 'coralbridge/runtime.py', 'coralbridge/status.py', 'coralbridge_plugin.py')
$fileHashes = [ordered]@{}
foreach ($relative in $sourceFiles) {
    $fileHashes[$relative] = (Get-FileHash -LiteralPath (Join-Path $adapterRoot $relative) -Algorithm SHA256).Hash.ToLowerInvariant()
}
$manifest = ($sourceFiles | ForEach-Object { $_ + ':' + $fileHashes[$_] }) -join "`n"
$hasher = [Security.Cryptography.SHA256]::Create()
try { $adapterHash = ([BitConverter]::ToString($hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes($manifest)))).Replace('-', '').ToLowerInvariant() }
finally { $hasher.Dispose() }
$dockerfile = Join-Path $PSScriptRoot 'Dockerfile'
$dockerfileHash = (Get-FileHash -LiteralPath $dockerfile -Algorithm SHA256).Hash.ToLowerInvariant()
$temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$context = Join-Path $temporaryRoot ('coralbridge-build-' + [Guid]::NewGuid().ToString('N'))
$flavors = if ($Flavor -eq 'all') { @('stable', 'stable-no-deepstack', 'development') } else { @($Flavor) }
$results = @()
try {
    New-Item -ItemType Directory -Path (Join-Path $context 'coralbridge') -Force | Out-Null
    Copy-Item -LiteralPath $dockerfile -Destination (Join-Path $context 'Dockerfile')
    foreach ($relative in $sourceFiles) {
        Copy-Item -LiteralPath (Join-Path $adapterRoot $relative) -Destination (Join-Path $context $relative)
        if ((Get-FileHash -LiteralPath (Join-Path $context $relative) -Algorithm SHA256).Hash.ToLowerInvariant() -ne $fileHashes[$relative]) { throw 'Adapter changed while preparing the build; retry from consistent sources.' }
    }
    if ((Get-FileHash -LiteralPath (Join-Path $context 'Dockerfile') -Algorithm SHA256).Hash.ToLowerInvariant() -ne $dockerfileHash) { throw 'Dockerfile changed while preparing the build.' }
    foreach ($currentFlavor in $flavors) {
        $base = if ($currentFlavor -eq 'development') { $lock.development } else { $lock.stable }
        if ($base.image -notmatch '^ghcr\.io/blakeblackshear/frigate@sha256:[a-f0-9]{64}$') { throw 'Base must be locked by immutable digest.' }
        & docker image inspect $base.image 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) {
            & docker pull $base.image | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "Cannot pull locked base: $currentFlavor" }
        }
        $remove = if ($currentFlavor -eq 'stable-no-deepstack') { 'true' } else { 'false' }
        $tag = 'coralbridge-frigate:' + $currentFlavor
        $timer = [Diagnostics.Stopwatch]::StartNew()
        & docker build --platform $lock.platform --build-arg ('BASE_IMAGE=' + $base.image) --build-arg ('FRIGATE_REVISION=' + $base.source_commit) --build-arg ('ADAPTER_SHA256=' + $adapterHash) --build-arg ('DOCKERFILE_SHA256=' + $dockerfileHash) --build-arg ('REMOVE_DEEPSTACK=' + $remove) --tag $tag $context | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Build failed: $currentFlavor" }
        $buildSeconds = $timer.Elapsed.TotalSeconds
        $built = (& docker image inspect $tag | ConvertFrom-Json)[0]
        if ($LASTEXITCODE -ne 0) { throw "Cannot inspect built image: $currentFlavor" }
        $original = (& docker image inspect $base.image | ConvertFrom-Json)[0]
        if ($LASTEXITCODE -ne 0) { throw "Cannot inspect base image: $currentFlavor" }
        foreach ($property in @('Entrypoint', 'Cmd', 'Healthcheck')) {
            $builtProperty = $built.Config.PSObject.Properties[$property]
            $originalProperty = $original.Config.PSObject.Properties[$property]
            $builtValue = if ($null -eq $builtProperty) { $null } else { $builtProperty.Value }
            $originalValue = if ($null -eq $originalProperty) { $null } else { $originalProperty.Value }
            if (($builtValue | ConvertTo-Json -Depth 5 -Compress) -ne ($originalValue | ConvertTo-Json -Depth 5 -Compress)) { throw "Upstream $property changed: $currentFlavor" }
        }
        if ($built.Config.Labels.'io.coralbridge.adapter.sha256' -ne $adapterHash -or $built.Config.Labels.'io.coralbridge.frigate.revision' -ne $base.source_commit) { throw 'Image provenance label mismatch.' }
        $results += [pscustomobject]@{
            flavor = $currentFlavor; tag = $tag; image_id = $built.Id
            base_image = $base.image; frigate_revision = $base.source_commit
            adapter_sha256 = $adapterHash; adapter_files = $fileHashes
            dockerfile_sha256 = $dockerfileHash; bytes = $built.Size
            build_seconds = $buildSeconds; upstream_startup_and_health_preserved = $true
        }
        Write-Host "$currentFlavor built: $($built.Id)"
    }
}
finally {
    $resolved = [IO.Path]::GetFullPath($context)
    if ($resolved.StartsWith($temporaryRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -and [IO.Path]::GetFileName($resolved).StartsWith('coralbridge-build-') -and (Test-Path -LiteralPath $resolved)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
if ($OutputPath) {
    @{ built_at = (Get-Date -Format o); images = $results } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutputPath -Encoding utf8
}
$results
