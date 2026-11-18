[CmdletBinding()]
param(
    [string] $Dotnet = 'dotnet',
    [string] $BepInExArchive
)

$ErrorActionPreference = 'Stop'
$launcher = Join-Path $PSScriptRoot 'ZenithLauncher'
$mod = Join-Path $PSScriptRoot 'ZenithClientMod'
$package = Get-Content -LiteralPath (Join-Path $launcher 'BepInExPackage.json') -Raw | ConvertFrom-Json
$staging = Join-Path ([IO.Path]::GetTempPath()) ('zenith-launcher-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging | Out-Null

try {
    if (!$BepInExArchive) {
        $BepInExArchive = Join-Path $staging 'bepinex.zip'
        Invoke-WebRequest -UseBasicParsing -Uri $package.Url -MaximumRedirection 0 -OutFile $BepInExArchive
    }
    $archive = Get-Item -LiteralPath $BepInExArchive
    if ($archive.Length -ne $package.Size -or (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256).Hash -ne $package.Sha256) {
        throw 'The BepInEx archive failed its size or checksum check.'
    }

    Expand-Archive -LiteralPath $archive.FullName -DestinationPath $staging
    $core = Join-Path $staging 'BepInEx/core'
    & $Dotnet build $mod -c Release "-p:BepInExCore=$core"
    if ($LASTEXITCODE -ne 0) { throw 'Zenith client mod build failed.' }

    $modArchive = Join-Path $mod 'bin/Release/net6.0/win-x64/ZenithClientMod-win-x64.zip'
    & $Dotnet publish $launcher -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true "-p:ZenithClientModArchive=$modArchive"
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
