#Requires -Version 7.2
param([string]$OutputDirectory = '', [string]$Version = '', [switch]$ReleaseBuild)
$ErrorActionPreference = 'Stop'
$isReleaseBuild = $ReleaseBuild.IsPresent -or ($PSBoundParameters.ContainsKey('Version') -and -not [string]::IsNullOrWhiteSpace($Version))
$projectRoot = Split-Path $PSScriptRoot -Parent
if (-not $Version) {
    [xml]$manifest = Get-Content (Join-Path $projectRoot 'RimePPT/Package.appxmanifest') -Raw
    $Version = [string]$manifest.Package.Identity.Version
}
if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$') { throw 'Version must have four numeric components.' }
$parsedVersion = [version]$Version
if ($parsedVersion.Major -lt 1 -or $parsedVersion.Major -gt 65535 -or $parsedVersion.Minor -gt 65535 -or $parsedVersion.Build -gt 65535 -or $parsedVersion.Revision -gt 65535) { throw 'Invalid package version.' }
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $projectRoot 'artifacts' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$stage = Join-Path $projectRoot ('.tasks\portable-clean-' + [Guid]::NewGuid().ToString('N'))
$bundle = Join-Path $stage 'RimePPT'
$runtime = $bundle
New-Item -ItemType Directory -Path $runtime -Force | Out-Null
# WinUI XAML targets concatenate filenames with OutputPath; the separator is required.
$build = (Join-Path $stage 'build') + [IO.Path]::DirectorySeparatorChar
& dotnet publish (Join-Path $projectRoot 'RimePPT\RimePPT.csproj') -c Release -r win-x64 -p:Platform=x64 "-p:Version=$Version" "-p:RimeReleaseBuild=$($isReleaseBuild.ToString().ToLowerInvariant())" "-p:OutputPath=$build" --self-contained true -p:WindowsAppSDKSelfContained=true -p:PublishTrimmed=false -p:PublishSingleFile=false -p:UseSlimSdk=true -o $runtime
if ($LASTEXITCODE -ne 0) { throw 'Publish failed; no ZIP created.' }
# The main project includes the optional Office integration payload in every channel.
# WinUI MUI folders are native resources, so managed satellite filtering alone is insufficient.
$keepLanguages = @('en-US', 'zh-CN', 'zh-Hans', 'zh')
foreach ($directory in Get-ChildItem -LiteralPath $runtime -Directory) {
    if (-not (Get-ChildItem -LiteralPath $directory.FullName -File | Where-Object { $_.Name -like '*.mui' -or $_.Name -like '*.resources.dll' })) { continue }
    try { $culture = [Globalization.CultureInfo]::GetCultureInfo($directory.Name) } catch { continue }
    if (-not $culture.Name -or $directory.Name -in $keepLanguages) { continue }
    $resolved = [IO.Path]::GetFullPath($directory.FullName)
    if (-not $resolved.StartsWith($runtime + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid staging path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
foreach ($file in Get-ChildItem -LiteralPath $runtime -File -Recurse | Where-Object { $_.Extension -eq '.pdb' -or $_.Name -eq '使用说明.txt' }) {
    Remove-Item -LiteralPath $file.FullName -Force
}
foreach ($required in @('OfficeAddin/RimePPT.OfficeAddin.dll', 'OfficeAddin/Register-OfficeAddin.ps1', 'Updater/RimePPT.Updater.exe', 'Updater/RimePPT.Updater.pri', 'Updater/Microsoft.UI.Xaml.dll', 'Updater/coreclr.dll', 'RimePPT.exe','coreclr.dll','Microsoft.UI.Xaml.dll','Assets\RimePPT-Logo.svg')) {
    if (-not (Test-Path -LiteralPath (Join-Path $runtime $required))) { throw "Missing runtime file: $required" }
}
$unexpected = Get-ChildItem -LiteralPath $runtime -File -Recurse | Where-Object Name -In @('DirectML.dll', 'onnxruntime.dll')
if ($unexpected) { throw "The portable package contains ML runtime files: $($unexpected.FullName -join ', ')" }

$updaterRoot = Join-Path $runtime 'Updater'
$layout = foreach ($file in Get-ChildItem -LiteralPath $updaterRoot -File -Recurse | Sort-Object FullName) {
    $relative = [IO.Path]::GetRelativePath($updaterRoot, $file.FullName)
    $mainFile = Join-Path $runtime $relative
    $hash = (Get-FileHash -LiteralPath $file.FullName).Hash
    $shared = (Test-Path -LiteralPath $mainFile -PathType Leaf) -and (Get-Item -LiteralPath $mainFile).Length -eq $file.Length -and (Get-FileHash -LiteralPath $mainFile).Hash -eq $hash
    if ($shared) { Remove-Item -LiteralPath $file.FullName -Force }
    @{ path = $relative; sha256 = $hash; shared = $shared }
}
@{ files = @($layout) } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $updaterRoot 'layout.json') -Encoding utf8
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$zip = Join-Path $OutputDirectory ('RimePPT-便携版-win-x64-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.zip')
[IO.Compression.ZipFile]::CreateFromDirectory($bundle, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
[pscustomobject]@{ Archive = $zip; Stage = $bundle; SizeMB = [Math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 1) }
