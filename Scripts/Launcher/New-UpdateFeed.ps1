#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BuildDirectory,
    [Parameter(Mandatory)][string]$SigningKeyPem,
    [string]$BuildRoot,
    [string]$OutputDirectory,
    [string]$ReleaseNotesFile,
    [ValidateRange(1, 90)][int]$ValidityDays = 30,
    [switch]$Fixture
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$buildRoot = Get-LauncherBuildRoot $source $BuildRoot
$build = Resolve-LauncherBuildPath $buildRoot $BuildDirectory
$destination = Resolve-LauncherBuildPath $buildRoot $(if ($OutputDirectory) { $OutputDirectory } else { Join-Path $build 'UpdateFeed' })
if (Test-Path -LiteralPath $destination) { throw 'Выберите новый каталог для подписанной выдачи.' }

$manifest = Read-LauncherBuildManifest $build
$packageId = if ($Fixture -and $manifest.packageId -ceq 'TheSandbox.Launcher.Acceptance') {
    'TheSandbox.Launcher.Acceptance'
} else { 'TheSandbox.Launcher' }
if ($manifest.schemaVersion -ne 1 -or $manifest.packageId -cne $packageId -or
    $manifest.channel -cne 'thesandbox-stable' -or $manifest.platform -cne 'win-x64' -or
    $manifest.version -notmatch '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$' -or
    $manifest.fullPackage -cne "$packageId-$($manifest.version)-thesandbox-stable-full.nupkg") {
    throw 'Не удалось определить подготовленный пакет TheSandbox Launcher.'
}
if ($Fixture) {
    $verification = Join-Path $buildRoot 'Verification'
    if ($manifest.artifactMode -cne 'Fixture' -or -not $build.StartsWith($verification + '\', [StringComparison]::OrdinalIgnoreCase) -or
        -not $destination.StartsWith($verification + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Подписание fixture допускается только для проверочных каталогов внутри Builds/Verification.'
    }
}
elseif ($manifest.artifactMode -cne 'Release' -or $manifest.updateWorkerIncluded -ne $true) {
    throw 'Для выпуска требуется распространяемый комплект с Launcher Update Worker.'
}
$fileName = $manifest.fullPackage
$package = Get-Item -LiteralPath (Join-Path $build $fileName) -Force
if ($package.PSIsContainer -or $package.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
    $package.Length -le 0 -or $package.Length -gt 1GB) { throw 'Неверный тип или размер пакета обновления.' }
$expected = $manifest.sha256.psobject.Properties[$fileName].Value
if ($expected -cnotmatch '^[0-9a-f]{64}$' -or (Get-FileHash -LiteralPath $package.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -cne $expected) {
    throw 'SHA-256 пакета отличается от результатов сборки.'
}

$notes = ''
if ($ReleaseNotesFile) {
    $noteFile = Get-Item -LiteralPath $ReleaseNotesFile -Force
    if ($noteFile.PSIsContainer -or $noteFile.Length -gt 16KB) { throw 'Описание выпуска должно быть текстовым файлом до 16 КиБ.' }
    $notes = [IO.File]::ReadAllText($noteFile.FullName)
    if ([Text.Encoding]::UTF8.GetByteCount($notes) -gt 16KB) { throw 'Описание выпуска в UTF-8 превышает 16 КиБ.' }
}

$keyFile = Get-Item -LiteralPath $SigningKeyPem -Force
if ($keyFile.PSIsContainer -or $keyFile.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or $keyFile.Length -gt 16KB) {
    throw 'Укажите файл закрытого ключа для этого выпуска.'
}
$published = [DateTimeOffset]::UtcNow
$metadata = [ordered]@{
    schemaVersion = 1; packageId = $manifest.packageId; channel = $manifest.channel; platform = $manifest.platform
    version = $manifest.version; fileName = $fileName; size = $package.Length; sha256 = $expected
    publishedAt = $published.ToUnixTimeSeconds(); expiresAt = $published.AddDays($ValidityDays).ToUnixTimeSeconds(); notes = $notes
}
$payload = [Text.Encoding]::UTF8.GetBytes(($metadata | ConvertTo-Json -Compress))
if ($payload.Length -gt 32KB) { throw 'Метаданные выпуска превышают 32 КиБ.' }
$prefix = [Text.Encoding]::ASCII.GetBytes("TheSandbox.Launcher.Update.v1`n")
$signed = [byte[]]::new($prefix.Length + $payload.Length)
[Array]::Copy($prefix, 0, $signed, 0, $prefix.Length)
[Array]::Copy($payload, 0, $signed, $prefix.Length, $payload.Length)

$key = [System.Security.Cryptography.ECDsa]::Create()
try {
    $key.ImportFromPem([IO.File]::ReadAllText($keyFile.FullName))
    $public = [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo())
    $fingerprint = Get-LauncherPublicKeyFingerprint $public 'SigningKeyPem'
    if ($fingerprint -cne $manifest.sources.updateKeySha256) {
        throw 'Открытый ключ не совпадает с закреплённым ключом самообновления в отчёте сборки.'
    }
    $signature = [Convert]::ToBase64String($key.SignData($signed, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation))
}
finally { $key.Dispose() }

$staging = Resolve-LauncherBuildPath $buildRoot (Join-Path '.launcher-work' ('feed-' + [Guid]::NewGuid().ToString('N')))
New-Item -ItemType Directory -Path $staging -Force | Out-Null
$stagedPackage = Join-Path $staging $fileName
Copy-Item -LiteralPath $package.FullName -Destination $stagedPackage
if ((Get-FileHash -LiteralPath $stagedPackage -Algorithm SHA256).Hash.ToLowerInvariant() -cne $expected) {
    throw 'Пакет изменился при подготовке подписанной выдачи.'
}
Assert-LauncherPackageMetadata $stagedPackage $manifest.packageId $manifest.version $manifest.channel
[IO.File]::WriteAllBytes((Join-Path $staging 'latest.json'), $payload)
[IO.File]::WriteAllText((Join-Path $staging 'latest.sig'), $signature, [Text.Encoding]::ASCII)
New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
[void](Resolve-LauncherBuildPath $buildRoot $staging)
[void](Resolve-LauncherBuildPath $buildRoot $destination)
[IO.Directory]::Move($staging, $destination)
Write-Output $destination
