$ErrorActionPreference = 'Stop'
$publishExe = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows10.0.19041.0\win-x64\publish\TrayControl.exe'
if (-not (Test-Path -LiteralPath $publishExe -PathType Leaf)) {
    $publishExe = Join-Path $PSScriptRoot 'TrayControl.exe'
}
if (-not (Test-Path -LiteralPath $publishExe -PathType Leaf)) {
    throw "Yayınlanmış TrayControl.exe bulunamadı: $publishExe`nÖnce dotnet publish çalıştırın."
}

$installDir = Join-Path $env:LOCALAPPDATA 'TrayControl'
$installedExe = Join-Path $installDir 'TrayControl.exe'
$shutdownEventName = "Local\TrayControl-$env:USERNAME-Shutdown"

# Ask an updated instance to exit through its app shutdown path. Older builds
# get a normal window-close request; if they remain alive, do not overwrite.
foreach ($process in @(Get-Process -Name 'TrayControl' -ErrorAction SilentlyContinue)) {
    $signaled = $false
    try {
        $signal = [System.Threading.EventWaitHandle]::OpenExisting($shutdownEventName)
        try { $signaled = $signal.Set() }
        finally { $signal.Dispose() }
    }
    catch [System.Threading.WaitHandleCannotBeOpenedException] { }

    if ($signaled) { $process.WaitForExit(8000) }
    $process.Refresh()
    if (-not $process.HasExited) {
        [void]$process.CloseMainWindow()
        [void]$process.WaitForExit(3000)
        $process.Refresh()
    }
    if (-not $process.HasExited) {
        throw "TrayControl (PID $($process.Id)) güvenli biçimde kapanmadı. Dosyalar değiştirilmedi; tepsi menüsünden Çıkış yapıp yeniden deneyin."
    }
}

$desktop = [Environment]::GetFolderPath('Desktop')
$shortcutPath = Join-Path $desktop 'TrayControl.lnk'
$runPath = 'Software\Microsoft\Windows\CurrentVersion\Run'
$runCommand = '"%LocalAppData%\TrayControl\TrayControl.exe" --minimized'

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
Copy-Item -LiteralPath $publishExe -Destination $installedExe -Force
$wsh = New-Object -ComObject WScript.Shell
$shortcut = $wsh.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $installedExe
$shortcut.WorkingDirectory = $installDir
$shortcut.IconLocation = '%LocalAppData%\TrayControl\TrayControl.exe,0'
$shortcut.Save()

try {
    Add-Type -Namespace TrayControlInstall -Name ShellNotify -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
public static extern void SHChangeNotify(uint wEventId, uint uFlags, System.IntPtr dwItem1, System.IntPtr dwItem2);
'@ -ErrorAction SilentlyContinue
    [TrayControlInstall.ShellNotify]::SHChangeNotify(0x08000000, 0x0000, [IntPtr]::Zero, [IntPtr]::Zero)
} catch { }

$key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($runPath, $true)
try { $key.SetValue('TrayControl', $runCommand, [Microsoft.Win32.RegistryValueKind]::ExpandString) }
finally { $key.Dispose() }

if (-not (Test-Path -LiteralPath $installedExe -PathType Leaf)) { throw 'Kurulum doğrulanamadı: exe yok.' }
if (-not (Test-Path -LiteralPath $shortcutPath -PathType Leaf)) { throw 'Kurulum doğrulanamadı: masaüstü kısayolu yok.' }
$checkKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($runPath, $false)
try {
    $actualCommand = $checkKey.GetValue('TrayControl', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    $actualKind = $checkKey.GetValueKind('TrayControl')
    if ($actualCommand -ne $runCommand -or $actualKind -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) { throw 'Kurulum doğrulanamadı: Run kaydı beklenen biçimde değil.' }
}
finally { if ($checkKey) { $checkKey.Dispose() } }
$checkShortcut = $wsh.CreateShortcut($shortcutPath)
if ($checkShortcut.TargetPath -ne $installedExe) { throw 'Kurulum doğrulanamadı: kısayol hedefi uyuşmuyor.' }
Write-Output "Kurulum başarılı: $installedExe"
Write-Output "Masaüstü kısayolu: $shortcutPath"
Write-Output "HKCU Run: $actualCommand [$actualKind]"
