function Get-LauncherHttpsAddress {
    param([string]$Value, [string]$Parameter, [switch]$Feed)

    $uri = $null
    if (-not [Uri]::IsWellFormedUriString($Value, [UriKind]::Absolute) -or
        -not [Uri]::TryCreate($Value, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or
        -not $uri.Host -or $uri.GetComponents([UriComponents]::UserInfo -bor [UriComponents]::KeepDelimiter,
            [UriFormat]::UriEscaped) -or $uri.Query -or $uri.Fragment -or $uri.AbsoluteUri -match '[;,%]') {
        throw "Параметр $Parameter должен содержать HTTPS-адрес."
    }
    if ($Feed) {
        if ($uri.AbsolutePath -eq '/' -or -not $uri.AbsolutePath.EndsWith('/')) {
            throw "Параметр $Parameter должен указывать на отдельный каталог HTTPS с завершающим '/'."
        }
    }
    elseif ($uri.AbsolutePath -ne '/') {
        throw "Параметр $Parameter должен указывать на корень HTTPS-сервера."
    }
    return $uri.AbsoluteUri
}

function Get-LauncherPublicKeyFingerprint {
    param([string]$Value, [string]$Parameter)

    $key = [System.Security.Cryptography.ECDsa]::Create()
    try {
        if ($Value.Length -gt 256) { throw 'Превышен размер открытого ключа.' }
        $bytes = [Convert]::FromBase64String($Value)
        $read = 0
        $key.ImportSubjectPublicKeyInfo($bytes, [ref]$read)
        if ($read -ne $bytes.Length -or [Convert]::ToBase64String($bytes) -cne $Value -or
            $key.ExportParameters($false).Curve.Oid.Value -ne '1.2.840.10045.3.1.7') {
            throw 'Неверный формат ключа.'
        }
        return [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    }
    catch { throw "Укажите в $Parameter открытый ключ P-256 в каноническом формате Base64 SPKI." }
    finally { $key.Dispose() }
}

function Get-LauncherBuildRoot {
    param([string]$ProjectRoot, [string]$BuildRoot, [switch]$Create)

    $path = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($(if ($BuildRoot) { $BuildRoot } else { 'Builds' }), $ProjectRoot))
    $volume = [IO.Path]::GetPathRoot($path)
    if ($volume -notmatch '^[A-Za-z]:\\$' -or $path -eq $volume -or
        [IO.DriveInfo]::new($volume).DriveType -eq [IO.DriveType]::Network) {
        throw 'Корень сборок должен быть отдельным локальным каталогом.'
    }
    for ($directory = [IO.DirectoryInfo]::new($path); $null -ne $directory; $directory = $directory.Parent) {
        if ($directory.Exists -and $directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw "Корень сборок содержит перенаправление: $($directory.FullName)"
        }
    }
    if ($Create) { [void][IO.Directory]::CreateDirectory($path) }
    if (-not (Test-Path -LiteralPath $path -PathType Container)) { throw "Корень сборок недоступен: $path" }
    return $path
}

function Resolve-LauncherBuildPath {
    param([string]$Root, [string]$Path)

    $rootPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Root))
    $fullPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path, $rootPath))
    $rootPrefix = $rootPath + [IO.Path]::DirectorySeparatorChar
    if (-not $fullPath.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase) -or $fullPath.Substring($rootPrefix.Length).Contains(':')) {
        throw 'Каталог лаунчера должен находиться внутри Builds этого проекта.'
    }
    $current = $rootPath
    foreach ($component in $fullPath.Substring($rootPrefix.Length).Split([IO.Path]::DirectorySeparatorChar)) {
        if ($component.EndsWith('.') -or $component.EndsWith(' ')) {
            throw 'Путь сборки содержит неоднозначное имя Windows.'
        }
        $current = Join-Path $current $component
        $item = Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
        if ($null -ne $item -and (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
            throw "Каталог сборки содержит перенаправление или файл: $current"
        }
    }
    return $fullPath
}

function Invoke-LauncherTool {
    param([string]$Command, [string[]]$Arguments, [string]$Log)

    & $Command @Arguments 2>&1 | Tee-Object -FilePath $Log | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE -ne 0) {
        throw "Команда сборки завершилась с кодом $LASTEXITCODE. Журнал: $Log"
    }
}

function Assert-LauncherPe {
    param([string]$Path, [switch]$NativePlugin)

    $stream = [IO.File]::OpenRead($Path)
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if ($pe.PEHeaders.CoffHeader.Machine -ne [System.Reflection.PortableExecutable.Machine]::Amd64 -or
                ($NativePlugin -and ($pe.HasMetadata -or $pe.PEHeaders.PEHeader.ExportTableDirectory.Size -le 0))) {
                throw "Не удалось подтвердить Windows x64 или NativeAOT для $Path."
            }
        }
        finally { $pe.Dispose() }
    }
    finally { $stream.Dispose() }
}

