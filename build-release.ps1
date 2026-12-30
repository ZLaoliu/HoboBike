param(
    [string]$Version = "1.0.0",
    [string]$GameDir = ""
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$sln = Join-Path $repoRoot "HoboBike.sln"
$testProj = Join-Path $repoRoot "tests\HoboBike.Tests\HoboBike.Tests.csproj"
$assetsDir = Join-Path $repoRoot "assets"
$releaseDir = Join-Path $repoRoot "dist\releases"
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

$gameDirArgs = @()
if (-not [string]::IsNullOrWhiteSpace($GameDir)) {
    $gameDirArgs = @("-p:GameDir=$GameDir")
}

function Package-EditionZip {
    param(
        [string]$Edition,
        [string]$ZipName,
        [string]$DistDir
    )
    Write-Host "=== Building HoboBike ($Edition) ==="
    & dotnet build $sln -c Release -p:HoboBikeEdition=$Edition --no-incremental --nologo @gameDirArgs
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $Edition" }

    & dotnet test $testProj -c Release -p:HoboBikeEdition=$Edition --no-build --nologo
    if ($LASTEXITCODE -ne 0) { throw "Tests failed for $Edition" }

    $dllPath = Join-Path $DistDir "HoboBike.dll"
    if (-not (Test-Path $dllPath)) { throw "Missing compiled DLL: $dllPath" }

    $zipPath = Join-Path $releaseDir $ZipName
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

    $zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $prefix = "BepInEx/plugins/HoboBike"
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, $dllPath, "$prefix/HoboBike.dll", [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null

        foreach ($sub in @("models", "ui")) {
            $subDir = Join-Path $assetsDir $sub
            foreach ($f in (Get-ChildItem $subDir -File | Sort-Object Name)) {
                [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $zip, $f.FullName, "$prefix/$sub/$($f.Name)", [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
            }
        }
    } finally {
        $zip.Dispose()
    }
    Write-Host "Packaged -> $zipPath"
}

Package-EditionZip -Edition "EN" -ZipName "HoboBike-v$Version-en-US.zip" -DistDir (Join-Path $repoRoot "dist\HoboBike_EN")
Package-EditionZip -Edition "ZH" -ZipName "HoboBike-v$Version-zh-CN.zip" -DistDir (Join-Path $repoRoot "dist\HoboBike")

Write-Host "All editions built, tested, and packaged into $releaseDir"
