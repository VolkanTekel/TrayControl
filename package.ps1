$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet publish TrayControl.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
    $exe = 'bin/Release/net10.0-windows10.0.19041.0/win-x64/publish/TrayControl.exe'
    New-Item -ItemType Directory -Path dist -Force | Out-Null
    $name = 'TrayControl-win-x64.zip'
    Compress-Archive -LiteralPath $exe,'install.ps1','uninstall.ps1' -DestinationPath "dist/$name" -Force
    $hash = (Get-FileHash "dist/$name" -Algorithm SHA256).Hash
    "$hash  $name" | Set-Content "dist/$name.sha256" -Encoding ascii
} finally {
    Pop-Location
}
