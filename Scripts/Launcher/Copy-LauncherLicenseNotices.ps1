[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$LauncherDirectory,
    [Parameter(Mandatory)][string]$ForkDirectory,
    [Parameter(Mandatory)][string]$NuGetPackages
)

$ErrorActionPreference = 'Stop'
$licenses = Join-Path $LauncherDirectory 'Licenses'
New-Item -ItemType Directory -Force -Path $licenses | Out-Null
$dependencies = Get-Content -Raw -LiteralPath (Join-Path $LauncherDirectory 'CollapseLauncher.deps.json') | ConvertFrom-Json -AsHashtable
if (-not $dependencies.libraries) { throw 'Не удалось прочитать состав лаунчера для уведомлений о лицензиях.' }

$includedSources = @{
    'Hi3Helper.Plugin.Core-LICENSE.txt' = 'Hi3Helper.Plugin.Core/LICENSE'
    'Hi3Helper.Http-LICENSE.txt' = 'Hi3Helper.Http/LICENSE'
    'SevenZipExtractor-LICENSE.txt' = 'SevenZipExtractor/LICENSE'
}
foreach ($entry in $includedSources.GetEnumerator()) {
    Copy-Item -LiteralPath (Join-Path $ForkDirectory $entry.Value) -Destination (Join-Path $licenses $entry.Key) -Force
}
Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'Licenses') -File |
    Copy-Item -Destination $licenses -Force

function Copy-PackageNotices([string]$Package, [string]$Version) {
    $identifier = $Package.ToLowerInvariant()
    $path = Join-Path $NuGetPackages "$identifier/$Version"
    if (-not (Test-Path -LiteralPath $path -PathType Container)) { return }
    foreach ($notice in Get-ChildItem -LiteralPath $path -File | Where-Object {
        $_.Name -match '^(license|notice|third[- ]party[- ]notices)(?:\.txt|\.md)?$'
    }) {
        $name = "$identifier-$Version-$($notice.Name.ToUpperInvariant())"
        if ($notice.Extension.Length -eq 0) { $name += '.txt' }
        Copy-Item -LiteralPath $notice.FullName -Destination (Join-Path $licenses $name) -Force
    }
}

$packages = @($dependencies.libraries.Keys | Where-Object {
    $_ -match '^(Microsoft\.WindowsAppSDK(?:\.[a-z.]+)?|PhotoSauce\.NativeCodecs\.[a-z]+|runtimepack\.Microsoft\.NETCore\.App\.Runtime\.win-x64)/[^/]+$'
})
foreach ($library in $packages) {
    $package, $version = $library.Replace('runtimepack.', '').Split('/', 2)
    if ($version -notmatch '^[0-9][0-9a-z.\-+]+$') { throw "Некорректная версия зависимости $library." }
    Copy-PackageNotices $package $version
    if ($package -ieq 'Microsoft.WindowsAppSDK') {
        Copy-PackageNotices 'Microsoft.WindowsAppSDK.Runtime' $version
    }
}
