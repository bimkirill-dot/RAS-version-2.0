# -*- coding: utf-8 -*-
# Напоминание Revit о сохранении — «Не сохранять», чтобы мост не ждал (разработчик, 01.12.2026: «откланяй эту просьбу»).
# Только напоминание (по коду окна или тексту), не «Сохранить изменения?» при закрытии. Все окна Revit — в bridge.log (по
# ним — коды окон). Подключается из startup.py при запуске Revit и мостом (exec) без перезапуска; повторно — заменяет.
from __future__ import print_function
import io
import os
import datetime

from System import AppDomain, EventHandler
from Autodesk.Revit.UI.Events import DialogBoxShowingEventArgs, TaskDialogShowingEventArgs

_LOG = os.path.join(os.environ.get('LOCALAPPDATA', ''), 'RAS_v_2.0', 'dev', 'bridge.log')


def _log(msg):
    try:
        with io.open(_LOG, 'a', encoding='utf-8') as f:
            f.write(u'{0} {1}\n'.format(datetime.datetime.now().strftime('%Y-%m-%d %H:%M:%S'), msg))
    except Exception:
        pass


def _is_reminder(did, text):
    d = (did or u'').lower()
    t = (text or u'').lower()
    # 01.12.2026: окно напоминания Revit 2026 — TaskDialog_Project_Not_Saved_Recently («Давно не выполнялось сохранение»)
    if 'remind' in d or 'not_saved_recently' in d:
        return True
    if u'давно не выполнялось сохранение' in t:
        return True
    return (u'напомин' in t or 'remind' in t) and (u'сохран' in t or 'save' in t)


def _on_dialog(sender, e):
    try:
        did = e.DialogId
        text = e.Message if isinstance(e, TaskDialogShowingEventArgs) else u''
        _log(u'окно Revit: {0} | {1}'.format(did, (text or u'')[:200].replace(u'\n', u' ')))
        if _is_reminder(did, text):
            # окно напоминания Revit 2026: «Сохранение проекта», «Сохранить и задать интервалы», «Не сохранять и задать
            # интервалы», «Отмена» — «Отмена» (2) = не сохранять сейчас (01.12.2026: 1002 было бы «Сохранить и задать интервалы»)
            e.OverrideResult(2)
            _log(u'  напоминание о сохранении — «Отмена» (не сохранять)')
    except Exception as ex:
        _log(u'окно Revit — не обработано: {0}'.format(ex))


def attach(uiapp):
    old = AppDomain.CurrentDomain.GetData('ras-dev-dialogs')
    if old is not None:
        try:
            uiapp.DialogBoxShowing -= old
        except Exception:
            pass
    handler = EventHandler[DialogBoxShowingEventArgs](_on_dialog)
    uiapp.DialogBoxShowing += handler
    AppDomain.CurrentDomain.SetData('ras-dev-dialogs', handler)
    _log(u'напоминания о сохранении — отклоняются')


if __name__ == '__ras_dev__':
    attach(uiapp)
    print(u'подключено')
