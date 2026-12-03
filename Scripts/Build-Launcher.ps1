#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DistributionOrigin,
    [Parameter(Mandatory)][string]$DistributionPublicKey,
    [Parameter(Mandatory)][string]$UpdateFeed,
    [Parameter(Mandatory)][string]$UpdatePublicKey,
    [string]$Version,
    [string]$AuthOrigin,
    [string]$BuildRoot,
    [string]$OutputDirectory = 'TheSandbox_Launcher_Windows',
    [string]$Dotnet = 'dotnet',
    [string]$Vpk = 'vpk',
    [string]$NuGetPackages,
    [switch]$Fixture,
    [switch]$AcceptanceFixture
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Для сборки лаунчера требуется Windows x64.' }
. (Join-Path $PSScriptRoot 'Launcher/BuildSupport.ps1')

$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$fork = $source
$launcherProject = Join-Path $fork 'CollapseLauncher/CollapseLauncher.csproj'
$launcherIcon = Join-Path $fork 'CollapseLauncher/Assets/TheSandbox/app.ico'
$pluginProject = Join-Path $fork 'TheSandbox.Plugin/TheSandbox.Plugin.csproj'
$workerProject = Join-Path $fork 'TheSandbox.Launcher.UpdateWorker/TheSandbox.Launcher.UpdateWorker.csproj'
$restoreTargets = Join-Path $PSScriptRoot 'Launcher/BuildRestore.targets'
$restoreConfig = Join-Path $source 'NuGet.Config'
$patchLicense = Join-Path $PSScriptRoot 'Launcher/Licenses/SharpHPatchZ-LICENSE.txt'
foreach ($required in @($launcherProject, $launcherIcon, $pluginProject, $restoreTargets, $restoreConfig, $patchLicense)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Отсутствует исходный компонент лаунчера: $required" }
}

$project = [xml](Get-Content -LiteralPath $launcherProject -Raw)
if (-not $Version) { $Version = @($project.Project.PropertyGroup.Version | Where-Object { $_ })[0] }
if ($Version -notmatch '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$') {
    throw 'Укажите стабильный номер выпуска вида major.minor.patch.'
}
$velVersion = ($project.Project.ItemGroup.PackageReference | Where-Object Include -eq 'Velopack').Version
if (-not $velVersion) { throw 'Не удалось определить версию Velopack из проекта лаунчера.' }
if ($AcceptanceFixture -and -not $Fixture) { throw 'Для AcceptanceFixture требуется режим Fixture.' }
$packageId = if ($AcceptanceFixture) { 'TheSandbox.Launcher.Acceptance' } else { 'TheSandbox.Launcher' }
$channel = 'thesandbox-stable'
$distribution = Get-LauncherHttpsAddress $DistributionOrigin 'DistributionOrigin'
$feed = Get-LauncherHttpsAddress $UpdateFeed 'UpdateFeed' -Feed
$distributionFingerprint = Get-LauncherPublicKeyFingerprint $DistributionPublicKey 'DistributionPublicKey'
$updateFingerprint = Get-LauncherPublicKeyFingerprint $UpdatePublicKey 'UpdatePublicKey'
if (-not $AuthOrigin) { $AuthOrigin = (Get-Content -LiteralPath (Join-Path $source 'auth.example.json') -Raw | ConvertFrom-Json).serverUrl }
$auth = Get-LauncherHttpsAddress $AuthOrigin 'AuthOrigin'
if ($AcceptanceFixture -and @($auth, $distribution, $feed).Where({ ([uri]$_).Host -ne '127.0.0.1' }).Count -ne 0) {
    throw 'В AcceptanceFixture разрешены только адреса HTTPS 127.0.0.1.'
}

