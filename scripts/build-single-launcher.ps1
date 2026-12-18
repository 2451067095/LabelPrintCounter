param(
    [string]$Version = "",
    [string]$DistFolder = "",
    [string]$OutputDir = "",
    [switch]$SkipZip,
    [switch]$Sign,
    [string]$SigningThumbprint = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$distRoot = Join-Path $root "dist"

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$buildProps = Get-Content -LiteralPath (Join-Path $root "Directory.Build.props") -Raw -Encoding UTF8
    $Version = [string]$buildProps.Project.PropertyGroup.Version
}
if ([string]::IsNullOrWhiteSpace($DistFolder)) {
    $DistFolder = Join-Path $distRoot "LabelPrintCounter-win-x64"
}
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $distRoot "LabelPrintCounter-win-x64-single"
}

$appExeName = "标签打印记数.exe"
$payloadFiles = @(
    $appExeName,
    "D3DCompiler_47_cor3.dll",
    "e_sqlite3.dll",
    "PenImc_cor3.dll",
    "PresentationNative_cor3.dll",
    "vcruntime140_cor3.dll",
    "wpfgfx_cor3.dll"
)

foreach ($file in $payloadFiles) {
    $path = Join-Path $DistFolder $file
    if (-not (Test-Path -LiteralPath $path)) {
        throw "缺少文件夹版运行文件：$path。请先运行 scripts\publish.ps1 发布文件夹版。"
    }
}

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) {
    throw "找不到 .NET Framework 4.x 编译器 csc.exe：$csc"
}
$frameworkDir = Split-Path -Parent $csc
$launcherSource = Join-Path $PSScriptRoot "launcher\SingleFileLauncher.cs"
$launcherManifest = Join-Path $PSScriptRoot "launcher\launcher.manifest"
$appIcon = Join-Path $root "src\LabelPrintCounter.App\Assets\app.ico"

$stage = Join-Path ([IO.Path]::GetTempPath()) ("lpc-single-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $stage | Out-Null

try {
    # 1) 只把主程序与 6 个原生 DLL 打进 payload（README/docs 不参与运行，不必内嵌）。
    $payloadStage = Join-Path $stage "payload"
    New-Item -ItemType Directory -Force -Path $payloadStage | Out-Null
    foreach ($file in $payloadFiles) {
        Copy-Item -LiteralPath (Join-Path $DistFolder $file) -Destination (Join-Path $payloadStage $file) -Force
    }

    $payloadZip = Join-Path $stage "payload.zip"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory(
        $payloadStage,
        $payloadZip,
        [IO.Compression.CompressionLevel]::Optimal,
        $false)

    # 2) 生成带版本号的启动器源码（C# 5，兼容系统自带 .NET Framework 4.8）。
    $sourceText = Get-Content -LiteralPath $launcherSource -Raw -Encoding UTF8
    $sourceText = $sourceText.Replace("__VERSION__", $Version)
    $renderedSource = Join-Path $stage "SingleFileLauncher.cs"
    [IO.File]::WriteAllText($renderedSource, $sourceText, [Text.UTF8Encoding]::new($true))

    # 3) 用系统自带 csc 编译 .NET Framework WinExe（小体积、无运行时自解压；依赖 Windows 自带 4.8）。
    if (Test-Path -LiteralPath $OutputDir) {
        Remove-Item -LiteralPath $OutputDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
    $launcherExe = Join-Path $OutputDir $appExeName

    $references = @(
        "System.dll",
        "System.Core.dll",
        "System.Drawing.dll",
        "System.Windows.Forms.dll",
        "System.IO.Compression.dll",
        "System.IO.Compression.FileSystem.dll"
    ) | ForEach-Object { "/r:" + (Join-Path $frameworkDir $_) }

    $cscArgs = @(
        "/nologo",
        "/target:winexe",
        "/optimize+",
        "/out:$launcherExe",
        "/win32icon:$appIcon",
        "/win32manifest:$launcherManifest",
        "/resource:$payloadZip,payload.zip"
    ) + $references + @($renderedSource)

    & $csc @cscArgs
    if ($LASTEXITCODE -ne 0) {
        throw "启动器编译失败（csc 退出码 $LASTEXITCODE）。"
    }

    # 4) 文档与签名材料按文件夹版惯例一并放入（运行只需 exe）。
    Copy-Item -LiteralPath (Join-Path $root "README.md") -Destination (Join-Path $OutputDir "README.md") -Force
    Copy-Item -LiteralPath (Join-Path $root "docs") -Destination (Join-Path $OutputDir "docs") -Recurse -Force
    $signingSource = Join-Path $root "signing"
    if (Test-Path -LiteralPath $signingSource) {
        Copy-Item -LiteralPath $signingSource -Destination (Join-Path $OutputDir "signing") -Recurse -Force
    }
    $signingTarget = Join-Path $OutputDir "signing"
    if (Test-Path -LiteralPath $signingTarget) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "sign.ps1") -Destination (Join-Path $signingTarget "sign.ps1") -Force
    }

    if ($Sign) {
        Write-Host "Signing single-file launcher ..."
        $signScript = Join-Path $PSScriptRoot "sign.ps1"
        $signArgs = @{ ExePath = $launcherExe }
        if (-not [string]::IsNullOrWhiteSpace($SigningThumbprint)) {
            $signArgs.Thumbprint = $SigningThumbprint
        }
        & $signScript @signArgs
        if ($LASTEXITCODE -ne 0) {
            throw "单文件启动器签名失败（退出码 $LASTEXITCODE）。"
        }
    }

    if (-not $SkipZip) {
        $zipPath = Join-Path $distRoot "LabelPrintCounter-win-x64-single.zip"
        if (Test-Path -LiteralPath $zipPath) {
            Remove-Item -LiteralPath $zipPath -Force
        }
        $tmpZip = $zipPath + ".new.zip"
        $zipError = $null
        for ($attempt = 1; $attempt -le 4; $attempt++) {
            try {
                if (Test-Path -LiteralPath $tmpZip) { Remove-Item -LiteralPath $tmpZip -Force -ErrorAction Stop }
                Compress-Archive -LiteralPath $OutputDir -DestinationPath $tmpZip -Force -ErrorAction Stop
                $zipError = $null
                break
            }
            catch {
                $zipError = $_
                if ($attempt -lt 4) { Start-Sleep -Seconds (2 * $attempt) }
            }
        }
        if ($zipError) { throw $zipError }
        Move-Item -LiteralPath $tmpZip -Destination $zipPath -Force
        Write-Host "Single zip: $zipPath"
    }

    Write-Host "Single-file launcher: $launcherExe"
    Write-Host ("Launcher bytes: " + (Get-Item -LiteralPath $launcherExe).Length)
}
finally {
    if (Test-Path -LiteralPath $stage) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
