param(
    [Parameter(Mandatory = $true)][string]$Node,
    [Parameter(Mandatory = $true)][string]$User,
    [Parameter(Mandatory = $true)][string]$Log
)
# Elevated half of the PC Drop installer: firewall rule + logon task.
$ErrorActionPreference = 'Stop'
Start-Transcript -Path $Log -Force | Out-Null
try {
    $here = $PSScriptRoot
    $conhost = Join-Path $env:windir 'System32\conhost.exe'

    # Port 8765 for node.exe, only from Tailscale (100.64.0.0/10) and the local subnet.
    Get-NetFirewallRule -DisplayName 'PC Drop' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -DisplayName 'PC Drop' `
        -Description 'PC Drop: recibir archivos del iPhone (solo Tailscale y red local)' `
        -Direction Inbound -Action Allow -Protocol TCP -LocalPort 8765 `
        -RemoteAddress @('100.64.0.0/10', 'LocalSubnet') -Program $Node -Profile Any | Out-Null

    # Receiver at logon, hidden (conhost --headless), restarted if it ever dies.
    $action = New-ScheduledTaskAction -Execute $conhost `
        -Argument "--headless `"$Node`" `"$(Join-Path $here 'server.js')`"" -WorkingDirectory $here
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $User
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) `
        -StartWhenAvailable -MultipleInstances IgnoreNew
    $principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Limited
    Register-ScheduledTask -TaskName 'PC Drop' -Description 'Receptor de PC Drop (archivos desde el iPhone)' `
        -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null
    Start-ScheduledTask -TaskName 'PC Drop'
    'OK'
} catch {
    "ERROR: $($_.Exception.Message)"
} finally {
    Stop-Transcript | Out-Null
}
