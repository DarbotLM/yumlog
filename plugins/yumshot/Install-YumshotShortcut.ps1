[CmdletBinding()]
param([string]$Hotkey = 'CTRL+ALT+Y', [ValidateSet('automatic','current','new','files')][string]$Destination = 'automatic')
$ErrorActionPreference = 'Stop'
$exe = (Get-Command yumshot-desktop.exe -CommandType Application).Source
$menu = [Environment]::GetFolderPath('Programs')
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut((Join-Path $menu 'Yumshot.lnk'))
$link.TargetPath = $exe
$link.Arguments = "--destination $Destination"
$link.Description = 'Review the frontmost window for chat'
$link.Hotkey = $Hotkey
$link.Save()
Write-Output "Yumshot shortcut saved under $menu with hotkey $Hotkey."
