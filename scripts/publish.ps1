param(
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release",
    [switch]$SkipZip,
    [switch]$SingleFile,
    [switch]$Sign,
    [string]$SigningThumbprint = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "src\LabelPrintCounter.App\LabelPrintCounter.App.csproj"
$distRoot = Join-Path $root "dist"
$output = Join-Path $distRoot "LabelPrintCounter-$Runtime"

if (Test-Path -LiteralPath $output) {
    Remove-Item -LiteralPath $output -Recurse -Force
}

New-Item -ItemType Directory -Force -Path $output | Out-Null

Write-Host "Publishing $project -> $output ..."
# “单文件主程序 + 6 个原生 DLL”：避免受限电脑（安全软件禁止未信任程序写用户目录）启动即失败。
# -SingleFile：在文件夹版完成后，再用 scripts\build-single-launcher.ps1 生成“自解压启动器”单文件 exe
# （解压到 LocalAppData\LabelPrintCounter\app 或程序目录，不走 %TEMP%\.net；内置真正的 exe+DLL 并启动）。
dotnet publish $project `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=false `
    -p:EnableCompressionInSingleFile=false `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 同时带上使用文档和 README 引用的图标，便于现场查阅。
Copy-Item -LiteralPath (Join-Path $root "README.md") -Destination (Join-Path $output "README.md") -Force
Copy-Item -LiteralPath (Join-Path $root "docs") -Destination (Join-Path $output "docs") -Recurse -Force
$assetDir = Join-Path $output "src\LabelPrintCounter.App\Assets"
New-Item -ItemType Directory -Force -Path $assetDir | Out-Null
Copy-Item -LiteralPath (Join-Path $root "src\LabelPrintCounter.App\Assets\logo-128.png") -Destination $assetDir -Force

# 数字证书（公钥）与签名说明；私钥不在发布包内。
$signingSource = Join-Path $root "signing"
if (Test-Path -LiteralPath $signingSource) {
    Copy-Item -LiteralPath $signingSource -Destination (Join-Path $output "signing") -Recurse -Force
}
$signingTarget = Join-Path $output "signing"
if (Test-Path -LiteralPath $signingTarget) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "sign.ps1") -Destination (Join-Path $signingTarget "sign.ps1") -Force
}

$exePath = Join-Path $output "标签打印记数.exe"
if ($Sign) {
    Write-Host "Signing published exe ..."
    $signScript = Join-Path $PSScriptRoot "sign.ps1"
    $signArgs = @{ ExePath = $exePath }
    if (-not [string]::IsNullOrWhiteSpace($SigningThumbprint)) {
        $signArgs.Thumbprint = $SigningThumbprint
    }
    & $signScript @signArgs
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "代码签名失败（退出码 $LASTEXITCODE）。"
        exit $LASTEXITCODE
    }
} else {
    $status = (Get-AuthenticodeSignature -LiteralPath $exePath).Status
    Write-Host "Signature status: $status"
    Write-Warning "发布包未签名。如需签名，请重新运行：scripts\publish.ps1 -Sign（或对已发布 exe 运行 scripts\sign.ps1）。"
}

if (-not $SkipZip) {
    $zipPath = Join-Path $distRoot "LabelPrintCounter-$Runtime.zip"
    if (Test-Path -LiteralPath $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force
    }

    $tmpZip = $zipPath + ".new.zip"
    $zipError = $null
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        try {
            if (Test-Path -LiteralPath $tmpZip) { Remove-Item -LiteralPath $tmpZip -Force -ErrorAction Stop }
            Compress-Archive -LiteralPath $output -DestinationPath $tmpZip -Force -ErrorAction Stop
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
    Write-Host "Zip: $zipPath"
}

Write-Host "Published to: $output"
Write-Host "Executable: $exePath"

if ($SingleFile) {
    Write-Host "Building single-file launcher ..."
    $launcherScript = Join-Path $PSScriptRoot "build-single-launcher.ps1"
    $launcherArgs = @{}
    if ($Sign) { $launcherArgs.Sign = $true }
    if (-not [string]::IsNullOrWhiteSpace($SigningThumbprint)) { $launcherArgs.SigningThumbprint = $SigningThumbprint }
    if ($SkipZip) { $launcherArgs.SkipZip = $true }
    & $launcherScript @launcherArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
