param(
    [string]$MeitouVersionsRoot = "D:\Games\Modding\Meitou\versions",
    [string]$KenshiModsDir = "D:\Games\Steam\steamapps\common\Kenshi\mods",
    [switch]$Install
)

$ErrorActionPreference = "Stop"

# Pick user-local .NET 11 SDK first, fall back to PATH dotnet.
$dotnet = "C:\Users\Davis\.dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) {
    $dotnet = (Get-Command dotnet -ErrorAction Stop).Source
}

# Pick the highest installed Meitou version folder that contains MeitouClient.dll.
$latest = Get-ChildItem -Path $MeitouVersionsRoot -Directory |
    Where-Object { Test-Path (Join-Path $_.FullName "MeitouClient.dll") } |
    Sort-Object {
        $v = $null
        if ([version]::TryParse(($_.Name -replace '[^0-9.].*$', ''), [ref]$v)) { $v } else { [version]"0.0.0" }
    } -Descending |
    Select-Object -First 1

if (-not $latest) {
    throw "No complete MeitouClient version folder found under $MeitouVersionsRoot"
}

$repoRoot = $PSScriptRoot
$src = Join-Path $repoRoot "src"
$assets = Join-Path $repoRoot "assets"
$pkg = Join-Path $repoRoot "release\BlacksmithOrdersMeitou"

Write-Host "Building against Meitou $($latest.Name) using $dotnet ..."
& $dotnet build (Join-Path $src "BlacksmithOrdersMeitou.csproj") -c Release -p:MeitouDir="$($latest.FullName)" --nologo
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

if (Test-Path $pkg) {
    Remove-Item $pkg -Recurse -Force
}
New-Item -ItemType Directory -Force -Path (Join-Path $pkg "Localization"), (Join-Path $pkg "gui") | Out-Null

Copy-Item (Join-Path $src "bin\Release\net11.0\BlacksmithOrdersMeitou.dll") $pkg -Force
Copy-Item (Join-Path $repoRoot "meitou.json") $pkg -Force
Copy-Item (Join-Path $assets "BlacksmithOrdersMeitou.mod") $pkg -Force
Copy-Item (Join-Path $assets "Localization\*.json") (Join-Path $pkg "Localization") -Force
Copy-Item (Join-Path $assets "gui\*.png") (Join-Path $pkg "gui") -Force

$fileCount = (Get-ChildItem $pkg -Recurse -File).Count
Write-Host "Packaged $fileCount files to: $pkg"

if ($Install) {
    $dest = Join-Path $KenshiModsDir "BlacksmithOrdersMeitou"
    New-Item -ItemType Directory -Force -Path (Join-Path $dest "Localization"), (Join-Path $dest "gui") | Out-Null
    Copy-Item "$pkg\*" $dest -Recurse -Force
    Write-Host "Installed to: $dest"
}
