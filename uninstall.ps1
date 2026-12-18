$ErrorActionPreference = 'Stop'
$installDir = Join-Path $env:LOCALAPPDATA 'TrayControl'
$installedExe = Join-Path $installDir 'TrayControl.exe'
$desktop = [Environment]::GetFolderPath('Desktop')
$shortcutPath = Join-Path $desktop 'TrayControl.lnk'
$runPath = 'Software\Microsoft\Windows\CurrentVersion\Run'

if (Get-Process -Name TrayControl -ErrorAction SilentlyContinue) {
    throw 'Önce bildirim alanındaki TrayControl simgesine sağ tıklayıp Çıkış seçeneğini kullanın.'
}
$key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($runPath, $true)
if ($key) {
    try { $key.DeleteValue('TrayControl', $false) }
    finally { $key.Dispose() }
}
if (Test-Path -LiteralPath $shortcutPath) { Remove-Item -LiteralPath $shortcutPath -Force }
if (Test-Path -LiteralPath $installedExe) { Remove-Item -LiteralPath $installedExe -Force }
if (Test-Path -LiteralPath $installDir -PathType Container) {
    if (@(Get-ChildItem -LiteralPath $installDir -Force).Count -eq 0) { Remove-Item -LiteralPath $installDir -Force }
}
Write-Output 'TrayControl kullanıcı hesabından kaldırıldı.'
