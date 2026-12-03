#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [string]$BuildRoot,
    [string]$NuGetPackages,
    [string]$ReportDirectory = 'Verification/LauncherLicense63',
    [switch]$ProbeFFmpeg
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Инвентаризация Windows-комплекта требует x64 PowerShell.'
}
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$builds = Get-LauncherBuildRoot $source $BuildRoot
$package = Resolve-LauncherBuildPath $builds $PackageDirectory
$launcher = Resolve-LauncherBuildPath $builds (Join-Path $package 'Launcher')
$report = Resolve-LauncherBuildPath $builds $ReportDirectory
$manifest = Read-LauncherBuildManifest $package
if ($manifest.packageId -cne 'TheSandbox.Launcher') { throw 'Пакет не распознан как TheSandbox Launcher.' }
$deps = Get-Content -LiteralPath (Join-Path $launcher 'CollapseLauncher.deps.json') -Raw | ConvertFrom-Json -AsHashtable
$directories = Get-ChildItem -LiteralPath $launcher -Force -Directory -Recurse
$files = Get-ChildItem -LiteralPath $launcher -Force -File -Recurse
if (@((@($directories) + @($files)) | Where-Object { $_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) }).Count -gt 0) {
    throw 'Комплект лаунчера содержит файловое перенаправление.'
}

$filesByPath = [ordered]@{}
foreach ($file in $files | Sort-Object FullName) {
    $name = [IO.Path]::GetRelativePath($launcher, $file.FullName).Replace('\', '/')
    $filesByPath[$name] = [ordered]@{
        path = $name; bytes = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant()
        fileVersion = if ($file.Extension -in '.dll', '.exe') { $file.VersionInfo.FileVersion }
        productVersion = if ($file.Extension -in '.dll', '.exe') { $file.VersionInfo.ProductVersion }
    }
}

$declaredPackages = @()
$cache = if ($NuGetPackages) { Resolve-LauncherBuildPath $builds $NuGetPackages }
foreach ($key in $deps.libraries.Keys | Sort-Object) {
    $library = $deps.libraries[$key]
    $entry = [ordered]@{ idVersion = $key; type = $library.type; packagePath = $library.path }
    if ($cache -and $library.type -eq 'package' -and $library.path -match '^[A-Za-z0-9._-]+/[A-Za-z0-9._+-]+$') {
        $folder = Join-Path $cache $library.path
        $id = $library.path.Split('/')[0]
        $nuspec = Join-Path $folder "$id.nuspec"
        if (Test-Path -LiteralPath $nuspec -PathType Leaf) {
            [xml]$xml = Get-Content -LiteralPath $nuspec -Raw
            $metadata = $xml.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
            $license = $metadata.SelectSingleNode("*[local-name()='license']")
            $repository = $metadata.SelectSingleNode("*[local-name()='repository']")
            $entry.license = if ($license) { $license.InnerText }
            $entry.licenseType = if ($license) { $license.GetAttribute('type') }
            $entry.repository = if ($repository) { $repository.GetAttribute('url') }
            $entry.sourceCommit = if ($repository) { $repository.GetAttribute('commit') }
            $licenseFolder = Join-Path $folder 'licenses'
            $entry.packageDocuments = @(
                Get-ChildItem -LiteralPath $folder -File |
                    Where-Object Name -Match 'license|notice|copying|redist' | Select-Object -ExpandProperty Name | Sort-Object
                if (Test-Path -LiteralPath $licenseFolder -PathType Container) {
                    Get-ChildItem -LiteralPath $licenseFolder -File | Sort-Object Name | ForEach-Object { "licenses/$($_.Name)" }
                }
            )
        }
    }
    $declaredPackages += $entry
}

$ffmpegNames = @($filesByPath.Keys | Where-Object { $_ -match '^Lib/win-x64/ffmpeg/(avcodec|avdevice|avfilter|avformat|avutil|swresample|swscale)-\d+\.dll$' })
$ffmpeg = @()
if ($ProbeFFmpeg -and $ffmpegNames.Count) {
    # Run only against trusted local build output. Load dependencies beside the inspected DLL or from System32.
    New-Item -ItemType Directory -Path $report -Force | Out-Null
    $oldTemp = $env:TEMP
    $oldTmp = $env:TMP
    try {
        $env:TEMP = $env:TMP = $report
        if (-not ('TheSandbox.LauncherAudit.FfmpegProbe' -as [type])) {
            Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TheSandbox.LauncherAudit;

public static class FfmpegProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint Version();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr Text();

    public static string[] Read(string path, string prefix)
    {
        const uint searchDllDirectoryAndSystem32 = 0x900;
        IntPtr module = LoadLibraryEx(path, IntPtr.Zero, searchDllDirectoryAndSystem32);
        if (module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            uint v = Marshal.GetDelegateForFunctionPointer<Version>(NativeLibrary.GetExport(module, prefix + "_version"))();
            string version = $"{v >> 16}.{(v >> 8) & 255}.{v & 255}";
            return new[] { version, ReadText(module, prefix + "_license"), ReadText(module, prefix + "_configuration"),
                prefix == "avutil" ? ReadText(module, "av_version_info") : "" };
        }
        finally { NativeLibrary.Free(module); }
    }

    private static string ReadText(IntPtr module, string symbol) =>
        Marshal.PtrToStringUTF8(Marshal.GetDelegateForFunctionPointer<Text>(NativeLibrary.GetExport(module, symbol))())
        ?? throw new InvalidOperationException("Missing FFmpeg version, license or build configuration.");
}
'@
        }
        $ffmpeg = foreach ($name in $ffmpegNames) {
            $prefix = [IO.Path]::GetFileName($name).Split('-')[0]
            $values = [TheSandbox.LauncherAudit.FfmpegProbe]::Read((Join-Path $launcher $name), $prefix)
            $buildConfigPath = Join-Path $launcher 'Lib/win-x64/ffmpeg/build_config'
            $buildConfig = if (Test-Path -LiteralPath $buildConfigPath -PathType Leaf) { (Get-Content -LiteralPath $buildConfigPath -Raw).Trim() }
            [ordered]@{ path = $name; libraryVersion = $values[0]; license = $values[1]; configuration = $values[2]
                releaseVersion = $values[3]; configurationMatchesBundledFile = $values[2].Trim() -ceq $buildConfig }
        }
    }
    finally { $env:TEMP = $oldTemp; $env:TMP = $oldTmp }
}

