[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $OutputDirectory,
    [string] $ModArchive = (Join-Path $PSScriptRoot 'ZenithClientMod/bin/Release/net6.0/win-x64/ZenithClientMod-win-x64.zip')
)

$ErrorActionPreference = 'Stop'
$archive = Get-Item -LiteralPath $ModArchive
if ($archive -isnot [IO.FileInfo] -or $archive.Length -le 0 -or $archive.Length -gt 64MB) {
    throw 'Select a built ZenithClientMod-win-x64.zip of up to 64 MiB.'
}

$directory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[IO.Directory]::CreateDirectory($directory) | Out-Null
$sha256 = (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
$payload = Join-Path $directory "$sha256.zip"
$manifest = Join-Path $directory 'latest.json'
$temporary = Join-Path $directory ('.release-' + [guid]::NewGuid().ToString('N'))

try {
    if (![IO.File]::Exists($payload)) {
        [IO.File]::Copy($archive.FullName, $temporary)
        if ((Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash -ne $sha256) {
            throw 'The source archive changed while publishing. Build it again and retry.'
        }
        [IO.File]::Move($temporary, $payload)
    } elseif ((Get-FileHash -LiteralPath $payload -Algorithm SHA256).Hash -ne $sha256) {
        throw "A file at $payload already exists with a different checksum."
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($payload)
    try {
        $entry = $zip.GetEntry('ZenithClientMod.dll')
        if (!$entry -or $entry.Length -le 0 -or $entry.Length -gt 16MB) {
            throw 'The release archive needs a valid ZenithClientMod.dll.'
        }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $temporary)
        $assembly = [Reflection.AssemblyName]::GetAssemblyName($temporary)
        if ($assembly.Name -ne 'ZenithClientMod') { throw 'Unexpected mod assembly name.' }
    }
    finally {
        $zip.Dispose()
        [IO.File]::Delete($temporary)
    }

    $json = @{ size = (Get-Item -LiteralPath $payload).Length; sha256 = $sha256; assemblyMajor = $assembly.Version.Major } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($temporary, $json)
    if ([IO.File]::Exists($manifest)) {
        [IO.File]::Replace($temporary, $manifest, [NullString]::Value)
    } else {
        [IO.File]::Move($temporary, $manifest)
    }
    Write-Output $payload, $manifest
}
finally {
    [IO.File]::Delete($temporary)
}
