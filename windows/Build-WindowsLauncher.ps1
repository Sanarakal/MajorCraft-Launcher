#Requires -Version 5.1
<#
.SYNOPSIS
    Deterministic build and packaging script for MajorCraft Windows Launcher (WPF, .NET Framework 4.7.1).
.DESCRIPTION
    Works identically on local Windows developer machines and GitHub Actions (windows-latest).
    Produces:
      - MajorCraft-<Version>.exe (for self-updater & GitHub Releases)
      - MajorCraft-Windows.zip (portable distribution bundle)
      - SHA256SUMS.txt (release verification manifest)
#>
param(
    [string]$Version = '',
    [string]$OutputDir = '',
    [string]$SignedExePath = '',
    [switch]$SkipIconGen,
    [switch]$SkipPackage,
    [switch]$SkipSelfTest
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$parentDir = Split-Path -Parent $root
$grandParentDir = Split-Path -Parent $parentDir
$voxelgateDir = Join-Path $grandParentDir 'voxelgate'
$standaloneConfigDir = Join-Path $parentDir 'config'
$isMonorepo = Test-Path -LiteralPath (Join-Path $voxelgateDir 'launcher.json') -PathType Leaf
$configBaseDir = if ($isMonorepo) { $voxelgateDir } else { $standaloneConfigDir }
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = if ($isMonorepo) { Join-Path $voxelgateDir 'downloads' } else { Join-Path $parentDir 'dist' }
}

$assemblyInfoPath = Join-Path $root 'Properties\AssemblyInfo.cs'
$manifestPath = Join-Path $root 'app.manifest'

# Resolve version from AssemblyInfo.cs if not explicitly supplied
$assemblyText = Get-Content -LiteralPath $assemblyInfoPath -Raw -Encoding UTF8
if ([string]::IsNullOrWhiteSpace($Version)) {
    if ($assemblyText -match 'AssemblyInformationalVersion\("([^"]+)"\)') {
        $Version = $Matches[1]
    } elseif ($assemblyText -match 'AssemblyVersion\("(\d+\.\d+\.\d+)') {
        $Version = $Matches[1]
    } else {
        $Version = '2.1.0'
    }
}
$Version = $Version.TrimStart('v', 'V')
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Invalid SemVer version format (expected X.Y.Z): $Version"
}
$fourPartVersion = "$Version.0"

