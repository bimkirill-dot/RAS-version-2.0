# Мост Claude Code ↔ Revit (только компьютер ведущего разработчика)

Не часть плагина: в сборку и выпуск не входит, в RASv2 ничего не меняет. Расширение pyRevit `RASDev.extension` открывает в Revit
сервер команд pyRevit Routes (`http://<компьютер>:48884/ras-dev/...`); Claude Code вызывает его через `revit.py`.

## Включить (один раз)

1. Расширение — ссылкой (junction) в стандартной папке pyRevit: `%AppData%\pyRevit\Extensions\RASDev.extension` →
   `tools\RevitDev\RASDev.extension` (PowerShell: `New-Item -ItemType Junction -Path "$env:APPDATA\pyRevit\Extensions\RASDev.extension"
   -Target "D:\Code\RAS_v_2.0\tools\RevitDev\RASDev.extension"`). Путь в «Custom Extension Directories» pyRevit при закрытии Revit
   затирает (01.12.2026). В `%AppData%\pyRevit\pyRevit_config.ini` — `[routes] enabled = true` (pyRevit → Settings → Routes);
   прежние настройки — `pyRevit_config.ini.до-RASDev` рядом. pyRevit загружает только расширения с кнопкой — поэтому вкладка
   «RAS Dev» с кнопкой «Мост» (показывает, работает ли мост).
2. Перезапустить Revit (правка `startup.py` — тоже перезапуск или «Reload» pyRevit; `restore.py` и сборка модуля — без).
3. `python tools/RevitDev/revit.py status` — должен ответить версией Revit и открытым документом.

## Что умеет

- `revit.py restore "<листы>"` — «Только вернуть оформление» на отобранных листах из **свежей сборки** модуля
  (`out\Releases\2026\dev.txt`) — без перезапуска Revit: сборка читается заново при каждом прогоне. После снимков листов всё
  откатывается (модель — как сразу после отражения, Ctrl+Z не нужен); `--keep` — оставить. Журнал, разбор и снимки «после» —
  `%LocalAppData%\RAS_v_2.0\RAS-Block Mirror Rotation\Dev\<время>`, «до» — в папке снимков запомненного.
- `revit.py exec <файл.py> [args-json]`, `revit.py code "<код>"` — выполнить Python в Revit (`doc`, `uidoc`, `uiapp`, `args`;
  ответ — вывод `print` и переменная `result`).

## Безопасность

- `/exec` выполняет код только с ключом из `%LocalAppData%\RAS_v_2.0\dev\token.txt` (создаётся при запуске Revit): читать его
  может только этот пользователь этого компьютера.
- Работать только на копиях модели. Только Revit 2026 (сборка модуля под .NET 8 читается заново; в Revit 2023 так нельзя).
