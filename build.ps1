param(
    [string]$VintageStoryPath = "$env:APPDATA/RiftLauncherGameVersions/1.22.7-optimum"
)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $sdk = if (Test-Path '.dotnet/dotnet.exe') { '.dotnet/dotnet.exe' } else { 'dotnet' }
    & $sdk build OkusHandbook.csproj -c Release "-p:VintageStoryPath=$VintageStoryPath"
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }

    $version = (Get-Content 'modinfo.json' -Raw | ConvertFrom-Json).version
    $null = New-Item -ItemType Directory -Force 'dist'
    $zip = "dist/okushandbook_$version.zip"
    Compress-Archive -LiteralPath 'modinfo.json', 'bin/Release/net10.0/OkusHandbook.dll' -DestinationPath $zip -Force
    Write-Output $zip
}
finally {
    Pop-Location
}