$noticePaths = @($filesByPath.Keys | Where-Object { $_ -match '(?i)(^|/)(license[^/]*|copying[^/]*|notice[^/]*|third.party.notice[^/]*|redist[^/]*|eula[^/]*)(/|$)' })
$archiveChecks = foreach ($spec in @(
    @{ name = 'TheSandbox_Launcher_Windows.zip'; prefix = '' },
    @{ name = $manifest.fullPackage; prefix = 'lib/app/' },
    @{ name = "$($manifest.packageId)-$($manifest.channel)-Portable.zip"; prefix = 'current/' }
)) {
    if ([IO.Path]::GetFileName($spec.name) -cne $spec.name) { throw 'Имя архива в отчёте сборки содержит путь.' }
    $archive = Join-Path $package $spec.name
    $mismatch = [Collections.Generic.List[string]]::new()
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($name in $filesByPath.Keys) {
            $entry = $zip.GetEntry($spec.prefix + $name)
            if (-not $entry -or $entry.Length -ne $filesByPath[$name].bytes) { $mismatch.Add($name); continue }
            $stream = $entry.Open()
            try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
            finally { $stream.Dispose() }
            if ($hash -ine $filesByPath[$name].sha256) { $mismatch.Add($name) }
        }
    }
    finally { $zip.Dispose() }
    [ordered]@{ name = $spec.name; checkedFiles = $filesByPath.Count; missingOrDifferentFiles = $mismatch.ToArray() }
}

New-Item -ItemType Directory -Path $report -Force | Out-Null
$output = Join-Path $report 'inventory.json'
$existing = Get-Item -LiteralPath $output -Force -ErrorAction SilentlyContinue
if ($existing -and ($existing.PSIsContainer -or $existing.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint))) {
    throw 'Путь отчёта содержит перенаправление или существующий каталог.'
}
[ordered]@{
    schemaVersion = 1; packageId = $manifest.packageId; artifactMode = $manifest.artifactMode
    platform = $manifest.platform; version = $manifest.version; launcherCommit = $manifest.launcherCommit
    runtimeTarget = $deps.runtimeTarget.name; files = @($filesByPath.Values); declaredLibraries = $declaredPackages
    ffmpegProbed = [bool]$ProbeFFmpeg; ffmpegDlls = $ffmpegNames; ffmpeg = @($ffmpeg)
    licenseAndNoticeFiles = $noticePaths; archives = @($archiveChecks)
} | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $output -Encoding utf8
Write-Output $output
