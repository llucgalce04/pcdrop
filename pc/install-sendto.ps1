# Adds "Enviar a > iPhone (PC Drop)" to Explorer (right-click > Mostrar mas opciones > Enviar a).
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$node = (Get-Command node).Source

# icon.ico = the PNG icon wrapped in an ICO container (Windows Vista+ reads PNG inside ICO)
$png = [IO.File]::ReadAllBytes((Join-Path $here 'icon.png'))
$ms = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $ms
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]1)          # header: icon, 1 image
$w.Write([byte]0); $w.Write([byte]0); $w.Write([byte]0); $w.Write([byte]0) # 256x256, no palette
$w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$png.Length); $w.Write([uint32]22)
$w.Write($png)
[IO.File]::WriteAllBytes((Join-Path $here 'icon.ico'), $ms.ToArray())

$sendTo = [Environment]::GetFolderPath('SendTo')
$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut((Join-Path $sendTo 'iPhone (PC Drop).lnk'))
$lnk.TargetPath = Join-Path $env:windir 'System32\conhost.exe'
$lnk.Arguments = "--headless `"$node`" `"$(Join-Path $here 'send.js')`""
$lnk.WorkingDirectory = $here
$lnk.IconLocation = "$(Join-Path $here 'icon.ico'),0"
$lnk.Description = 'Enviar al iPhone con PC Drop'
$lnk.Save()
"Enviar a > iPhone (PC Drop) creado"

# Start menu: "PC Drop" opens a file picker and sends the chosen files to the iPhone.
$programs = Join-Path ([Environment]::GetFolderPath('StartMenu')) 'Programs'
$start = $shell.CreateShortcut((Join-Path $programs 'PC Drop.lnk'))
$start.TargetPath = Join-Path $here 'notifier.exe'
$start.Arguments = '--send'
$start.WorkingDirectory = $here
$start.IconLocation = "$(Join-Path $here 'icon.ico'),0"
$start.Description = 'Enviar archivos al iPhone'
$start.Save()
"Inicio > PC Drop creado"