$buildRoot = Get-LauncherBuildRoot $source $BuildRoot -Create
$destination = Resolve-LauncherBuildPath $buildRoot $OutputDirectory
$outputHeading = [IO.Path]::GetRelativePath($buildRoot, $destination).Split('\')[0]
if (@('.launcher-work', '.launcher-previous', '.launcher-tools') -contains $outputHeading) {
    throw 'OutputDirectory должен быть отдельным каталогом для готового комплекта.'
}
if ($Fixture -and ($outputHeading -ne 'Verification' -or $destination -eq (Join-Path $buildRoot 'Verification'))) {
    throw 'Для Fixture укажите отдельный каталог внутри Builds/Verification.'
}
$hasWorker = Test-Path -LiteralPath $workerProject -PathType Leaf
if (-not $Fixture -and -not $hasWorker) {
    throw 'Для распространяемого комплекта требуется проверенный Launcher Update Worker. Используйте профиль Fixture для сборочной проверки.'
}
$runId = [Guid]::NewGuid().ToString('N').Substring(0, 16)
# WinUI's XAML compiler still opens intermediate assemblies with a Windows path-length limit.
$work = Resolve-LauncherBuildPath $buildRoot (Join-Path '.launcher-work' $runId)
$tools = Resolve-LauncherBuildPath $buildRoot '.launcher-tools'
$cache = if ($NuGetPackages) { Resolve-LauncherBuildPath $buildRoot $NuGetPackages } else { Join-Path $tools 'nuget' }
$prepared = Join-Path $work 'Delivery'
$app = Join-Path $prepared 'Launcher'
$pluginScratch = Join-Path $work 'Plugin'
$logs = Join-Path $work 'Logs'
foreach ($folder in @($app, $pluginScratch, $logs, $cache, (Join-Path $work 'Temp'), (Join-Path $tools 'dotnet-home'))) {
    [void](Resolve-LauncherBuildPath $buildRoot $folder)
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
}

$environment = @{
    'DOTNET_CLI_HOME' = Join-Path $tools 'dotnet-home'
    'DOTNET_CLI_TELEMETRY_OPTOUT' = '1'
    'DOTNET_GENERATE_ASPNET_CERTIFICATE' = 'false'
    'DOTNET_ROLL_FORWARD' = 'Major'
    'NUGET_PACKAGES' = $cache
    'NUGET_HTTP_CACHE_PATH' = Join-Path $tools 'nuget-http'
    'NUGET_PLUGINS_CACHE_PATH' = Join-Path $tools 'nuget-plugins'
    'TEMP' = Join-Path $work 'Temp'
    'TMP' = Join-Path $work 'Temp'
    'SENTRY_AUTH_TOKEN' = $null
    'THESANDBOX_DISTRIBUTION_PUBLISHER_KEY' = $null
}
$previousEnvironment = @{}
foreach ($name in $environment.Keys) {
    $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $environment[$name])
}

