#Requires -Version 7.0
<#
.SYNOPSIS
Build and verify Windows x64 NativeAOT portable packages. Run from the repository root.
#>
param(
    [string]$GitBash = (Join-Path $env:ProgramFiles 'Git/bin/bash.exe'),
    [string]$SevenZip = (Join-Path $env:ProgramFiles '7-Zip/7z.exe')
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if (-not $IsWindows) { throw 'Build the win-x64 packages on Windows.' }
foreach ($tool in @($GitBash, $SevenZip)) {
    if (-not (Test-Path -LiteralPath $tool -PathType Leaf)) { throw "Missing executable $tool" }
}

function Invoke-NovelistArchiveTool([string[]]$Arguments) {
    & $SevenZip @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7-Zip exited with code $LASTEXITCODE." }
}

function Test-NovelistPortable([string]$Directory) {
    $app = Start-Process -FilePath (Join-Path $Directory 'novelist.exe') -WorkingDirectory $Directory -ArgumentList '--smoke-test','--software' -WindowStyle Hidden -PassThru
    try {
        if (-not $app.WaitForExit(90000)) {
            $app.Kill($true)
            $app.WaitForExit()
            throw 'NativeAOT smoke test timed out.'
        }
        if ($app.ExitCode -ne 0) { throw "NativeAOT smoke test exited with code $($app.ExitCode)." }
    }
    finally { $app.Dispose() }
}

function Get-NovelistFileHashes([string]$Directory) {
    Get-ChildItem -LiteralPath $Directory -Recurse -File -Force | ForEach-Object {
        $relative = [IO.Path]::GetRelativePath($Directory, $_.FullName)
        $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        "$hash $relative"
    }
}

$dist = New-Item -Path (Join-Path $repo 'build/dist') -ItemType Directory -Force
$tmp = New-Item -Path (Join-Path $repo 'build/tmp') -ItemType Directory -Force
$name = 'portable-' + [Guid]::NewGuid().ToString('N')
$work = New-Item -Path (Join-Path $tmp.FullName $name) -ItemType Directory
try {
    # Use a separate publish directory so that packaging never alters the standard release.
    $overrides = @{
        CONFIGURATION = 'Release'
        NATIVE_AOT = '1'
        BUNDLE_BGE_SMALL = '1'
        PUBLISH_DIR = "build/tmp/$name/full"
        OptimizationPreference = 'Size'
        IlcDehydrate = 'false'
        IlcFoldIdenticalMethodBodies = 'true'
    }
    $previous = @{}
    Push-Location -LiteralPath $repo
    try {
        foreach ($key in $overrides.Keys) {
            $previous[$key] = [Environment]::GetEnvironmentVariable($key)
            [Environment]::SetEnvironmentVariable($key, $overrides[$key])
        }
        & $GitBash scripts/novelist-publish.sh win-x64
        if ($LASTEXITCODE -ne 0) { throw "NativeAOT publish exited with code $LASTEXITCODE." }
    }
    finally {
        foreach ($key in $previous.Keys) {
            [Environment]::SetEnvironmentVariable($key, $previous[$key])
        }
        Pop-Location
    }

    $full = Join-Path $work.FullName 'full'
    $core = Join-Path $work.FullName 'core'
    $runtime = Join-Path $work.FullName 'onnx-runtime'
    $model = Join-Path $work.FullName 'bge-small-zh'
    $restored = Join-Path $work.FullName 'restored'
    foreach ($required in 'novelist.exe','onnxruntime.dll','e_sqlite3.dll','vec0.dll','runtime/models/model.onnx','runtime/models/vocab.txt','runtime/models/bge-small-LICENSE.txt') {
        if (-not (Test-Path -LiteralPath (Join-Path $full $required) -PathType Leaf)) { throw "Missing $required" }
    }
    foreach ($file in Get-ChildItem -LiteralPath $full -File -Recurse -Force) {
        $relative = [IO.Path]::GetRelativePath($full, $file.FullName)
        $part = if ($relative -match '^runtime[\\/]models[\\/]') { $model }
            elseif ($relative -match '^(onnxruntime[^\\/]*\.dll|runtime[\\/]onnx[\\/].+)$') { $runtime }
            else { $core }
        $destination = Join-Path $part $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $destination
    }

    $archives = @{}
    foreach ($part in 'core','onnx-runtime','bge-small-zh','full') {
        $archive = Join-Path $work.FullName "novelist-win-x64-aot-$part.7z"
        Push-Location -LiteralPath (Join-Path $work.FullName $part)
        try { Invoke-NovelistArchiveTool @('a','-mx=9','-m0=lzma2','-ms=on',$archive,'*') }
        finally { Pop-Location }
        $archives[$part] = $archive
    }

    Invoke-NovelistArchiveTool @('t',$archives['full'])
    Invoke-NovelistArchiveTool @('x',"-o$restored",$archives['core'])
    Test-NovelistPortable $restored
    Invoke-NovelistArchiveTool @('x','-aos',"-o$restored",$archives['onnx-runtime'])
    Invoke-NovelistArchiveTool @('x','-aos',"-o$restored",$archives['bge-small-zh'])
    if (Compare-Object (Get-NovelistFileHashes $full) (Get-NovelistFileHashes $restored)) {
        throw 'Reassembled files differ from the full publish.'
    }
    Test-NovelistPortable $restored
    foreach ($archive in $archives.Values) {
        Copy-Item -LiteralPath $archive -Destination $dist.FullName -Force
        Get-Item -LiteralPath (Join-Path $dist.FullName ([IO.Path]::GetFileName($archive))) | Select-Object Name,Length
    }
}
finally {
    $resolved = (Resolve-Path -LiteralPath $work.FullName).Path
    if ($resolved -eq (Join-Path $tmp.FullName $name) -and (Split-Path -Leaf $resolved) -eq $name) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
