param([Parameter(Mandatory = $true)][string]$Data)
# Shows a PC Drop notification. $Data is base64 JSON: { title, body, launch?, actions?: [{ label, uri }] }
$ErrorActionPreference = 'Stop'

$json = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Data))
$d = $json | ConvertFrom-Json

[void][Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
[void][Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]

function Esc([string]$s) { [Security.SecurityElement]::Escape($s) }

$launch = ''
if ($d.launch) { $launch = " activationType=`"protocol`" launch=`"$(Esc $d.launch)`"" }
if ($d.scenario) { $launch += " scenario=`"$(Esc $d.scenario)`"" }

$actions = ''
if ($d.actions) {
    $items = foreach ($a in $d.actions) {
        "<action content=`"$(Esc $a.label)`" activationType=`"protocol`" arguments=`"$(Esc $a.uri)`"/>"
    }
    $actions = "<actions>$($items -join '')</actions>"
}

$xml = "<toast$launch><visual><binding template=`"ToastGeneric`"><text>$(Esc $d.title)</text><text>$(Esc $d.body)</text></binding></visual>$actions</toast>"

$doc = New-Object Windows.Data.Xml.Dom.XmlDocument
$doc.LoadXml($xml)
$toast = [Windows.UI.Notifications.ToastNotification]::new($doc)
[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('LlucG.PCDrop').Show($toast)
