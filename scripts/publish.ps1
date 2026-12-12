param(
    [string]$Configuration = "Release",
    [switch]$FrameworkDependent,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root

try {
    if (-not $SkipTests) {
        Write-Host "Running tests..." -ForegroundColor Cyan
        dotnet test LightRouter.sln -c $Configuration --nologo
        if ($LASTEXITCODE -ne 0) { throw "Tests failed; publish aborted." }
    }

    $out = Join-Path $root "dist\LightRouter-win-x64"
    Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path $out | Out-Null

    Write-Host "Publishing self-contained single-file win-x64..." -ForegroundColor Cyan
    dotnet publish "src\LightRouter\LightRouter.csproj" -c $Configuration -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=embedded `
        -o $out --nologo
    if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

    Remove-Item (Join-Path $out "web.config") -Force -ErrorAction SilentlyContinue

    $exe = Join-Path $out "LightRouter.exe"
    $sizeMb = [Math]::Round((Get-Item $exe).Length / 1MB, 1)
    Write-Host "Done: $exe ($sizeMb MiB)" -ForegroundColor Green

    if ($FrameworkDependent) {
        $fdd = Join-Path $root "dist\LightRouter-win-x64-fdd"
        Remove-Item $fdd -Recurse -Force -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Path $fdd | Out-Null

        Write-Host "Publishing framework-dependent single-file..." -ForegroundColor Cyan
        dotnet publish "src\LightRouter\LightRouter.csproj" -c $Configuration -r win-x64 --self-contained false `
            -p:PublishSingleFile=true `
            -p:DebugType=embedded `
            -o $fdd --nologo
        if ($LASTEXITCODE -ne 0) { throw "FDD publish failed." }
        Remove-Item (Join-Path $fdd "web.config") -Force -ErrorAction SilentlyContinue
        Write-Host "Done: $fdd (requires .NET Desktop Runtime 8)" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
