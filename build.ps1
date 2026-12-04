# Builds dist\ClipVault.exe (the app, one file), dist\ClipVault.exe.gz (for the updater)
# and dist\ClipVaultSetup.exe (per-user Windows installer that embeds the app).
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'false', '-p:PublishSingleFile=true', '-nologo', '-v', 'q')
dotnet publish ClipVault.csproj @common -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReadyToRun=true -p:DebugType=none -o dist
if ($LASTEXITCODE) { exit 1 }
dotnet publish setup\ClipVaultSetup.csproj @common -p:DebugType=none -o dist
if ($LASTEXITCODE) { exit 1 }
# Compressed copy for the updater (GitHub downloads can be slow).
$src = [IO.File]::OpenRead("$PSScriptRoot\dist\ClipVault.exe")
$dst = [IO.File]::Create("$PSScriptRoot\dist\ClipVault.exe.gz")
$gz = New-Object IO.Compression.GZipStream($dst, [IO.Compression.CompressionLevel]::Optimal)
$src.CopyTo($gz); $gz.Dispose(); $dst.Dispose(); $src.Dispose()
Get-ChildItem dist\ClipVault.exe, dist\ClipVault.exe.gz, dist\ClipVaultSetup.exe | Select-Object Name, Length