# Keep AssemblyInfo.cs and app.manifest aligned when building an explicit release tag
$updatedAssembly = $assemblyText
$updatedAssembly = [regex]::Replace($updatedAssembly, 'AssemblyVersion\("[^"]+"\)', "AssemblyVersion(`"$fourPartVersion`")")
$updatedAssembly = [regex]::Replace($updatedAssembly, 'AssemblyFileVersion\("[^"]+"\)', "AssemblyFileVersion(`"$fourPartVersion`")")
if ($updatedAssembly -match 'AssemblyInformationalVersion\("[^"]+"\)') {
    $updatedAssembly = [regex]::Replace($updatedAssembly, 'AssemblyInformationalVersion\("[^"]+"\)', "AssemblyInformationalVersion(`"$Version`")")
}
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
if ($updatedAssembly -ne $assemblyText) {
    [IO.File]::WriteAllText($assemblyInfoPath, $updatedAssembly, $utf8NoBom)
}
$manifestText = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8
$updatedManifest = [regex]::Replace($manifestText, 'assemblyIdentity version="[^"]+"', "assemblyIdentity version=`"$fourPartVersion`"")
if ($updatedManifest -ne $manifestText) {
    [IO.File]::WriteAllText($manifestPath, $updatedManifest, $utf8NoBom)
}

$exePath = $null
if (-not [string]::IsNullOrWhiteSpace($SignedExePath)) {
    if (-not (Test-Path -LiteralPath $SignedExePath -PathType Leaf)) {
        throw "Signed executable not found: $SignedExePath"
    }
    $exePath = (Resolve-Path -LiteralPath $SignedExePath).Path
    Write-Host "Packaging pre-signed MajorCraft.exe: $exePath"
} else {
    # 1. Generate brand icon unless skipped
    if (-not $SkipIconGen) {
        powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'Generate-Icon.ps1')
        if ($LASTEXITCODE -ne 0) { throw "Icon generation failed." }
    }

    # 2. Locate modern MSBuild (PATH via setup-msbuild, vswhere.exe for VS 2022/2026+, or known paths)
    $msbuild = $null
    $cmdMsbuild = Get-Command msbuild.exe -ErrorAction SilentlyContinue
    if ($cmdMsbuild -and ($cmdMsbuild.Source -notmatch 'Microsoft\.NET\\Framework')) {
        $msbuild = $cmdMsbuild.Source
    }
    if (-not $msbuild) {
        $vswhere = 'C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe'
        if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
            $found = & $vswhere -latest -prerelease -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' 2>$null | Select-Object -First 1
            if ($found -and (Test-Path -LiteralPath $found -PathType Leaf)) {
                $msbuild = $found
            }
        }
    }
    if (-not $msbuild) {
        $msbuildCandidates = @(
            'C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe',
            'C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe',
            'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe',
            'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe'
        )
        $msbuild = $msbuildCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
    if (-not $msbuild) { throw "Modern MSBuild.exe (VS 2022/2026+ or Build Tools) was not found." }

    # Detect installed .NET Framework Targeting Pack (prefer v4.8 for PerMonitorV2 DPI & SystemDefault TLS, fallback to v4.8.1 / v4.7.2)
    $refRoot = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework'
    $targetFw = 'v4.8'
    if (Test-Path -LiteralPath $refRoot -PathType Container) {
        foreach ($cand in @('v4.8', 'v4.8.1', 'v4.7.2', 'v4.7.1')) {
            if (Test-Path -LiteralPath (Join-Path $refRoot "$cand\mscorlib.dll") -PathType Leaf) {
                $targetFw = $cand
                break
            }
        }
    }

    Write-Host "Building MajorCraftLauncher v$Version ($targetFw) with $msbuild ..."
    $csproj = Join-Path $root 'MajorCraftLauncher.csproj'
    & $msbuild $csproj /t:Rebuild /p:Configuration=Release /p:Platform=x64 /p:TargetFrameworkVersion=$targetFw /p:Deterministic=true /nologo /v:minimal
    if ($LASTEXITCODE -ne 0) { throw "MSBuild failed with exit code $LASTEXITCODE." }

    $exePath = Join-Path $root 'bin\Release\MajorCraft.exe'
    if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
        throw "Build artifact not found: $exePath"
    }
}