Push-Location -LiteralPath $fork
try {
    $actualDotnet = ([string](& $Dotnet --version | Select-Object -Last 1)).Trim()
    if ($LASTEXITCODE -ne 0 -or $actualDotnet -notmatch '^11\.') { throw 'Используйте SDK .NET 11 из global.json лаунчера.' }
    $actualVpk = (& $Vpk --help | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $actualVpk -notmatch ("(?<![\d.])" + [regex]::Escape($velVersion) + "(?![\d.])")) {
        throw "Установите vpk $velVersion, соответствующий проекту лаунчера."
    }

    $common = @('--nologo', '-m:2', '--self-contained', 'true', '-p:Platform=x64', '-p:TheSandboxProduct=true',
        '-p:SentryCreateRelease=false', '-p:SentrySetCommits=false', '-p:SentryUploadSymbols=false', '-p:SentryUploadSources=false',
        '-p:NuGetAudit=false', '-p:RestoreUseStaticGraphEvaluation=false',
        "-p:RestoreConfigFile=$restoreConfig",
        "-p:CustomAfterMicrosoftCommonTargets=$restoreTargets", "-p:CustomAfterMicrosoftCommonCrossTargetingTargets=$restoreTargets",
        "-p:TheSandboxLauncherRestoreSourceRoot=$source",
        "-p:TheSandboxAcceptanceFixture=$($AcceptanceFixture.IsPresent.ToString().ToLowerInvariant())")
    Invoke-LauncherTool $Dotnet (@('publish', $pluginProject, '-c', 'Release', '-r', 'win-x64', '--output', $pluginScratch,
        '--artifacts-path', (Join-Path $work 'PluginArtifacts'), "-p:TheSandboxDistributionOrigin=$distribution",
        "-p:TheSandboxLauncherRestoreLockRoot=$(Join-Path $work 'PluginLocks')",
        "-p:TheSandboxDistributionPublicKey=$DistributionPublicKey") + $common) (Join-Path $logs 'Plugin.log')
    Invoke-LauncherTool $Dotnet (@('publish', $launcherProject, '-c', 'Publish', '-r', 'win-x64', '--output', $app,
        '--artifacts-path', (Join-Path $work 'app'), "-p:Version=$Version", '-p:PublishTrimmed=false',
        "-p:TheSandboxLauncherRestoreLockRoot=$(Join-Path $work 'LauncherLocks')",
        "-p:TheSandboxDistributionOrigin=$distribution", "-p:TheSandboxDistributionPublicKey=$DistributionPublicKey",
        "-p:TheSandboxLauncherUpdateFeed=$feed", "-p:TheSandboxLauncherUpdatePublicKey=$UpdatePublicKey") + $common) (Join-Path $logs 'Launcher.log')

    $module = Join-Path $app 'Plugins/TheSandbox.Plugin'
    New-Item -ItemType Directory -Path $module -Force | Out-Null
    foreach ($file in @('TheSandbox.Plugin.dll', 'manifest.json')) {
        Copy-Item -LiteralPath (Join-Path $pluginScratch $file) -Destination (Join-Path $module $file)
    }
    Copy-Item -LiteralPath (Join-Path $fork 'LICENSE') -Destination (Join-Path $app 'LICENSE')
    Copy-Item -LiteralPath (Join-Path $fork 'THIRD_PARTY_NOTICES.md') -Destination (Join-Path $app 'THIRD_PARTY_NOTICES.md') -Force
    $appSdkNotices = & (Join-Path $PSScriptRoot 'Launcher/Copy-LauncherLicenseNotices.ps1') -LauncherDirectory $app -ForkDirectory $fork -NuGetPackages $cache
    [ordered]@{ serverUrl = $auth; protocol = 'game-api-v1' } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $app 'auth.json') -Encoding utf8

    $workerEntry = 'LauncherUpdate/TheSandbox.Launcher.UpdateWorker.exe'
    if ($hasWorker) {
        $workerScratch = Join-Path $work 'UpdateWorker'
        Invoke-LauncherTool $Dotnet (@('publish', $workerProject, '-c', 'Release', '-r', 'win-x64', '--output', $workerScratch,
            '--artifacts-path', (Join-Path $work 'WorkerArtifacts'), "-p:TheSandboxLauncherUpdatePublicKey=$UpdatePublicKey",
            "-p:TheSandboxLauncherRestoreLockRoot=$(Join-Path $work 'WorkerLocks')") + $common) (Join-Path $logs 'UpdateWorker.log')
        $worker = Join-Path $workerScratch 'TheSandbox.Launcher.UpdateWorker.exe'
        Assert-LauncherPe $worker
        New-Item -ItemType Directory -Path (Join-Path $app 'LauncherUpdate') -Force | Out-Null
        Copy-Item -LiteralPath $worker -Destination (Join-Path $app $workerEntry)
    }

    foreach ($entry in Get-ChildItem -LiteralPath $app -Force -Recurse) {
        if ($entry.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
            $entry.Name -in @('Game.exe', 'Game_Data', 'auth.local.json', 'saves', 'schematics', 'UserSettings', 'directory.key') -or
            $entry.Extension -in @('.pem', '.key', '.p12', '.pfx', '.cs', '.csproj')) {
            throw "В комплект лаунчера попал посторонний файл: $($entry.FullName)"
        }
        if (-not $entry.PSIsContainer -and $entry.Extension -ieq '.pdb') { [IO.File]::Delete($entry.FullName) }
    }
    $dependencies = Get-Content -LiteralPath (Join-Path $app 'CollapseLauncher.deps.json') -Raw | ConvertFrom-Json -AsHashtable
    if ($dependencies.libraries.Keys -match '^FFmpegInteropX(?:[./]|$)') {
        throw 'В графе зависимостей лаунчера остался FFmpegInteropX.'
    }
    foreach ($entry in Get-ChildItem -LiteralPath $app -Force -File -Recurse) {
        if (Test-LauncherFFmpegPath ([IO.Path]::GetRelativePath($app, $entry.FullName))) {
            throw "В комплект лаунчера попал компонент FFmpeg: $($entry.FullName)"
        }
    }

    $executable = Join-Path $app 'CollapseLauncher.exe'
    $nativePlugin = Join-Path $module 'TheSandbox.Plugin.dll'
    Assert-LauncherPe $executable
    Assert-LauncherPe $nativePlugin -NativePlugin
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($executable).ProductName -cne 'TheSandbox Launcher' -or
        (Get-Content -LiteralPath (Join-Path $module 'manifest.json') -Raw | ConvertFrom-Json).MainLibraryName -cne 'TheSandbox.Plugin.dll') {
        throw 'Исполняемый файл или встроенный плагин содержит неверную идентичность продукта.'
    }

    $packTitle = if ($AcceptanceFixture) { 'TheSandbox Launcher Acceptance' }
        elseif ($Fixture) { 'TheSandbox Launcher Test Fixture' } else { 'TheSandbox Launcher' }
    Invoke-LauncherTool $Vpk @('pack', '--skip-updates', '-u', $packageId, '-v', $Version, '-r', 'win-x64', '-c', $channel,
        '-p', $app, '-o', $prepared, '-e', 'CollapseLauncher.exe', '--packTitle', $packTitle, '--icon', $launcherIcon,
        '--packAuthors', 'TheSandbox Game', '--delta', 'None', '--skipVeloAppCheck') (Join-Path $logs 'Velopack.log')

    $archive = Join-Path $prepared 'TheSandbox_Launcher_Windows.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
    $package = Join-Path $prepared "$packageId-$Version-$channel-full.nupkg"
    $portable = Join-Path $prepared "$packageId-$channel-Portable.zip"
    $setup = Join-Path $prepared "$packageId-$channel-Setup.exe"
    $entries = @('CollapseLauncher.exe', 'auth.json', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'Licenses/SharpHPatchZ-LICENSE.txt',
        'Plugins/TheSandbox.Plugin/manifest.json', 'Plugins/TheSandbox.Plugin/TheSandbox.Plugin.dll')
    $entries += $appSdkNotices
    if ($hasWorker) { $entries += $workerEntry }
    Assert-LauncherArchive $archive $entries
    Assert-LauncherArchive $package (@("$packageId.nuspec") + @($entries | ForEach-Object { "lib/app/$_" }))
    Assert-LauncherPackageMetadata $package $packageId $Version $channel
    Assert-LauncherArchive $portable (@('Update.exe', '.portable') + @($entries | ForEach-Object { "current/$_" }))
    Assert-LauncherPe $setup

    $hashes = [ordered]@{}
    foreach ($artifact in @($archive, $portable, $setup, $package)) {
        $hashes[(Split-Path -Leaf $artifact)] = (Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    $hashes.GetEnumerator() | ForEach-Object { "$($_.Value)  $($_.Key)" } |
        Set-Content -LiteralPath (Join-Path $prepared 'SHA256SUMS.txt') -Encoding utf8

    [ordered]@{
        schemaVersion = 1; packageId = $packageId; version = $Version; channel = $channel; platform = 'win-x64'
        artifactMode = $(if ($Fixture) { 'Fixture' } else { 'Release' }); updateWorkerIncluded = $hasWorker
        createdAt = [DateTimeOffset]::UtcNow.ToString('O'); launcherCommit = (& git rev-parse HEAD | Select-Object -Last 1)
        workspaceCommit = (& git -C $source rev-parse HEAD | Select-Object -Last 1)
        launcherHasLocalChanges = [bool](& git status --porcelain)
        workspaceHasLocalChanges = [bool](& git -C $source status --porcelain)
        dotnet = $actualDotnet; velopack = $velVersion; fullPackage = (Split-Path -Leaf $package)
        sources = [ordered]@{
            authentication = $auth; distribution = $distribution; distributionKeySha256 = $distributionFingerprint
            updateFeed = $feed; updateKeySha256 = $updateFingerprint
        }
        sha256 = $hashes
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $prepared 'BuildManifest.json') -Encoding utf8

    Publish-LauncherDirectory $buildRoot $prepared $destination
    Write-Host "Журналы сборки: $logs"
    Write-Output $destination
}
finally {
    Pop-Location
    foreach ($name in $previousEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name])
    }
}
