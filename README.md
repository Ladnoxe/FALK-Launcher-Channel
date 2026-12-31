# FALK Launcher

Лаунчер сервера FALK: ставит и обновляет сборку, сам устанавливает Java 21, Minecraft 1.21.1 и NeoForge и запускает игру.

## [Скачать установщик для Windows](https://github.com/Ladnoxe/FALK-Launcher-Channel/releases/download/installer/FalkLauncherSetup.exe)

1. Скачайте и откройте `FalkLauncherSetup.exe`, нажмите «Установить».
2. На рабочем столе появится ярлык FALK Launcher.
3. Дальше лаунчер и сборка обновляются сами.

Установщик не подписан платным сертификатом, поэтому Windows может показать предупреждение «Система Windows защитила ваш компьютер».

Языки лаунчера: русский, English, Français, Deutsch.

## Что лежит в репозитории

- `src/Core`: загрузка и проверка файлов, обновления, запуск Minecraft
- `src/Launcher`: окно лаунчера (Avalonia)
- `src/Setup`: установщик и удаление
- `tools`: пиксельный шрифт лаунчера
- ветки `launcher`, `preview-noam`, `channel`: подписанные указатели обновлений, их читает сам лаунчер

Каждое обновление подписано ключом владельца. Лаунчер ставит файл, только если подпись и контрольная сумма совпали.

## Сборка

Нужны Windows и .NET 10 SDK:

```powershell
.\build.ps1
```

Готовые файлы появятся в папке `dist`.

---

**English:** launcher of the FALK Minecraft server. [Download the Windows installer](https://github.com/Ladnoxe/FALK-Launcher-Channel/releases/download/installer/FalkLauncherSetup.exe). To build it, install the .NET 10 SDK and run `build.ps1`.

FALK Launcher не связан с Mojang и Microsoft. Minecraft является товарным знаком Mojang Synergies AB.