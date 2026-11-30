#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $OutputRoot,
    [string] $SourceArchive,
    [string] $CompilerArchive
)

# Run from an x64 MSVC Developer PowerShell. Existing download archives may be reused.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$cl = (Get-Command cl.exe -CommandType Application).Source
if ($env:VSCMD_ARG_TGT_ARCH -ne 'x64') { throw 'Run from an x64 MSVC Developer PowerShell.' }

$commit = '79ddbc90334fc31edd438e68ccb0fe99b4e15aab'
$sourceHash = '506650f63f7a4a41237206083c8b3785a64daa94d4a896b3757d39581972f70b'
$compilerVersion = '1.26.0'
$compilerHash = 'cffe9904d32260994fa264f8fca60eac7be9f8995c122bacf456a1c66ac72987'
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$shim = Join-Path $PSScriptRoot 'Bc7Encoder.cpp'
if ((Test-Path -LiteralPath $OutputRoot) -and @(Get-ChildItem -LiteralPath $OutputRoot -Force).Count -gt 0) {
    throw "Output must be a new or empty directory: $OutputRoot"
}

$work = Join-Path $OutputRoot '.work'
$source = Join-Path $work 'src'
$compiler = Join-Path $work 'compiler'
New-Item -ItemType Directory -Path $source, $compiler -Force | Out-Null
if (-not $SourceArchive) {
    $SourceArchive = Join-Path $work 'source.tar.gz'
    Invoke-WebRequest "https://codeload.github.com/GameTechDev/ISPCTextureCompressor/tar.gz/$commit" -OutFile $SourceArchive
}
if (-not $CompilerArchive) {
    $CompilerArchive = Join-Path $work 'ispc.zip'
    Invoke-WebRequest "https://github.com/ispc/ispc/releases/download/v$compilerVersion/ispc-v$compilerVersion-windows.zip" -OutFile $CompilerArchive
}
if ((Get-FileHash -LiteralPath $SourceArchive -Algorithm SHA256).Hash -ne $sourceHash) { throw 'Unexpected compressor source archive hash.' }
if ((Get-FileHash -LiteralPath $CompilerArchive -Algorithm SHA256).Hash -ne $compilerHash) { throw 'Unexpected ISPC compiler archive hash.' }

& (Join-Path $env:SystemRoot 'System32/tar.exe') -xzf $SourceArchive -C $source --strip-components=1
if ($LASTEXITCODE -ne 0) { throw 'Compressor source extraction failed.' }
Expand-Archive -LiteralPath $CompilerArchive -DestinationPath $compiler
$ispc = Join-Path $compiler "ispc-v$compilerVersion-windows/bin/ispc.exe"
$code = Join-Path $source 'ispc_texcomp'
$dll = Join-Path $OutputRoot 's2modkit-bc7.dll'
$target = 'avx2-i32x8'
Push-Location -LiteralPath $work
try {
    & $ispc (Join-Path $code 'kernel.ispc') -O2 --arch=x86-64 "--target=$target" --opt=fast-math -o kernel.obj -h kernel_ispc.h
    if ($LASTEXITCODE -ne 0) { throw 'ISPC kernel compilation failed.' }
    & $cl /nologo /LD /O2 /MT "/I$work" "/I$code" $shim (Join-Path $code 'ispc_texcomp.cpp') kernel.obj /link "/OUT:$dll" /MACHINE:X64
    if ($LASTEXITCODE -ne 0) { throw 'BC7 library compilation failed.' }
}
finally {
    Pop-Location
}

$license = Get-Content -LiteralPath (Join-Path $source 'license.txt') -Raw
$license = "Copyright (c) 2016, Intel Corporation (kernel.ispc)`nCopyright (c) 2016-2019, Intel Corporation (ispc_texcomp.cpp and .h)`n`n$license"
Set-Content -LiteralPath (Join-Path $OutputRoot 's2modkit-bc7-LICENSE.txt') -Value $license -Encoding utf8
[ordered]@{
    name = 'ISPC Texture Compressor'
    commit = $commit
    sourceSha256 = $sourceHash
    compilerVersion = $compilerVersion
    compilerSha256 = $compilerHash
    msvcVersion = (Get-Item -LiteralPath $cl).VersionInfo.FileVersion
    target = $target
    license = 'MIT'
    shimSha256 = (Get-FileHash -LiteralPath $shim -Algorithm SHA256).Hash.ToLowerInvariant()
    binarySha256 = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash.ToLowerInvariant()
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputRoot 's2modkit-bc7.json') -Encoding utf8
Write-Output "BC7 encoder built: $dll"
