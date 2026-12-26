# CableBridge

[![Build](https://github.com/Flicpix/CableBridge/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/Flicpix/CableBridge/actions/workflows/build.yml)
[![Release](https://img.shields.io/github/v/release/Flicpix/CableBridge?sort=semver)](https://github.com/Flicpix/CableBridge/releases)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

**Интернет с ПК на Android-телефон — по обычному USB-кабелю или по Bluetooth.** Без Wi-Fi, без мобильных данных, без root и без установки драйверов. Аналог [Tetrd](https://tetrd.app/): на компьютере поднимается локальный SOCKS5-мост, на телефоне — VPN-туннель, а трафик между ними идёт через ADB reverse по кабелю (режим **USB**) или через мультиплексированный RFCOMM-канал (режим **Bluetooth**, с версии 1.1).

> *CableBridge shares the PC's internet connection with an Android phone over a USB cable or Bluetooth: a local SOCKS5 bridge on the PC, `adb reverse` over USB (or a multiplexed RFCOMM tunnel over Bluetooth), and a `VpnService` + [hev-socks5-tunnel](https://github.com/heiher/hev-socks5-tunnel) on the phone. Windows client in C# (.NET 8 WinForms), Android app in plain Java, no Gradle, no root.*

## Содержание

- [Возможности](#возможности)
- [Скриншоты](#скриншоты)
- [Как это работает](#как-это-работает)
- [Требования](#требования)
- [Быстрый старт](#быстрый-старт)
- [Скачать готовые сборки](#скачать-готовые-сборки)
- [Сборка из исходников](#сборка-из-исходников)
- [CI и релизы](#ci-и-релизы)
- [Структура репозитория](#структура-репозитория)
- [Безопасность и ограничения](#безопасность-и-ограничения)
- [Решение проблем](#решение-проблем)
- [Лицензия](#лицензия)

## Возможности

- **USB или Bluetooth.** В режиме USB телефону не нужны Wi-Fi, мобильный интернет и Bluetooth — достаточно кабеля. В режиме Bluetooth (1.1+) кабель не нужен вовсе: достаточно, чтобы телефон и ПК были сопряжены, а ADB не используется.
- **Без root.** Обычное приложение: `VpnService`, разрешение на отладку по USB (для USB-режима) или доступ к Bluetooth (для Bluetooth-режима).
- **Весь трафик телефона** — TCP и UDP (DNS, QUIC), IPv4 и IPv6 — уходит через ПК.
- **Понятный интерфейс на русском.** Статус связи с ПК и VPN, счётчики принятого и отправленного, скорость, крупная кнопка подключения.
- **Windows-клиент.** Системный трей, автозапуск моста, запуск при входе в Windows, запуск свёрнутым, журнал событий. Один самодостаточный `CableBridge.exe` (~66 МБ, .NET ставить не нужно).
- **Android-приложение.** Одно окно, никаких лишних разрешений, уведомление в шторке с кнопкой «Отключить», предварительная проверка связи с ПК с подсказкой, если мост ещё не запущен.
- **Быстрая сборка.** APK собирается без Gradle за несколько секунд, Windows-клиент — одной командой `dotnet publish`.

## Скриншоты

| Windows-клиент | Android-приложение |
|:---:|:---:|
| <img src="docs/screenshots/pc.png" width="340" alt="CableBridge для Windows"> | <img src="docs/screenshots/android.png" width="250" alt="CableBridge для Android"> |

## Как это работает

```text
 Телефон                                                           ПК
┌──────────────────────────────┐                        ┌──────────────────────────────┐
│ Приложения → VpnService      │                        │  CableBridge.exe             │
│   hev-socks5-tunnel (TUN)    │                        │   Socks5Server               │
│        │ SOCKS5               │                        │    127.0.0.1:38271           │
│        ▼                     │   adb reverse          │        │                     │
│   127.0.0.1:38271 ───────────┼── tcp:38271 ──────────►│    127.0.0.1:38271           │
└──────────────────────────────┘   (USB-кабель, ADB)    └──────────────┬───────────────┘
                                                                       ▼
                                                                  Интернет
```

- **ПК** (`pc/CableBridge`): приложение на C# / WinForms / .NET 8. Поднимает SOCKS5-сервер только на `127.0.0.1:38271` (порт выбран, чтобы не конфликтовать с v2rayN и другими прокси), следит за подключёнными Android-устройствами через ADB и поддерживает `adb reverse tcp:38271 tcp:38271`.
- **Телефон** (`android/app`): `TunnelService` создаёт VPN-интерфейс (`10.10.0.2/24`, `fd00:1::2/64`, маршруты по умолчанию, DNS `1.1.1.1` / `8.8.8.8`, MTU 1500) и запускает нативный `hev-socks5-tunnel`, который превращает TUN-трафик в SOCKS5-запросы к `127.0.0.1:38271`. UDP передаётся внутри TCP (режим `udp: tcp`, команда SOCKS5 `CMD=5`), поэтому работают DNS и QUIC.
- **Мост** — это `adb reverse`: порт `38271` на телефоне пробрасывается на `127.0.0.1:38271` компьютера. Соединения из интернета к ПК не принимаются, наружу уходит только трафик самого телефона.
- **Статистика** берётся из `TProxyGetStats()` (`hev-socks5-tunnel`): «Принято» — скачано на телефон, «Отправлено» — отправлено с телефона.

### Режим Bluetooth (с версии 1.1)

```text
 Телефон (RFCOMM-сервер)                                  ПК (RFCOMM-клиент)
 VpnService → 127.0.0.1:<свободный порт>                   BluetoothLink
   hev-socks5-tunnel → BluetoothMux ══ RFCOMM ══════════►    │ для каждого потока — TCP
                                                             ▼
                                          127.0.0.1:38271 Socks5Server → Интернет
```

- На телефоне VPN и `hev-socks5-tunnel` работают точно так же, но в Bluetooth-режиме локальный SOCKS5-порт на `127.0.0.1` слушает само приложение CableBridge (свободный порт выбирается при старте, чтобы не конфликтовать с `adb reverse` на 38271, пока кабель подключён). Каждое TCP-соединение приложения (SOCKS5) становится логическим потоком поверх **одного** RFCOMM-сокета: кадры `[тип][id потока][длина][данные]` (OPEN, DATA, CLOSE, PING, PONG, WINDOW; кадр данных — до 64 КБ, обычно порции по 2 КБ; ping каждые 1 с, watchdog 15 с). У каждого потока своё окно отправки 64 КБ: получатель возвращает кредит кадром WINDOW после записи данных в сокет (мелкие пакеты — сразу, крупные — с накоплением до 8 КБ), поэтому медленное или зависшее соединение не блокирует остальные потоки и не рвёт связь по таймауту. Отправка идёт по приоритетам: сначала служебные кадры (PING/PONG, WINDOW, OPEN/CLOSE), затем мелкие DATA-кадры (до 1 КБ — игровые пакеты, DNS, запросы) по кругу между потоками, затем крупные DATA по одному кадру на поток; одна запись в RFCOMM — не больше 2 КБ и без ожидания наполнения. Поэтому мелкий пакет ждёт отправки не дольше одного кадра, а не стоит в очереди за скачиванием. Потоки Bluetooth-канала на телефоне получают повышенный приоритет (`THREAD_PRIORITY_URGENT_DISPLAY`).
- На ПК `BluetoothLink` принимает кадры, демультиплексирует потоки и для каждого открывает обычное TCP-соединение к локальному `Socks5Server` на `127.0.0.1:38271`. SOCKS5 TCP и UDP-в-TCP (`CMD=5`) работают без изменений, поэтому DNS и QUIC тоже работают.
- Роли фиксированы: телефон — RFCOMM-сервер (сервис `CableBridge` с UUID `43b1a7e2-5c2d-4f3e-9b8a-1e6d2c0b7f10`), ПК — клиент. ПК сам находит среди сопряжённых устройств телефон, который предоставляет этот сервис, и подключается; если связь пропала — переподключается автоматически. Телефон при обрыве завершает VPN с сообщением «Соединение с ПК по Bluetooth потеряно» — просто нажмите «Подключить» ещё раз.
- ADB в Bluetooth-режиме не используется, отладка по USB не нужна. Bluetooth-режим можно выключить флажком «Bluetooth-режим (без кабеля)» в настройках ПК — изменения применяются сразу, без перезапуска моста; USB-режим продолжает работать как обычно.
- Пропускная способность Bluetooth-канала (RFCOMM) заметно ниже, чем у USB, — это ограничение самого Bluetooth, а не CableBridge. Базовая задержка Bluetooth тоже выше (десятки миллисекунд), поэтому для игр, чувствительных к пингу, по-прежнему лучше USB-режим; приоритетная отправка в Bluetooth-режиме убирает зависания и ожидание мелких пакетов за скачиванием, но не может сделать RFCOMM быстрее.

## Требования

| | |
|---|---|
| ПК | Windows 10 x64 (19041+) или Windows 11; .NET ставить не нужно |
| Телефон | Android 7.0+ (API 24+), ARM 32/64 бит или x86_64, без root |
| Кабель (режим USB) | USB-кабель с передачей данных (не «только зарядка») |
| На телефоне (режим USB) | Включённая «Отладка по USB» и подтверждённый запрос «Разрешить отладку по USB?» |
| Bluetooth (режим Bluetooth) | Bluetooth-адаптер на ПК; телефон и ПК сопряжены между собой; на Android 12+ приложению нужно разрешение на доступ к устройствам поблизости (`BLUETOOTH_CONNECT`) |

## Быстрый старт

1. Распакуйте релизный архив на ПК и запустите `CableBridge.exe` — мост стартует автоматически.
2. Установите `CableBridge-android.apk` на телефон.
3. Подключите телефон кабелем и подтвердите на телефоне запрос «Разрешить отладку по USB?».
4. Дождитесь на ПК статуса «Подключено» (появится модель телефона).
5. Откройте CableBridge на телефоне, нажмите «Подключить» и разрешите создание VPN-подключения.

Подробная инструкция для пользователя — в [docs/README_RU.txt](docs/README_RU.txt) (этот же файл входит в релизный архив как `README_RU.txt`).

> **Важно:** закройте Tetrd, PdaNet, Vysor и другие программы, которые работают с телефоном через ADB: одновременно с ними CableBridge работать не сможет.

### Режим Bluetooth (без кабеля)

1. Сопрягите телефон с ПК обычным способом (на телефоне: Настройки → Bluetooth → ПК; на ПК: Параметры → Bluetooth и устройства → Добавить устройство). Подтвердите код на обоих устройствах.
2. На ПК убедитесь, что в окне CableBridge отмечен флажок «Bluetooth-режим (без кабеля)» в карточке настроек (по умолчанию включён). Мост перезапускать не нужно.
3. На телефоне в CableBridge переключите режим на «Bluetooth» (переключатель USB | Bluetooth) и нажмите «Подключить». Разрешите доступ к Bluetooth (на Android 12+), при необходимости включите Bluetooth и разрешите создание VPN-подключения.
4. Телефон начнёт ждать ПК (статус «Ожидание подключения ПК по Bluetooth…»). ПК сам найдёт сопряжённый телефон и подключится — на телефоне появится «Подключено», а в окне ПК в блоке Bluetooth — статус подключения.
5. Проверьте интернет на телефоне. Wi-Fi и мобильные данные можно выключить.

Если в окне ПК написано «Bluetooth недоступен», значит система не видит Bluetooth-адаптер или он выключен — USB-режим при этом работает как обычно.

## Скачать готовые сборки

Готовые файлы прикреплены к разделу **[Releases](../../releases)**:

| Файл | Что внутри |
|---|---|
| `CableBridge-<версия>-win64.zip` | `CableBridge.exe`, `platform-tools\adb.exe`, `CableBridge-android.apk`, `README_RU.txt` |
| `CableBridge-android.apk` | только APK — если Windows-клиент уже скачан |

## Сборка из исходников

Нужна Windows-машина (PowerShell 5.1+), интернет для загрузки зависимостей и:

- [.NET SDK 8](https://dotnet.microsoft.com/download/dotnet/8.0);
- JDK 17 (например, Temurin или Microsoft Build of OpenJDK);
- Android SDK: `platforms;android-34`, `build-tools;34.0.0`, `ndk;27.2.12479018`, `platform-tools` — подойдёт Android Studio или `sdkmanager` из command-line tools.

Скрипты сами находят SDK и JDK: параметры `-SdkRoot` и `-JdkHome`, затем переменные `ANDROID_HOME` / `JAVA_HOME`, затем `C:\Android\Sdk` и `C:\Android\jdk17`.

```powershell
# 1. Нативная библиотека hev-socks5-tunnel для arm64-v8a, armeabi-v7a и x86_64
./scripts/build-native.ps1

# 2. APK (aapt2 → javac → d8 → PackApk → zipalign → apksigner)
./scripts/build-android.ps1

# 3. Windows-клиент (self-contained single-file exe)
./scripts/build-pc.ps1

# 4. Портативный релиз: dist\release\CableBridge-1.1.0-win64.zip
./scripts/package-release.ps1
```

Результаты: `dist\CableBridge.exe`, `dist\CableBridge-android.apk`, `dist\release\CableBridge-<версия>-win64.zip`.

| Скрипт | Назначение | Основные параметры |
|---|---|---|
| `scripts/build-native.ps1` | Сборка `libhev-socks5-tunnel.so` через `ndk-build` | `-SdkRoot`, `-NdkVersion`, `-WorkDir`, `-OutDir`, `-Jobs` |
| `scripts/build-android.ps1` | Сборка и подпись APK без Gradle | `-SdkRoot`, `-JdkHome`, `-VersionName`, `-VersionCode`, `-Keystore`, `-KeyAlias`, `-StorePass`, `-KeyPass`, `-OutDir`, `-WorkDir` |
| `scripts/build-pc.ps1` | Публикация Windows-клиента | `-Version`, `-OutDir`, `-Runtime`, `-Configuration`, `-Dotnet` |
| `scripts/package-release.ps1` | Сборка релизного zip с `adb` и README | `-Version`, `-Dist`, `-OutDir`, `-PlatformToolsDir` |
| `scripts/test-socks.ps1` | Smoke-тест моста на `127.0.0.1:38271`: TCP через `curl` и UDP-in-TCP DNS (`CMD=5`) | `-Port` |

Заметки:

- **Путь к репозиторию с кириллицей.** `ndk-build` и часть утилит Android SDK не понимают не-ASCII пути, поэтому `build-native.ps1` и `build-android.ps1` при не-ASCII пути к проекту используют рабочие каталоги `C:\tlt\native` и `C:\tlt\android-build` (можно задать свои через `-WorkDir`, только ASCII). При пути из латиницы всё собирается внутри `build\`.
- **Ключ подписи.** Если файла `android\cablebridge.jks` нет, `build-android.ps1` создаст его сам (пароль и alias `cablebridge`) — этого достаточно для локальной сборки. Для публичных релизов используйте свой постоянный ключ и не коммитьте его: `.gitignore` уже исключает `*.jks`.
- **Требование Android 11+.** В APK `resources.arsc` и `lib/*.so` должны лежать без сжатия и быть выровнены, иначе установка падает с `Failure [-124]`. За это отвечают `android/tools/PackApk.java` и `zipalign -p 4`.
- **Тулчейн с нуля.** `scripts/dev/setup-toolchain.ps1` скачивает JDK 17, Android SDK/NDK и .NET SDK 8 в `%LOCALAPPDATA%` (в те же пути, которые ищут скрипты сборки). Он рассчитан на чистую Windows-машину и не нужен, если всё уже установлено.

## CI и релизы

Workflow [`.github/workflows/build.yml`](.github/workflows/build.yml) на `windows-latest` собирает нативную библиотеку, APK, Windows-клиент и релизный zip. На каждый push в `main` и pull request результаты доступны в артефактах сборки. При пуше тега вида `v1.1.0` создаётся GitHub Release, к которому прикрепляются `CableBridge-1.1.0-win64.zip` и `CableBridge-android.apk`; версия берётся из тега.

Чтобы релизные APK подписывались постоянным ключом, добавьте в **Settings → Secrets and variables → Actions**:

| Секрет | Значение |
|---|---|
| `ANDROID_KEYSTORE_BASE64` | keystore в base64: `[Convert]::ToBase64String([IO.File]::ReadAllBytes('android\cablebridge.jks'))` |
| `ANDROID_KEYSTORE_PASSWORD` | пароль хранилища |
| `ANDROID_KEY_PASSWORD` | пароль ключа |
| `ANDROID_KEY_ALIAS` | alias ключа |

Без этих секретов сборка тоже пройдёт, но APK будет подписан одноразовым ключом, и обновление поверх ранее установленной версии не встанет.

## Структура репозитория

```text
CableBridge/
├─ pc/CableBridge/                 # Windows-клиент: C# WinForms, .NET 8, один exe
│  ├─ Program.cs                   #   точка входа, single instance, --minimized
│  ├─ MainForm.cs                  #   окно, трей, настройки, автозапуск
│  ├─ MainCanvas.cs, Glyphs.cs     #   собственная отрисовка интерфейса
│  ├─ Socks5Server.cs              #   локальный SOCKS5: CONNECT и UDP-in-TCP (CMD=5)
│  ├─ AdbManager.cs                #   поиск телефона и adb reverse
│  ├─ BluetoothBridge.cs           #   поиск сопряжённого телефона и RFCOMM-подключение (WinRT)
│  ├─ BluetoothLink.cs             #   демультиплексор потоков поверх RFCOMM → Socks5Server
│  ├─ BridgeController.cs          #   связка ADB + Bluetooth + SOCKS5
│  ├─ InfoDialog.cs, AppLog.cs, AppSettings.cs
│  └─ CableBridge.csproj, app.manifest, app.ico
├─ android/
│  ├─ app/                         # Android-приложение: Java, без Gradle и AndroidX
│  │  ├─ AndroidManifest.xml
│  │  ├─ res/
│  │  └─ src/com/cablebridge/app/
│  │     ├─ MainActivity.java      #   экран, проверка связи с ПК, запуск VPN
│  │     ├─ MainView.java          #   кастомный View: вся отрисовка экрана
│  │     ├─ TunnelService.java     #   VpnService, конфиг hev, статистика, уведомление, BT-транспорт
│  │     ├─ BluetoothMux.java      #   RFCOMM-сервер и мультиплексор потоков (Bluetooth-режим)
│  │     ├─ TunnelCore.java        #   JNI-обвязка hev-socks5-tunnel
│  │     └─ TunnelState.java       #   состояние, счётчики, выбранный транспорт
│  ├─ tools/PackApk.java           # упаковщик APK (STORED для resources.arsc и .so)
│  ├─ native/                      # вендоренный hev-socks5-tunnel (+ сабмодули), см. native/README.md
│  └─ libs-native/                 # результат build-native.ps1 (в git не хранится)
├─ scripts/
│  ├─ build-native.ps1   build-android.ps1   build-pc.ps1   package-release.ps1
│  ├─ test-socks.ps1
│  └─ dev/                         # make_icon.py, screenshot.ps1, ui-click.ps1, setup-toolchain.ps1
├─ docs/
│  ├─ README_RU.txt                # инструкция для пользователя (входит в релизный zip)
│  └─ screenshots/
├─ .github/workflows/build.yml     # CI: сборка и GitHub Release по тегу v*
├─ LICENSE                         # MIT
├─ THIRD_PARTY_NOTICES.md
└─ README.md
```

## Безопасность и ограничения

- SOCKS5-сервер слушает **только** `127.0.0.1:38271` и без аутентификации — доступ к нему есть лишь у процессов этого компьютера и у телефона через `adb reverse`. Не публикуйте порт наружу.
- Android-приложение поднимает полноценный VPN: при включённом туннеле **весь** трафик телефона идёт через ПК. Если на ПК интернет недоступен, интернета не будет и на телефоне — просто нажмите «Отключить».
- Трафик не шифруется дополнительно: TLS/HTTPS приложений остаётся сквозным, как обычно. В Bluetooth-режиме действует штатное шифрование сопряжённой пары Bluetooth.
- Для USB-режима требуется включённая отладка по USB. Не оставляйте телефон подключённым к чужим компьютерам с включённой отладкой.
- В Bluetooth-режиме интернет получают только приложения на этом телефоне; ПК подключается лишь к тем сопряжённым устройствам, которые сами объявляют сервис CableBridge, и передаёт данные только в свой локальный SOCKS5-сервер.
- CableBridge не связан с проектом Tetrd; упоминание нужно только чтобы предупредить: оба приложения занимают ADB-интерфейс, и одновременно они работать не будут.

## Решение проблем

| Симптом | Что делать |
|---|---|
| На ПК «Нужно разрешение» | Разблокируйте телефон, подтвердите «Разрешить отладку по USB?» (отметьте «Всегда разрешать»). Если окно не появляется — переподключите кабель или выполните `platform-tools\adb.exe kill-server` и перезапустите мост. |
| На ПК «Ожидание телефона» | Проверьте кабель (нужен кабель с передачей данных), попробуйте другой USB-порт, закройте Tetrd/PdaNet/Vysor. |
| На телефоне «ПК не найден» | Убедитесь, что на ПК мост запущен (статус «Подключено»), переподключите кабель и нажмите «Повторить». |
| Интернета на телефоне нет после «Подключено» | Проверьте интернет на самом ПК, нажмите «Отключить» → «Подключить». Посмотрите «Журнал» в окне ПК или `%LOCALAPPDATA%\CableBridge\cablebridge.log`. |
| VPN-разрешение не выдано | Нажмите «Подключить» ещё раз и выберите «ОК» в системном окне. На MIUI может понадобиться разрешить автозапуск. |
| Bluetooth: на ПК «Bluetooth недоступен» | Система не видит Bluetooth-адаптер или он выключен. Включите Bluetooth в параметрах Windows; при ошибке адаптера в Диспетчере устройств обновите/переустановите его драйвер. USB-режим продолжает работать. |
| Bluetooth: телефон ждёт ПК, а ПК не подключается | Убедитесь, что телефон и ПК сопряжены, Bluetooth на обоих включён, на ПК отмечен флажок «Bluetooth-режим (без кабеля)», а на телефоне выбран режим «Bluetooth» и нажата кнопка «Подключить». Посмотрите журнал на ПК. |
| Bluetooth: «Соединение с ПК по Bluetooth потеряно» | Связь прервалась (телефон отошёл от ПК, Bluetooth выключился). Вернитесь в зону связи и нажмите на телефоне «Подключить» ещё раз — ПК переподключится сам. |
| Bluetooth: соединение есть, а интернета нет | Проверьте интернет на самом ПК. Скорость Bluetooth-канала ниже USB — большие страницы могут грузиться заметно дольше. |
| APK не устанавливается | Убедитесь, что скачан APK из Release (не пересобранный с другим ключом), и что версия Android не ниже 7.0. |

Подробнее — в [docs/README_RU.txt](docs/README_RU.txt). Лог Windows-клиента: `%LOCALAPPDATA%\CableBridge\cablebridge.log`, настройки — `%LOCALAPPDATA%\CableBridge\settings.json`. Лог Android-части доступен через `adb logcat -s CableBridge`.

## Лицензия

[MIT](LICENSE). В проекте используется [hev-socks5-tunnel](https://github.com/heiher/hev-socks5-tunnel) (MIT) вместе с сабмодулями — см. [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
