# Сборка TheSandbox Launcher для Windows

Скрипт [Build-Launcher.ps1](../Build-Launcher.ps1) запускается из репозитория Launcher. Инициализируйте зависимости через `git submodule update --init --recursive`. Используйте .NET SDK `11.0.100` из `global.json`, MSVC x64, Windows SDK, PowerShell 7.3 или новее и `vpk` версии `1.2.161`. WinUI использует self-contained Windows App SDK `2.6.5`. Контракты Distribution восстанавливаются из [локального NuGet-источника](../../Dependencies/NuGetFeed/README.md), зафиксированного в Launcher.

```powershell
pwsh -File Scripts/Build-Launcher.ps1 `
  -DistributionOrigin 'https://distribution.example.org/' `
  -DistributionPublicKey $distributionSpki `
  -UpdateFeed 'https://releases.example.org/launcher-updates/windows-x64/' `
  -UpdatePublicKey $launcherSpki
```

`$distributionSpki` и `$launcherSpki` содержат открытые ключи P-256 в каноническом формате Base64 SPKI. Они встраиваются в плагин Distribution и приложение лаунчера соответственно. `-AuthOrigin` задаёт HTTPS-адрес авторизации и публичных новостей. Значение по умолчанию берётся из `auth.example.json`.

При запуске через TheSandbox Launcher игра получает HTTPS-адрес из конфигурации лаунчера по локальному именованному каналу с проверкой процессов. Адрес передаётся и при выходе из аккаунта лаунчера. Если лаунчер получил одноразовый билет, игра автоматически входит в тот же аккаунт. Клиент с управлением аккаунтом через лаунчер показывает при ошибке окно с просьбой проверить вход в лаунчере и перезапустить игру. При прямом запуске `Game.exe` доступна обычная форма входа, а адрес берётся из игрового `auth.json`. Для передачи адреса нужны клиент и лаунчер с версией 2 протокола запуска.

`-Version` позволяет явно указать стабильный номер выпуска вида `1.2.3`. По умолчанию используется версия проекта лаунчера. `-OutputDirectory` принимает путь внутри корня сборок. По умолчанию это `Builds` внутри Launcher. Для общего каталога проекта укажите `-BuildRoot 'C:\TheSandbox\Builds'`. При успешной пересборке предыдущий комплект переносится целиком в `.launcher-previous`. Если каталог занят, сборка сообщает об этом, а предыдущий комплект остаётся на месте. Журналы и изолированные NuGet lock-файлы находятся в `.launcher-work`.

Для проверочной сборки используйте `-Fixture -OutputDirectory 'Verification/LauncherFixture'` и тестовые адреса и ключи. Такой комплект содержит пометку `Fixture` в отчёте сборки. Его подпись для локального стенда требует явного `-Fixture` у `New-UpdateFeed.ps1`. Добавьте `-AcceptanceFixture`, когда нужна установка рядом с обычным лаунчером. Этот вариант использует свой идентификатор Velopack и отдельный профиль. Все три адреса поставки должны указывать на HTTPS 127.0.0.1.

## Комплект поставки

Комплект создаётся в `Builds/TheSandbox_Launcher_Windows`.

- `Launcher/` и `TheSandbox_Launcher_Windows.zip` содержат самостоятельную сборку Windows x64, встроенный плагин, `auth.json` и лицензионные уведомления. Распакованная сборка запускается через `CollapseLauncher.exe`.
- `TheSandbox.Launcher-thesandbox-stable-Setup.exe` устанавливает лаунчер через Velopack и использует значок TheSandbox. `TheSandbox.Launcher-thesandbox-stable-Portable.zip` содержит портативную установку Velopack.
- `TheSandbox.Launcher-<version>-thesandbox-stable-full.nupkg` содержит полный пакет самообновления лаунчера вместе с плагином. Игра и её сохранения находятся в выбранном пользователем установочном каталоге.
- `BuildManifest.json` и `SHA256SUMS.txt` фиксируют источники, отпечатки открытых ключей, Git-ревизии и SHA-256 артефактов. Лицензия MIT SharpHPatchZ включена в `Launcher/Licenses/SharpHPatchZ-LICENSE.txt`.

Скрипт собирает локальный комплект. Authenticode-подпись установщика оформляется при выпуске. Отдельная подписанная выдача для самообновления создаётся после проверки комплекта.

В распространяемом комплекте вспомогательная программа самообновления размещается по пути `Launcher/LauncherUpdate/TheSandbox.Launcher.UpdateWorker.exe`. Лаунчер запускает её из локального каталога за пределами установки Velopack. Программа проверяет подпись выпуска и SHA-256 пакета своим встроенным открытым ключом, блокирует замену пакета и переименование его каталогов, затем удерживает блокировки до выхода `Update.exe`. Применение доступно при установленной копии Velopack и наличии вспомогательной программы.

## Подписанная выдача самообновления

Запустите [New-UpdateFeed.ps1](New-UpdateFeed.ps1) с PEM-файлом закрытого ключа, соответствующего открытой части `-UpdatePublicKey` из сборки.

```powershell
pwsh -File Scripts/Launcher/New-UpdateFeed.ps1 `
  -BuildDirectory 'TheSandbox_Launcher_Windows' `
  -SigningKeyPem $privateKeyPath `
  -ReleaseNotesFile $releaseNotesPath
```

По умолчанию подписанная выдача появляется в `Builds/TheSandbox_Launcher_Windows/UpdateFeed`. Передайте тот же `-BuildRoot`, если сборка лежит в общем каталоге. В выдаче находятся полный `.nupkg`, `latest.json` и `latest.sig`. Эти три файла размещаются в каталоге, указанном в `-UpdateFeed`. Сначала разместите пакет, затем согласованную пару метаданных и подписи. При кратковременном несовпадении пары проверка обновления пропускает выпуск. Срок действия метаданных задаёт `-ValidityDays`, по умолчанию 30 суток.

Издатель игры использует Publication API модуля Distribution через `Scripts/Build.ps1` в репозитории Game.
