param(
    [Parameter(Mandatory)] [string]$PackagePath,
    [Parameter(Mandatory)] [string]$NativeExecutablePath
)

$ErrorActionPreference = 'Stop'
$nativeHash = (Get-FileHash -LiteralPath $NativeExecutablePath).Hash
$package = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PackagePath).ProviderPath)
try {
    $app = $package.GetEntry('Traysky.exe')
    if (-not $app) {
        throw 'Traysky.exe is missing from the MSIX.'
    }

    $stream = $app.Open()
    try {
        if ((Get-FileHash -InputStream $stream).Hash -ne $nativeHash) {
            throw 'The packaged Traysky.exe does not match the Native AOT linker output.'
        }
    } finally {
        $stream.Dispose()
    }

    foreach ($entry in $package.Entries) {
        if ($entry.Name -match '^(coreclr|clrjit|hostfxr|hostpolicy)\.dll$|\.(deps|runtimeconfig)\.json$') {
            throw "Unexpected JIT runtime payload: $($entry.FullName)"
        }
        if ($entry.Name -notmatch '\.(dll|exe)$') {
            continue
        }

        $stream = $entry.Open()
        $image = [IO.MemoryStream]::new()
        try {
            $stream.CopyTo($image)
            $image.Position = 0
            $pe = [System.Reflection.PortableExecutable.PEReader]::new($image)
            try {
                if ($pe.HasMetadata) {
                    throw "Unexpected managed binary: $($entry.FullName)"
                }
            } finally {
                $pe.Dispose()
            }
        } finally {
            $image.Dispose()
            $stream.Dispose()
        }
    }
    Write-Output "Verified Native AOT payload in $PackagePath."
} finally {
    $package.Dispose()
}
