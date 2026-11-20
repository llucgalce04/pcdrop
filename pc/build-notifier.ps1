# Compiles notifier.cs with the C# compiler that ships with Windows (.NET Framework 4.x).
# -Out lets you build a test copy while the running notifier.exe is locked.
param([string]$Out = (Join-Path $PSScriptRoot 'notifier.exe'))
$ErrorActionPreference = 'Stop'
$fw = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $fw 'WPF'
& (Join-Path $fw 'csc.exe') /nologo /target:winexe /optimize+ /codepage:65001 /out:$Out `
    /r:"$wpf\PresentationCore.dll" /r:"$wpf\PresentationFramework.dll" /r:"$wpf\WindowsBase.dll" `
    /r:"$fw\System.Xaml.dll" /r:"$fw\System.Web.Extensions.dll" `
    /r:"$fw\System.Windows.Forms.dll" /r:"$fw\System.Drawing.dll" `
    (Join-Path $PSScriptRoot 'notifier.cs')
if ($LASTEXITCODE -ne 0) { throw "csc fallo ($LASTEXITCODE)" }
"notifier.exe compilado"
