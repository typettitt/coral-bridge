[CmdletBinding()]
param([string]$OutputPath)

$ErrorActionPreference = 'Stop'
$lock = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'base-images.lock.json') -Raw | ConvertFrom-Json
$probePath = Join-Path $PSScriptRoot 'smoke/config_probe.py'
$builds = @(& (Join-Path $PSScriptRoot 'build-images.ps1'))
$results = @()
foreach ($flavor in @('stable', 'stable-no-deepstack', 'development')) {
    $base = if ($flavor -eq 'development') { $lock.development } else { $lock.stable }
    $build = $builds | Where-Object flavor -eq $flavor
    $tag = $build.tag
    $exampleName = if ($flavor -eq 'development') { 'development.yml' } else { 'stable.yml' }
    $examplePath = Join-Path $PSScriptRoot ('examples/' + $exampleName)
    $name = 'coralbridge-config-' + $flavor + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    try {
        $output = & docker run --rm --network none --name $name --tmpfs /config --tmpfs /tmp/cache --mount ('type=bind,source=' + $probePath + ',target=/check/config_probe.py,readonly') --mount ('type=bind,source=' + $examplePath + ',target=/check/example.yml,readonly') --workdir /opt/frigate --env PYTHONPATH=/opt/frigate --entrypoint python3 $tag /check/config_probe.py $flavor /check/example.yml
        if ($LASTEXITCODE -ne 0) { throw "Configuration smoke failed: $flavor" }
        $result = ($output | Where-Object { $_.StartsWith('{') }) | ConvertFrom-Json
        if ($result.status -ne 'PASS' -or $result.version -ne $base.version) { throw "Unexpected result/version: $flavor" }
        foreach ($property in $base.source_hashes.PSObject.Properties) {
            if ($result.source_hashes.($property.Name) -ne $property.Value) { throw "Upstream source mismatch: $($property.Name)" }
        }
        foreach ($relative in $build.adapter_files.Keys) {
            if ($result.adapter_files.$relative -ne $build.adapter_files[$relative]) { throw "Adapter file mismatch: $relative" }
        }
        $result | Add-Member NoteProperty base_image $base.image
        $result | Add-Member NoteProperty build_seconds $build.build_seconds
        $result | Add-Member NoteProperty adapter_sha256 $build.adapter_sha256
        $result | Add-Member NoteProperty image_id (& docker image inspect $tag --format '{{.Id}}')
        $results += $result
        Write-Host "$flavor PASS: $($result.version)"
    }
    finally {
        # Only this uniquely named disposable test container is eligible for cleanup.
        $remaining = & docker ps -aq --filter ('name=^/' + $name + '$')
        if ($remaining) { & docker rm -f $name | Out-Null }
    }
}
$report = @{ checked_at = (Get-Date -Format o); matrix = $results }
if ($OutputPath) { $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $OutputPath -Encoding utf8 }
$report | ConvertTo-Json -Depth 10
