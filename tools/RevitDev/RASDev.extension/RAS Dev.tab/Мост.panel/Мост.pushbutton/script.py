# -*- coding: utf-8 -*-
"""Мост Claude Code ↔ Revit: работает ли (tools\\RevitDev, только компьютер разработчика)."""
import os
from pyrevit import forms

token = os.path.join(os.environ.get('LOCALAPPDATA', ''), 'RAS_v_2.0', 'dev', 'token.txt')
forms.alert(u'Мост Claude Code ↔ Revit: ' + (u'работает (ключ есть).' if os.path.isfile(token) else u'ключа нет — стартовый скрипт не выполнялся.') +
            u'\n\nАдрес: http://127.0.0.1:48884/ras-dev/status', title=u'RAS Dev')
