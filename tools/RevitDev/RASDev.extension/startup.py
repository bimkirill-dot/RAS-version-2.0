# -*- coding: utf-8 -*-
# RAS v. 2.0 — служебный мост Claude Code ↔ Revit (только компьютер разработчика, в плагин не входит).
# pyRevit Routes: http://<компьютер>:48884/ras-dev/...
#   GET  /status — какой документ открыт;
#   POST /exec   — выполнить код Python в Revit (поля: token, code или file, args); ответ — вывод print и переменная result.
# Ключ (token) — в %LocalAppData%\RAS_v_2.0\dev\token.txt: без него /exec не выполняет ничего.
import io
import os
import sys
import json
import uuid
import traceback

from pyrevit import routes

api = routes.API('ras-dev')

_DIR = os.path.join(os.environ.get('LOCALAPPDATA', ''), 'RAS_v_2.0', 'dev')
_TOKEN_FILE = os.path.join(_DIR, 'token.txt')


def _token():
    if not os.path.isdir(_DIR):
        os.makedirs(_DIR)
    if os.path.isfile(_TOKEN_FILE):
        with open(_TOKEN_FILE) as f:
            t = f.read().strip()
        if t:
            return t
    t = uuid.uuid4().hex
    with open(_TOKEN_FILE, 'w') as f:
        f.write(t)
    return t


TOKEN = _token()


def _data(request):
    d = getattr(request, 'data', None)
    if d is None:
        return {}
    if isinstance(d, dict):
        return d
    try:
        return json.loads(d)
    except Exception:
        return {}


class _Out(object):
    def __init__(self):
        self.parts = []

    def write(self, s):
        try:
            self.parts.append(s if isinstance(s, type(u'')) else s.decode('utf-8', 'replace'))
        except Exception:
            self.parts.append(repr(s))

    def flush(self):
        pass

    def text(self):
        return u''.join(self.parts)


@api.route('/status', methods=['GET'])
def status(uiapp):
    uidoc = uiapp.ActiveUIDocument
    doc = uidoc.Document if uidoc else None
    return routes.make_response(data={
        'revit': uiapp.Application.VersionNumber,
        'doc': doc.Title if doc else None,
        'path': doc.PathName if doc else None,
        'view': uidoc.ActiveView.Name if uidoc else None,
    })


@api.route('/exec', methods=['POST'])
def run_code(request, uiapp):
    data = _data(request)
    if data.get('token') != TOKEN:
        return routes.make_response(data={'ok': False, 'error': 'нет ключа'}, status=403)
    path = data.get('file')
    code = data.get('code')
    if path:
        with io.open(path, encoding='utf-8') as f:
            code = f.read()
    if not code:
        return routes.make_response(data={'ok': False, 'error': 'нет кода'}, status=400)
    uidoc = uiapp.ActiveUIDocument
    scope = {
        '__name__': '__ras_dev__',
        '__file__': path or '<code>',
        'uiapp': uiapp,
        'uidoc': uidoc,
        'doc': uidoc.Document if uidoc else None,
        'args': data.get('args') or {},
        'result': None,
    }
    out = _Out()
    old = sys.stdout
    sys.stdout = out
    ok = True
    try:
        exec(compile(code, path or '<code>', 'exec'), scope)
    except:
        ok = False
        out.write(traceback.format_exc())
    finally:
        sys.stdout = old
    result = scope.get('result')
    try:
        json.dumps(result)
    except Exception:
        result = repr(result)
    return routes.make_response(data={'ok': ok, 'output': out.text(), 'result': result})
