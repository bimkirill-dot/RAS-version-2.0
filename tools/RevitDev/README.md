# Мост Claude Code ↔ Revit (только компьютер ведущего разработчика)

Не часть плагина: в сборку и выпуск не входит, в RASv2 ничего не меняет. Расширение pyRevit `RASDev.extension` открывает в Revit
сервер команд pyRevit Routes (`http://<компьютер>:48884/ras-dev/...`); Claude Code вызывает его через `revit.py`.

## Включить (один раз)

1. В `%AppData%\pyRevit\pyRevit_config.ini`: `[core] userextensions = ["D:\\Code\\RAS_v_2.0\\tools\\RevitDev"]` (папка
   расширения — прямо из репозитория) и `[routes] enabled = true` (то же — pyRevit → Settings: «Custom Extension Directories»
   и Routes). Сделано 01.12.2026, прежние настройки — `pyRevit_config.ini.до-RASDev` рядом.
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
