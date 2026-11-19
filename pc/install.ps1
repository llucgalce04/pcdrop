# PC Drop installer (run as the normal user).
# 1) config.json with a random token  2) notification identity  3) pcdrop:// handler
# 4) elevated step: firewall rule + logon task (one UAC prompt)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$node = (Get-Command node).Source
$conhost = Join-Path $env:windir 'System32\conhost.exe'

# 1. Config (kept if it already exists so the iPhone app keeps working)
$configPath = Join-Path $here 'config.json'
if (-not (Test-Path $configPath)) {
    $bytes = New-Object byte[] 24
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $token = -join ($bytes | ForEach-Object { $_.ToString('x2') })
    $cfg = [ordered]@{
        name    = 'PC de Lluc'
        port    = 8765
        saveDir = (Join-Path $env:USERPROFILE 'Downloads\PC Drop')
        token   = $token
    }
    [IO.File]::WriteAllText($configPath, ($cfg | ConvertTo-Json))   # UTF-8 without BOM
    'config.json creado'
}

# 1b. Overlay notifier (top-left cards), compiled with the C# compiler built into Windows
& (Join-Path $here 'build-notifier.ps1')

# 1c. Explorer: Enviar a > iPhone (PC Drop)
& (Join-Path $here 'install-sendto.ps1')

# 2. Notification identity ("PC Drop" with its icon in toasts and in Settings > Notifications)
$aumid = 'HKCU:\Software\Classes\AppUserModelId\LlucG.PCDrop'
New-Item -Path $aumid -Force | Out-Null
Set-ItemProperty -Path $aumid -Name DisplayName -Value 'PC Drop'
Set-ItemProperty -Path $aumid -Name IconUri -Value (Join-Path $here 'icon.png')
New-ItemProperty -Path $aumid -Name ShowInSettings -Value 1 -PropertyType DWord -Force | Out-Null
'Identidad de notificaciones registrada'

# 3. pcdrop:// handler used by the notification buttons (Abrir / Mostrar en carpeta)
$proto = 'HKCU:\Software\Classes\pcdrop'
New-Item -Path "$proto\shell\open\command" -Force | Out-Null
Set-ItemProperty -Path $proto -Name '(default)' -Value 'URL:PC Drop'
New-ItemProperty -Path $proto -Name 'URL Protocol' -Value '' -PropertyType String -Force | Out-Null
Set-ItemProperty -Path "$proto\shell\open\command" -Name '(default)' `
    -Value "`"$conhost`" --headless `"$node`" `"$(Join-Path $here 'open.js')`" `"%1`""
'Protocolo pcdrop:// registrado'

# 4. Elevated part
$log = Join-Path $here 'install-admin.log'
$user = "$env:USERDOMAIN\$env:USERNAME"
$adminArgs = "-NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $here 'install-admin.ps1')`" -Node `"$node`" -User `"$user`" -Log `"$log`""
Start-Process powershell.exe -Verb RunAs -Wait -WindowStyle Hidden -ArgumentList $adminArgs
Get-Content $log | Where-Object { $_ -match '^(OK|ERROR)' }
