# Третьи стороны / Third-party notices

CableBridge распространяется под лицензией MIT (см. [LICENSE](LICENSE)) и использует
следующие сторонние компоненты.

## hev-socks5-tunnel

- **Что это:** нативный туннель TUN → SOCKS5, работает на телефоне внутри `VpnService`.
- **Автор:** heiher — <https://github.com/heiher/hev-socks5-tunnel>
- **Лицензия:** MIT, Copyright (c) 2022 hev.
- **Где лежит:** `android/native/hev-socks5-tunnel/` — вендоренная копия ветки `main`
  (коммит `c6e9857`, декабрь 2026) вместе с содержимым сабмодулей:
  - `hev-socks5-core` (`src/core`) — MIT;
  - `hev-task-system` (`third-part/hev-task-system`) — MIT;
  - `yaml` (`third-part/yaml`) — MIT;
  - `lwip` (`third-part/lwip`) — BSD-style (текст в `third-part/lwip/LICENSE`).
- **Наши изменения:** в `Android.mk` добавлены `-DPKGNAME=com/cablebridge/app -DCLSNAME=TunnelCore`,
  `-ffile-prefix-map` и `-Wl,--build-id=none`; добавлен `Application.mk`; удалён каталог
  `third-part/wintun` (нужен только для Windows-сборки и в Android не используется).
  Полные тексты лицензий — в файлах `LICENSE` внутри соответствующих каталогов.

## Android SDK Platform-Tools (adb)

- **Автор:** Google LLC — <https://developer.android.com/tools/releases/platform-tools>
- **Лицензия:** Apache License 2.0 (adb) и условия Android SDK.
- **Где используется:** `adb.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll`. В репозитории не
  хранятся: `scripts/package-release.ps1` берёт их из установленного Android SDK или
  скачивает `platform-tools-latest-windows.zip` с сайта Google и кладёт в релизный архив.

## .NET 8 (Windows-клиент)

- **Автор:** .NET Foundation и участники — <https://github.com/dotnet/runtime>
- **Лицензия:** MIT.
- Runtime статически включён в `CableBridge.exe` при публикации (`--self-contained`).

## Прочее

Названия Android, Google, Windows и других продуктов являются товарными знаками
соответствующих правообладателей. CableBridge не связан с проектом Tetrd; упоминание
Tetrd в документации нужно только для описания совместимости (оба приложения занимают
ADB-интерфейс телефона и не могут работать одновременно).
