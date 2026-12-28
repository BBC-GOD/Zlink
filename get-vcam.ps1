param([string]$Out)
# Downloads the Unity Capture camera filter (MIT, github.com/schellingb/UnityCapture) and checks the files.
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$base = 'https://raw.githubusercontent.com/schellingb/UnityCapture/3ed54c325e0ad71afcf4f246c07e5e17b3d7f2d2/Install'
$files = @{
  'UnityCaptureFilter32.dll' = 'aa3ebdf03dea7f3aab3dd7b724751f49ed71672256b57c6a19aa6809cabf30ba'
  'UnityCaptureFilter64.dll' = '72812f5363d8ecb45632253f8c8c888844b1b62e27616f3c8cc21064ccde25e5'
}
New-Item -ItemType Directory -Force -Path $Out | Out-Null
foreach ($name in $files.Keys) {
  $path = Join-Path $Out $name
  Invoke-WebRequest "$base/$name" -OutFile $path -UseBasicParsing
  if ((Get-FileHash $path -Algorithm SHA256).Hash -ne $files[$name]) { Remove-Item $path; throw "Unexpected contents in $name" }
}
Write-Host 'camera driver ready.'
