# Вендоренные нативные исходники

`hev-socks5-tunnel/` — копия [heiher/hev-socks5-tunnel](https://github.com/heiher/hev-socks5-tunnel)
(ветка `main`, коммит `c6e9857`, декабрь 2026) вместе с содержимым сабмодулей
`src/core`, `third-part/hev-task-system`, `third-part/lwip`, `third-part/yaml`.

Зачем копия лежит в репозитории: сборка APK должна быть воспроизводимой без доступа
к GitHub во время сборки и без `git submodule update`.

## Отличия от upstream

| Файл | Что изменено |
|---|---|
| `hev-socks5-tunnel/Android.mk` | `LOCAL_CFLAGS += -DPKGNAME=com/cablebridge/app -DCLSNAME=TunnelCore` (JNI ищет класс `com.cablebridge.app.TunnelCore`), `-ffile-prefix-map=$(TOP_PATH)=.`, `-Wl,--build-id=none` |
| `hev-socks5-tunnel/Application.mk` | добавлен: `APP_ABI := armeabi-v7a arm64-v8a x86_64`, `APP_PLATFORM := android-24`, `APP_OPTIM := release`, `APP_CFLAGS := -O3`, `APP_SUPPORT_FLEXIBLE_PAGE_SIZES := true` |
| `hev-socks5-tunnel/third-part/wintun/` | удалён — Windows-драйвер, в Android-сборке не участвует |

## Сборка

```powershell
# из корня репозитория
./scripts/build-native.ps1
```

Скрипт копирует исходники в ASCII-каталог (`C:\tlt\native` при не-ASCII пути к репозиторию,
иначе `build\native`), запускает `ndk-build` (NDK 27.2.12479018) и кладёт результат в
`android/libs-native/<abi>/libhev-socks5-tunnel.so`.

Обновление версии hev: заменить каталог `hev-socks5-tunnel/` свежей копией upstream
вместе с сабмодулями и заново применить три правки из таблицы выше.
