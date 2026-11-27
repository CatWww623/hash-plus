$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$testExe = Join-Path $PSScriptRoot 'verify.exe'
$source = Join-Path (Split-Path $PSScriptRoot -Parent) 'src\HashPlus.cs'
& $compiler /nologo /target:exe /main:Verify /platform:x64 /optimize+ /langversion:5 /codepage:65001 /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll "/out:$testExe" $source (Join-Path $PSScriptRoot 'Verify.cs')
if ($LASTEXITCODE -ne 0)
{
    throw '测试程序编译失败。'
}
& $testExe (Join-Path $PSScriptRoot 'artifacts')
if ($LASTEXITCODE -ne 0)
{
    throw '验证失败。'
}
