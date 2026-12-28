# Makes sure $Out holds a complete scrcpy. Order: already there, a copy in one of the -From folders,
# a scrcpy-win64-*.zip next to this script, then a download (3 tries). Exits with 1 if files are still missing.
param([Parameter(Mandatory=$true)][string]$Out, [string[]]$From = @())
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
# the version that is downloaded; to update, change both lines using SHA256SUMS.txt from the scrcpy release
$version = 'v5.2'
$sha256 = 'f5f70ed1f7fa09577f1b6d79743623bfd52f325c5e4d3c37eec6771d8234e0fa'
$need = 'scrcpy.exe', 'scrcpy-server', 'adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll'

function Missing($dir) { $need | Where-Object { -not (Test-Path -LiteralPath (Join-Path $dir $_) -PathType Leaf) } }

# copies the folder that holds scrcpy.exe, even if the zip was extracted one level too deep
function CopyFrom($dir) {
    if (-not (Test-Path -LiteralPath $dir)) { return }
    $exe = Get-ChildItem -LiteralPath $dir -Filter scrcpy.exe -Recurse -File | Select-Object -First 1
    if (-not $exe -or (Missing $exe.DirectoryName)) { return }
    New-Item $Out -ItemType Directory -Force | Out-Null
    Get-ChildItem -LiteralPath $exe.DirectoryName | Copy-Item -Destination $Out -Recurse -Force
}

function Unpack($zip) {
    $tmp = Join-Path $env:TEMP ('zlink_scrcpy_' + [guid]::NewGuid().ToString('N'))
    try { Expand-Archive -LiteralPath $zip -DestinationPath $tmp -Force; CopyFrom $tmp }
    finally { if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force } }
}

try {
    if (-not (Missing $Out)) { exit 0 }

    foreach ($dir in @($Out) + $From) {
        try { CopyFrom $dir } catch { Write-Host "Could not copy from ${dir}: $($_.Exception.Message)" }
        if (-not (Missing $Out)) { Write-Host 'scrcpy ready.'; exit 0 }
    }

    foreach ($zip in Get-ChildItem -LiteralPath $PSScriptRoot -Filter 'scrcpy-win64-*.zip' -File | Sort-Object LastWriteTime -Descending) {
        try { Unpack $zip.FullName } catch { Write-Host "Could not open $($zip.Name): $($_.Exception.Message)" }
        if (-not (Missing $Out)) { Write-Host 'scrcpy ready.'; exit 0 }
    }

    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    foreach ($try in 1..3) {
        $zip = $null
        try {
            $name = "scrcpy-win64-$version.zip"
            $zip = Join-Path $env:TEMP $name
            Write-Host "Downloading $name, try $try of 3 ..."
            Invoke-WebRequest "https://github.com/Genymobile/scrcpy/releases/download/$version/$name" -OutFile $zip -UseBasicParsing
            if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $sha256) { throw "Unexpected contents in $name" }
            Unpack $zip
        }
        catch { Write-Host "Download failed: $($_.Exception.Message)" }
        finally { if ($zip -and (Test-Path $zip)) { Remove-Item $zip -Force } }
        if (-not (Missing $Out)) { Write-Host 'scrcpy ready.'; exit 0 }
        if ($try -lt 3) { Start-Sleep -Seconds 5 }
    }
}
catch { Write-Host $_.Exception.Message }

Write-Host "scrcpy is incomplete in $Out. Missing: $((Missing $Out) -join ', ')"
exit 1
