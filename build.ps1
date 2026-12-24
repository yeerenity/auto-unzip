$distDir = Join-Path $PSScriptRoot 'dist'
if (-not (Test-Path $distDir)) {
    New-Item -ItemType Directory -Force -Path $distDir | Out-Null
}
$outExe = Join-Path $distDir 'auto_unzip.exe'

& 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe' `
    /nologo `
    /target:winexe `
    /optimize+ `
    /utf8output `
    /r:System.dll `
    /r:System.Core.dll `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /out:$outExe `
    "$PSScriptRoot\AutoUnzip.cs"

if ($LASTEXITCODE -eq 0) {
    Write-Host "Build succeeded: $outExe"
}
