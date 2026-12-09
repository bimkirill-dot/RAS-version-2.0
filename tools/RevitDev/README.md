# Мост Claude Code ↔ Revit (только компьютер ведущего разработчика)

Не часть плагина: в сборку и выпуск не входит, в RASv2 ничего не меняет. Расширение pyRevit `RASDev.extension` при запуске
Revit открывает свой маленький сервер на `127.0.0.1:48890` (только этот компьютер); Claude Code вызывает его через `revit.py`.

## Включить (один раз)

1. Расширение — ссылкой (junction) в стандартной папке pyRevit: `%AppData%\pyRevit\Extensions\RASDev.extension` →
   `tools\RevitDev\RASDev.extension` (PowerShell: `New-Item -ItemType Junction -Path "$env:APPDATA\pyRevit\Extensions\RASDev.extension"
   -Target "D:\Code\RAS_v_2.0\tools\RevitDev\RASDev.extension"`). Путь в «Custom Extension Directories» pyRevit при закрытии Revit
   затирает (01.12.2026). pyRevit загружает только расширения с кнопкой — поэтому вкладка «RAS Dev» с кнопкой «Мост»
   (показывает, работает ли мост).
2. Перезапустить Revit или pyRevit → «Reload» (правка `startup.py` — тоже; `restore.py` и сборка модуля — без).
3. `python tools/RevitDev/revit.py status` — должен ответить версией Revit и открытым документом.
4. Свой Revit для прогонов рядом с Revit разработчика (08.12.2026): запустить Revit 2026 с переменной `RAS_DEV_PORT=48891`
   — мост в нём слушает этот порт; `revit.py` и `run.py` — с той же переменной. Ключ (`token.txt`) общий.

**Сервер pyRevit Routes не использовать:** 01.12.2026 он уронил Revit — при ошибке в своём фоновом потоке печатает в окно
вывода pyRevit, а окно из фонового потока создать нельзя (журнал Revit: «вызывающий поток должен быть STA»). В
`pyRevit_config.ini` — `[routes] enabled = false`. Свой сервер в фоновом потоке ничего не печатает: ошибки — в
`%LocalAppData%\RAS_v_2.0\dev\bridge.log`; код выполняется в Revit внешним событием (ExternalEvent).

## Что умеет

- `revit.py restore "<листы>"` — «Только вернуть оформление» на отобранных листах из **свежей сборки** модуля
  (`out\Releases\2026\dev.txt`) — без перезапуска Revit: сборка читается заново при каждом прогоне. После снимков листов всё
  откатывается (модель — как сразу после отражения, Ctrl+Z не нужен); `--keep` — оставить. Журнал, разбор и снимки «после» —
  `%LocalAppData%\RAS_v_2.0\RAS-Block Mirror Rotation\Dev\<время>`, «до» — в папке снимков запомненного.
- `revit.py exec <файл.py> [args-json]`, `revit.py code "<код>"` — выполнить Python в Revit (`doc`, `uidoc`, `uiapp`, `args`;
  ответ — вывод `print` и переменная `result`).

## Безопасность

- Сервер слушает только 127.0.0.1. `/exec` выполняет код только с ключом из `%LocalAppData%\RAS_v_2.0\dev\token.txt`.
- Код, выполняемый в Revit, не должен показывать окон (TaskDialog) — Revit ждёт ответа, а мост — Revit.
- Работать только на копиях модели. Только Revit 2026 (сборка модуля под .NET 8 читается заново; в Revit 2023 так нельзя).