function Test-LauncherFFmpegPath([string]$Path) {
    return $Path -match '(?:^|[/\\])(?:ffmpeg(?:[/\\]|\.exe$)|ffplay\.exe$|ffprobe\.exe$|ffmpeginteropx[^/\\]*|(?:avcodec|avdevice|avfilter|avformat|avutil|postproc|swresample|swscale)(?:-\d+)?\.dll$)'
}

function Assert-LauncherArchive {
    param([string]$Archive, [string[]]$RequiredEntries)

    $zip = [IO.Compression.ZipFile]::OpenRead($Archive)
    try {
        foreach ($entry in $RequiredEntries) {
            if ($null -eq $zip.GetEntry($entry)) { throw "В архиве отсутствует $entry. Файл: $Archive" }
        }
        foreach ($entry in $zip.Entries) {
            if (Test-LauncherFFmpegPath $entry.FullName) {
                throw "В архив лаунчера попал компонент FFmpeg $($entry.FullName). Файл: $Archive"
            }
        }
    }
    finally { $zip.Dispose() }
}

function Assert-LauncherPackageMetadata {
    param([string]$Package, [string]$PackageId, [string]$Version, [string]$Channel)

    $zip = [IO.Compression.ZipFile]::OpenRead($Package)
    try {
        $nuspecs = @($zip.Entries | Where-Object { $_.FullName.EndsWith('.nuspec', [StringComparison]::OrdinalIgnoreCase) })
        if ($nuspecs.Count -ne 1 -or $nuspecs[0].FullName -cne "$PackageId.nuspec" -or $nuspecs[0].Length -gt 32KB) {
            throw 'Пакет Velopack содержит неверный nuspec.'
        }
        $config = [Xml.XmlReaderSettings]::new()
        $config.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $config.MaxCharactersInDocument = 32KB
        $file = $nuspecs[0].Open()
        try {
            $reader = [Xml.XmlReader]::Create($file, $config)
            try {
                $xml = [Xml.XmlDocument]::new()
                $xml.Load($reader)
            }
            finally { $reader.Dispose() }
        }
        finally { $file.Dispose() }
        $metadata = $xml.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
        if ($null -eq $metadata) { throw 'В nuspec отсутствуют метаданные продукта.' }
        foreach ($expected in @{ id = $PackageId; version = $Version; channel = $Channel }.GetEnumerator()) {
            $elements = @($metadata.SelectNodes("*[local-name()='$($expected.Key)']"))
            if ($elements.Count -ne 1 -or $elements[0].InnerText -cne $expected.Value) {
                throw "Поле $($expected.Key) в nuspec не соответствует выпускаемому комплекту."
            }
        }
    }
    finally { $zip.Dispose() }
}

function Read-LauncherBuildManifest {
    param([string]$Directory)

    $item = Get-Item -LiteralPath (Join-Path $Directory 'BuildManifest.json') -Force -ErrorAction SilentlyContinue
    if ($null -eq $item -or $item.PSIsContainer -or $item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        $item.Length -le 0 -or $item.Length -gt 128KB) {
        throw "Каталог не содержит допустимый отчёт сборки лаунчера: $Directory"
    }
    return Get-Content -LiteralPath $item.FullName -Raw | ConvertFrom-Json
}

function Publish-LauncherDirectory {
    param([string]$BuildRoot, [string]$Prepared, [string]$Destination)

    $Prepared = Resolve-LauncherBuildPath $BuildRoot $Prepared
    $Destination = Resolve-LauncherBuildPath $BuildRoot $Destination
    $backup = $null
    New-Item -ItemType Directory -Path (Split-Path -Parent $Destination) -Force | Out-Null
    if (Test-Path -LiteralPath $Destination) {
        if ((Read-LauncherBuildManifest $Destination).packageId -cne 'TheSandbox.Launcher') {
            throw "Укажите новый OutputDirectory. Существующий каталог не опознан как сборка лаунчера: $Destination"
        }
        $name = (Split-Path -Leaf $Destination) + '-' + [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ') + '-' + [Guid]::NewGuid().ToString('N')
        $backup = Resolve-LauncherBuildPath $BuildRoot (Join-Path '.launcher-previous' $name)
        New-Item -ItemType Directory -Path (Split-Path -Parent $backup) -Force | Out-Null
        try { [IO.Directory]::Move($Destination, $backup) }
        catch { throw "Каталог предыдущей сборки занят или недоступен. Проверьте запущенные процессы: $Destination" }
    }
    try { [IO.Directory]::Move($Prepared, $Destination) }
    catch {
        if ($backup -and -not (Test-Path -LiteralPath $Destination)) {
            [void](Resolve-LauncherBuildPath $BuildRoot $backup)
            [void](Resolve-LauncherBuildPath $BuildRoot $Destination)
            [IO.Directory]::Move($backup, $Destination)
        }
        throw
    }
    if ($backup) { Write-Host "Предыдущий комплект сохранён: $backup" }
}
