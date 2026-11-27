$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$outputPath = Join-Path (Split-Path $PSScriptRoot -Parent) 'hash-plus.exe'
$iconPath = Join-Path $PSScriptRoot 'hash-plus.ico'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /langversion:5 /codepage:65001 /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll "/win32icon:$iconPath" "/out:$outputPath" (Join-Path $PSScriptRoot 'HashPlus.cs')
if ($LASTEXITCODE -ne 0)
{
    throw '编译失败。'
}
Write-Output "编译成功：$outputPath"