$exeHash = (Get-FileHash -LiteralPath $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "Executable ready: $exePath ($((Get-Item -LiteralPath $exePath).Length) bytes, SHA256=$exeHash)"

# 3. Run built-in headless self-tests (SemVer, protocol, CrashAnalyzer, SignPath OSS check)
if (-not $SkipSelfTest) {
    $proc = Start-Process -FilePath $exePath -ArgumentList '--self-test' -Wait -PassThru -NoNewWindow
    if ($proc.ExitCode -ne 0) {
        throw "MajorCraft.exe --self-test failed with exit code $($proc.ExitCode)."
    }
    Write-Host "MajorCraft.exe --self-test PASSED (0)."
}

if ($SkipPackage) { return }

# 4. Stage release outputs in OutputDir
[void][IO.Directory]::CreateDirectory($OutputDir)
$versionedExeName = "MajorCraft-$Version.exe"
$versionedExeOut = Join-Path $OutputDir $versionedExeName
Copy-Item -LiteralPath $exePath -Destination $versionedExeOut -Force

$catalogPath = Join-Path $configBaseDir 'catalog.json'
$launcherPath = Join-Path $configBaseDir 'launcher.json'
$packSource = $null
$packSha = $null
if (Test-Path -LiteralPath $catalogPath -PathType Leaf) {
    $catalog = Get-Content -LiteralPath $catalogPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $profile = $catalog.profiles[0]
    if ($profile -and $profile.packSha256) {
        $packSha = $profile.packSha256.ToLowerInvariant()
        $packCandidates = @(
            (Join-Path $voxelgateDir "downloads\Hitech-$($profile.packVersion).mrpack"),
            (Join-Path $grandParentDir "downloads\Hitech-$($profile.packVersion).mrpack")
        )
        foreach ($c in $packCandidates) {
            if ((Test-Path -LiteralPath $c -PathType Leaf) -and
                ((Get-FileHash -LiteralPath $c -Algorithm SHA256).Hash.ToLowerInvariant() -eq $packSha)) {
                $packSource = $c
                break
            }
        }
    }
}

$outputZip = Join-Path $OutputDir 'MajorCraft-Windows.zip'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$staged = $outputZip + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

try {
    $zip = [IO.Compression.ZipFile]::Open($staged, 'Create')
    try {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $exePath, 'MajorCraft.exe')
        if (Test-Path -LiteralPath $launcherPath -PathType Leaf) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $launcherPath, 'launcher.json')
        }
        if (Test-Path -LiteralPath $catalogPath -PathType Leaf) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $catalogPath, 'catalog.json')
        }
        if ($packSource -and $packSha) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $packSource, "packs/$packSha.mrpack")
        } else {
            Write-Host "Standalone build: modpack .mrpack will be downloaded automatically from world404.ru on first launch."
        }

        $readmeText = @"
МайорКрафт — Фирменный лаунчер для Windows x64 (v$Version)
========================================================

1. Распакуй архив и запусти MajorCraft.exe.
   При первом запуске лаунчер предложит в 1 клик установиться в профиль
   (%LOCALAPPDATA%\MajorCraft), создать ярлык на рабочем столе и включить
   запуск прямо с сайта https://world404.ru по ссылке majorcraft://.
2. Войди в аккаунт сайта https://world404.ru (регистрация: https://world404.ru/register).
3. Нажми «ИГРАТЬ НА СЕРВЕРЕ» — лаунчер сам загрузит проверенный authlib-injector,
   Java 21 ZGC, Minecraft 1.21.1, Fabric 0.20.1 и модпак «Лёгкий HiTech».

Исходный код (GPL-3.0) и политика подписи: https://github.com/Sanarakal/MajorCraft-Launcher
Данные и клиент хранятся в %LOCALAPPDATA%\MajorCraft.
"@
        $readmeEntry = $zip.CreateEntry('README.txt')
        $sw = New-Object System.IO.StreamWriter($readmeEntry.Open(), $utf8NoBom)
        try { $sw.Write($readmeText) } finally { $sw.Dispose() }
    } finally {
        $zip.Dispose()
    }

    if (Test-Path -LiteralPath $outputZip) {
        [IO.File]::Replace($staged, $outputZip, [NullString]::Value)
    } else {
        [IO.File]::Move($staged, $outputZip)
    }
} finally {
    if (Test-Path -LiteralPath $staged) { Remove-Item -LiteralPath $staged -Force }
}

$zipHash = (Get-FileHash -LiteralPath $outputZip -Algorithm SHA256).Hash.ToLowerInvariant()
$sumsPath = Join-Path $OutputDir 'SHA256SUMS.txt'
$sumsContent = @(
    "$exeHash  $versionedExeName",
    "$zipHash  MajorCraft-Windows.zip"
) -join "`n"
[IO.File]::WriteAllText($sumsPath, $sumsContent + "`n", $utf8NoBom)

Write-Host "Packaged:"
Write-Host "  $versionedExeOut ($((Get-Item -LiteralPath $versionedExeOut).Length) bytes, SHA256=$exeHash)"
Write-Host "  $outputZip ($((Get-Item -LiteralPath $outputZip).Length) bytes, SHA256=$zipHash)"
Write-Host "  $sumsPath"
