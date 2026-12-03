# Этап 63. Лицензии Windows-комплекта лаунчера

Проверен локальный комплект `1.84.9`, `win-x64`, режим `Fixture`. Манифест указывает ревизию лаунчера `b0c3bbb6f6ce9c1fa42a43d61eb3f3a6e8b12186` и локальные изменения на момент сборки. Update Worker отсутствует. Для допуска к распространению потребуется проверка заново на финальном комплекте с Update Worker и всеми материалами лицензий.

## Проверенный состав

В каталоге `Launcher` 621 файл. SHA-256 всех файлов совпали в основном ZIP. В распакованном содержимом полного пакета Velopack и Portable ZIP из этих файлов отсутствует только `createdump.exe`. В Portable ZIP дополнительно присутствует `Update.exe`. SHA-256 основного ZIP, полного пакета Velopack, Portable ZIP и Setup совпали с `BuildManifest.json`. Внутреннее содержимое Setup отдельно не извлекалось.

| Компонент | Фактическое содержимое и подтверждение | Состояние уведомлений |
| --- | --- | --- |
| Collapse | Лицензия MIT из форка лежит в корне. | Файлы `LICENSE` и `LICENSE.rtf` в комплекте. |
| Hi3Helper.Plugin.Core | Сборка `1.84.9+842656cb1815b7452805f0de636d790b817e549e`. MIT из `Hi3Helper.Plugin.Core/LICENSE` в той же Git-ревизии. | В комплекте не найден отдельный точный текст с авторством этого SDK. |
| Hi3Helper.Http | FileVersion `2.0.2`, ProductVersion содержит Git SHA `b0980bdbde699b76e786159c93a6de0a83bc2c6d`. MIT из `Hi3Helper.Http/LICENSE`. | В комплекте не найден отдельный точный текст с авторством библиотеки. |
| 7-Zip и SevenZipExtractor | `Lib/7z.dll` версии `25.01`, SHA-256 `5163772eb4b752d9845c336faca141f93811ce80c80a2bf37fdaf809b86c7825`, совпадает с DLL из `SevenZipExtractor/SevenZipExtractor/Lib`. Обёртка имеет отдельную MIT-лицензию. | Не найдено уведомление 7-Zip с применимыми LGPL, BSD 2/3-Clause и ограничением unRAR. Добавить точный комплект условий и доступ к исходникам версии `25.01`, а также уведомление обёртки. [Лицензия 7-Zip](https://www.7-zip.org/license.txt) · [Релиз 25.01](https://github.com/ip7z/7zip/releases/tag/25.01) |
| Velopack | `Velopack.dll` `1.2.161+92d6a1c`. Версия и Git SHA подтверждены PE и `.nuspec`. В пакетах есть `RestartAgent.exe`, Portable ZIP дополнительно содержит `Update.exe`. | Общий список ссылается на `0.0.1298`. Приложить MIT-текст и авторство из версии `1.2.161` к поставляемым компонентам. [Текст на точной ревизии](https://github.com/velopack/velopack/blob/92d6a1c91716729d449034df5c50307dcce39493/LICENSE) |
| SharpHPatchZ | `3.1.2+1eccafc596b02c761492073f49274e1d125241ca`. `Licenses/SharpHPatchZ-LICENSE.txt` совпадает с сохранённой копией, SHA-256 `d731f364a1f3f6f57d2c6e60a101a7baa36d360afb2c511a86dd0af05c8321b5`. | MIT в комплекте. Общий список содержит прежнее имя и старую версию `SharpHDiffPatch.Core`. Исполняемых `hdiffz` или `hpatchz` в клиентской поставке не обнаружено. [MIT SharpHPatchZ 3.1.2](https://raw.githubusercontent.com/CollapseLauncher/SharpHDiffPatch.Core/1eccafc596b02c761492073f49274e1d125241ca/LICENSE) |
| FFmpegInteropX | `FFmpegInteropX/2.1.0.81200` и `Desktop.Lib/2.1.0`. `FFmpegInteropX.DotNet.dll` содержит Git SHA `841fc8e79346a235906f1dbd45be53034b2e2f52`. | Есть ссылка на Apache-2.0 в `Assets/Licenses/FFmpegInteropX/Homepage`. Полного текста для получателей в проверенном комплекте не обнаружено. [Apache-2.0 на точной ревизии](https://raw.githubusercontent.com/FFmpegInteropX/FFmpegInteropX/841fc8e79346a235906f1dbd45be53034b2e2f52/LICENSE) |
| Кодеки изображений | `heif.dll`, `jxl.dll` и `webp.dll` побайтово совпадают с Windows x64 DLL из PhotoSauce `Libheif/1.23.5-preview1`, `Libjxl/0.12.0-preview1` и `Libwebp/1.6.0-preview1`. Также поставляются `webpdemux.dll` и `webpmux.dll`. | У пакетов есть собственные `license` и `third-party-notices`. Скопировать применимые уведомления и проверить соответствующие исходники нативных компонентов. Лицензия MIT обёртки сама по себе не покрывает нативный состав. |
| Увеличение изображений и OpenMP | `Lib/waifu2x-ncnn-vulkan.dll`, `Lib/libomp140.x86_64.dll` и `waifu2x-ncnn-vulkan.commitinfo` с ревизией `c0333749a725a96c662124cf59fded393d011792`. Есть `CollapseLauncher/StaticLib/buildScript/build_staticlib.bat` и патчи. | Общий документ отсылает к лицензиям Waifu2X и LLVM. Нужна сверка точных уведомлений для поставляемых DLL и зависимостей сборки, включая ncnn и glslang. |
| Остальные библиотеки | В JSON отдельно приведены физические файлы и запись `.deps.json` по каждому объявленному пакету. Среди них .NET Runtime `11.0.0`, WebView2 `1.0.4314.35`, Win2D, WinUI Community Toolkit и компоненты распаковки. | Для финального артефакта нужна сверка актуального `THIRD_PARTY_NOTICES` с этим составом. Старый список содержит версии, отличающиеся от поставки, и не подтверждает полноту уведомлений или права на сторонние иллюстрации и знаки. |

## FFmpeg и исходники соответствующей сборки

Фактически загружаемые семь DLL из `Lib/win-x64/ffmpeg` побайтово совпали с одноимёнными файлами из форка `CollapseLauncher/Lib/win-x64/ffmpeg`. Все семь отличаются от DLL в `FFmpegInteropX.Desktop.FFmpeg/8.1.2`, хотя этот пакет заявлен в `.deps.json`. Версия в `av_version_info()` составляет `n8.0.3-37-g5854de7c4-cl-lgplv2_1-deconly-20260803`. Номер `5854de7c4` находится в официальном upstream FFmpeg. Он указывает на базовую ревизию, а происхождение полного набора собранных файлов отдельно требует подтверждения. [Исходная ревизия FFmpeg](https://github.com/FFmpeg/FFmpeg/commit/5854de7c4) · [Ревизия другого FFmpeg из NuGet](https://github.com/FFmpeg/FFmpeg/commit/38b88335f99e76ed89ff3c93f877fdefce736c13)

| DLL | Экспортируемая версия |
| --- | --- |
| `avcodec-62.dll` | `62.11.103` |
| `avdevice-62.dll` | `62.1.103` |
| `avfilter-11.dll` | `11.4.103` |
| `avformat-62.dll` | `62.3.103` |
| `avutil-60.dll` | `60.8.103` |
| `swresample-6.dll` | `6.1.103` |
| `swscale-9.dll` | `9.1.103` |

Все семь экспортов лицензии возвращают `LGPL version 2.1 or later`. У всех совпадает экспортируемая конфигурация. Она совпадает с `build_config` после обрезки завершающего пробела и содержит `--enable-shared`, `--disable-gpl`, `--disable-nonfree`, `--disable-libx264`, а также `--enable-libmp3lame`, `--enable-libopus`, `--enable-libvpx` и `--enable-libdav1d`. Файл `COPYING.LGPLv2.1` присутствует. Исходники соответствующей сборки, точные ревизии и условия внешних библиотек, патчи и процедура получения этой MinGW-сборки в комплекте не найдены. До распространения связать конкретные бинарники с исходниками всех соответствующих частей и обеспечить доступ к ним, уведомление пользователю и возможность подмены LGPL-библиотек согласно выбранному способу соблюдения лицензии. Указание версии пакета из `.deps.json` эту проверку не закрывает. [Руководство проекта FFmpeg по LGPL](https://ffmpeg.org/legal.html)

## Windows App SDK и условия выпуска

`Microsoft.WindowsAppRuntime.dll`, `Microsoft.ui.xaml.dll` и `Microsoft.UI.Xaml.Controls.dll` побайтово совпали с x64-файлами из `microsoft.windowsappsdk.runtime/2.6.5/tools/MSIX/win10-x64/Microsoft.WindowsAppRuntime.2.msix`. Это self-contained WinUI-комплект. В `microsoft.windowsappsdk/2.6.5`, `microsoft.windowsappsdk.runtime/2.6.5` и других соответствующих NuGet-пакетах есть `license.txt`, а у runtime и WinUI также подтверждён `NOTICE.txt`. Проверенный комплект содержит старую запись Windows App SDK `1.8.251106002` в `THIRD_PARTY_NOTICES.md`. Отдельных точных документов версии `2.6.5` среди упакованных уведомлений не обнаружено. [Развёртывание Microsoft Windows App SDK self-contained](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)

В § 3 `MICROSOFT SOFTWARE LICENSE TERMS` из точного NuGet-пакета предусмотрено распространение файлов, которые пакет помещает в состав приложения, в том числе в self-contained режиме, с условиями для распространителя и конечных пользователей. § 4 требует сохранять уведомления Microsoft и её поставщиков. Блокер выпуска состоит в актуализации точных условий и уведомлений пакетов и в подтверждении того, как дистрибьюторы и конечные пользователи соглашаются с требуемыми условиями. `LICENSE.rtf` проверенного комплекта содержит MIT-текст, а подтверждения этого шага установки здесь нет.

## Повторная проверка

Команда запуска из корня проекта в Windows x64 PowerShell 7.

```powershell
pwsh -File Scripts/Launcher/LicenseInventory.ps1 `
  -BuildRoot 'C:\TheSandbox\Builds' `
  -PackageDirectory 'Verification/Stage19LauncherPackage/TheSandbox_Launcher_Windows' `
  -NuGetPackages 'Verification/CollapseLauncher19/nuget/packages' `
  -ProbeFFmpeg
```

Скрипт сохраняет `Verification/LauncherLicense63/inventory.json` внутри корня сборок. По умолчанию используется `Builds` внутри Launcher. Параметр `-ProbeFFmpeg` вызывает экспорты DLL из указанного доверенного локального комплекта. В отчёте сохраняются точный ответ экспортов, версии PE, SHA-256 файлов, заявленные пакеты и результаты сверки с тремя архивами. При проверке кандидата на выпуск следует использовать его артефакты и локальный NuGet-кэш его сборки.

## Профиль TheSandbox после аудита

Базовая ревизия FFmpeg 5854de7c4 подтверждена, а исходники всех компонентов, патчи и процедура, соответствующие сборке Collapse `n8.0.3-37-g5854de7c4-cl-lgplv2_1-deconly-20260803`, не подтверждены. В профиле `TheSandboxProduct=true` сборка исключает FFmpegInteropX, нативные DLL, их файлы и команды установки, подключения и обнаружения. Для воспроизведения видео остается Windows Media Foundation, а для изображений остаются действующие декодеры. Форматы видео зависят от кодеков Windows. Обычная сборка исходного профиля Collapse по-прежнему включает FFmpeg. [Требования проекта FFmpeg к распространению](https://ffmpeg.org/legal.html)

Сборка комплекта TheSandbox запрещает файлы FFmpeg в дереве поставки, ZIP, полном пакете Velopack и Portable ZIP и проверяет отсутствие FFmpegInteropX в `.deps.json`. Она также требует `license.txt` и `NOTICE.txt` Windows App SDK Runtime точной версии из графа зависимостей. Оба документа из официального NuGet-пакета копируются в `Licenses` и входят в обязательные файлы каждого из этих трёх архивов. [Пакет Microsoft.WindowsAppSDK.Runtime 2.6.5](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.Runtime/2.6.5)

| Документ Runtime 2.6.5 | SHA-256 исходных байтов |
| --- | --- |
| `license.txt` | `5b11e6347756e40fe0274bc08c97f89201b94f0d50181a09a00f1f4740840501` |
| `NOTICE.txt` | `572b43d41dea717dae7dc5de69acb20a74df025e8f5a3c0aa6f7bca02615e23c` |

В § 3(a)(i) лицензии описано распространение файлов, добавленных Microsoft Windows App SDK к приложению. § 3(b) требует существенной основной функциональности приложения, согласия дистрибьюторов и внешних пользователей на условия с достаточной защитой Microsoft и её кода, а также обязательства по возмещению со стороны распространителя. § 4(c) регулирует сохранность уведомлений. `NOTICE.txt` включает уведомления о сторонних компонентах и порядок получения доступных исходников через Microsoft. Наличие файлов в поставке подтверждает упаковку уведомлений. Подтверждение условий для дистрибьюторов и внешних пользователей остаётся отдельной задачей выпуска.

Для конечного пользователя предложен единый экран принятия согласованных условий до открытия основного интерфейса при первом запуске из Setup, Portable ZIP и обычного ZIP. Сохраняется идентификатор или хеш принятой редакции, который проверяется и после обновления. Проверка должна охватывать также запуск из ярлыка и в трей. Текущий `Setup.exe` Velopack запускается в один клик, а `--instLicense` относится к отдельному MSI. Поток принятия и условия выпуска подлежат отдельному согласованию. [Документация установщиков Velopack](https://docs.velopack.io/packaging/installer)

Проверочный комплект 1.84.9 с Update Worker сохранён в `Builds/Verification/LauncherMedia63/Fixture` общего Workspace. Инвентарь `Builds/Verification/LauncherMedia63/Inventory/inventory.json` подтверждает 605 файлов, 72 объявленных пакета, отсутствие FFmpeg и совпадение обоих документов Runtime с NuGet. Полный пакет Velopack побайтово совпал со встроенным пакетом в Setup. Как и в исходной поставке, `createdump.exe` есть в обычном ZIP, а Velopack исключает его из Portable ZIP и полного пакета. Воспроизведение видео и установка на этом стенде не запускались.
