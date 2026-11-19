[CmdletBinding()]
param(
    [string] $Dotnet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$launcher = Join-Path $PSScriptRoot 'ZenithLauncher'
$staging = Join-Path ([IO.Path]::GetTempPath()) ('zenith-launcher-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging | Out-Null

try {
    & $Dotnet publish $launcher -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
    if ($LASTEXITCODE -ne 0) { throw 'Zenith launcher publish failed.' }

    $output = Join-Path $launcher 'bin/Release/net8.0-windows/win-x64'
    $files = @(
        (Join-Path $output 'publish/ZenithLauncher.exe')
        (Join-Path $launcher 'README.txt')
        (Join-Path $PSScriptRoot '../LICENSE')
    )
    $bundle = Join-Path $staging 'ZenithLauncher-win-x64.zip'
    Compress-Archive -LiteralPath $files -DestinationPath $bundle
    Move-Item -LiteralPath $bundle -Destination $output -Force
    Write-Output (Join-Path $output 'ZenithLauncher-win-x64.zip')
}
finally {
    $resolvedStaging = (Resolve-Path -LiteralPath $staging -ErrorAction SilentlyContinue).ProviderPath
    if ($resolvedStaging -and $resolvedStaging -eq [IO.Path]::GetFullPath($staging)) {
        Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
    }
}
