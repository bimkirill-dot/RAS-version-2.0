# -*- coding: utf-8 -*-
# RAS v. 2.0 — служебный мост Claude Code ↔ Revit (только компьютер разработчика, в плагин не входит).
# Свой маленький сервер на 127.0.0.1:48890 (только этот компьютер): сервер pyRevit Routes ронял Revit — при ошибке в
# фоновом потоке он печатает в окно вывода pyRevit, а окно из фонового потока создать нельзя (01.12.2026, Revit упал).
# Здесь фоновый поток ничего не печатает: ошибки — в %LocalAppData%\RAS_v_2.0\dev\bridge.log. Код выполняется в Revit
# внешним событием (ExternalEvent), вывод print — в ответ.
#   GET  /status          — работает ли, какой документ открыт;
#   POST /exec            — {token, code | file, args}: выполнить Python в Revit; ответ — ok, output, result.
# Ключ (token) — %LocalAppData%\RAS_v_2.0\dev\token.txt.
import io
import os
import sys
import json
import uuid
import datetime
import traceback

import clr
clr.AddReference('System')
from System import AppDomain, Array, Byte, TimeSpan
from System.Text import Encoding
from System.Net import IPAddress
from System.Net.Sockets import TcpListener
from System.Threading import Thread, ThreadStart, ManualResetEvent
from Autodesk.Revit.UI import IExternalEventHandler, ExternalEvent

# свой Revit для прогонов рядом с Revit разработчика — запустить с RAS_DEV_PORT=48891 (revit.py — с той же переменной)
PORT = int(os.environ.get('RAS_DEV_PORT', '48890'))
_DIR = os.path.join(os.environ.get('LOCALAPPDATA', ''), 'RAS_v_2.0', 'dev')
_LOG = os.path.join(_DIR, 'bridge.log')
_TOKEN_FILE = os.path.join(_DIR, 'token.txt')
if not os.path.isdir(_DIR):
    os.makedirs(_DIR)


def log(msg):
    try:
        with io.open(_LOG, 'a', encoding='utf-8') as f:
            f.write(u'{0} {1}\n'.format(datetime.datetime.now().strftime('%Y-%m-%d %H:%M:%S'), msg))
    except Exception:
        pass


def _token():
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


class Job(object):
    def __init__(self, data):
        self.data = data
        self.result = None
        self.done = ManualResetEvent(False)


def run_job(job, uiapp):
    data = job.data
    path = data.get('file')
    code = data.get('code')
    if path:
        with io.open(path, encoding='utf-8') as f:
            code = f.read()
    uidoc = uiapp.ActiveUIDocument
    if data.get('status'):
        doc = uidoc.Document if uidoc else None
        return {'ok': True, 'revit': uiapp.Application.VersionNumber, 'doc': doc.Title if doc else None,
                'path': doc.PathName if doc else None, 'view': uidoc.ActiveView.Name if uidoc else None}
    if not code:
        return {'ok': False, 'error': u'нет кода'}
    scope = {'__name__': '__ras_dev__', '__file__': path or '<code>', 'uiapp': uiapp, 'uidoc': uidoc,
             'doc': uidoc.Document if uidoc else None, 'args': data.get('args') or {}, 'result': None}
    out = _Out()
    old_out, old_err = sys.stdout, sys.stderr
    sys.stdout = sys.stderr = out
    ok = True
    try:
        exec(compile(code, path or '<code>', 'exec'), scope)
    except:
        ok = False
        out.write(traceback.format_exc())
    finally:
        sys.stdout, sys.stderr = old_out, old_err
    result = scope.get('result')
    try:
        json.dumps(result)
    except Exception:
        result = repr(result)
    return {'ok': ok, 'output': out.text(), 'result': result}


class Handler(IExternalEventHandler):
    def __init__(self):
        self.job = None

    def Execute(self, uiapp):
        job = self.job
        self.job = None
        if job is None:
            return
        try:
            job.result = run_job(job, uiapp)
        except:
            job.result = {'ok': False, 'output': traceback.format_exc()}
        finally:
            job.done.Set()

    def GetName(self):
        return 'RAS dev bridge'


def _read_request(stream):
    buf = bytearray()
    while b'\r\n\r\n' not in buf:
        chunk = Array.CreateInstance(Byte, 4096)
        n = stream.Read(chunk, 0, 4096)
        if n <= 0:
            break
        buf.extend(bytearray(chunk[i] for i in range(n)))
        if len(buf) > 1 << 20:
            break
    head, _, body = bytes(buf).partition(b'\r\n\r\n')
    lines = head.decode('latin-1').split('\r\n')
    method, path = lines[0].split(' ')[0:2]
    length = 0
    for line in lines[1:]:
        if line.lower().startswith('content-length:'):
            length = int(line.split(':', 1)[1].strip())
    body = bytearray(body)
    while len(body) < length:
        chunk = Array.CreateInstance(Byte, 65536)
        n = stream.Read(chunk, 0, min(65536, length - len(body)))
        if n <= 0:
            break
        body.extend(bytearray(chunk[i] for i in range(n)))
    return method, path, bytes(body).decode('utf-8') if body else u''


def _respond(stream, status, data):
    text = json.dumps(data)
    payload = Encoding.UTF8.GetBytes(text)
    head = 'HTTP/1.1 {0} {1}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {2}\r\nConnection: close\r\n\r\n'.format(
        status, 'OK' if status == 200 else 'Error', payload.Length)
    hb = Encoding.ASCII.GetBytes(head)
    stream.Write(hb, 0, hb.Length)
    stream.Write(payload, 0, payload.Length)
    stream.Flush()


def _serve(listener, handler, event):
    while True:
        try:
            client = listener.AcceptTcpClient()
        except:
            log(u'сервер остановлен')
            return
        try:
            stream = client.GetStream()
            method, path, body = _read_request(stream)
            data = json.loads(body) if body else {}
            if path.startswith('/status'):
                data = {'status': True}
            elif not (path.startswith('/exec') and method == 'POST'):
                _respond(stream, 404, {'ok': False, 'error': u'нет такого: ' + path})
                continue
            elif data.get('token') != TOKEN:
                _respond(stream, 403, {'ok': False, 'error': u'нет ключа'})
                continue
            job = Job(data)
            handler.job = job
            event.Raise()
            if not job.done.WaitOne(TimeSpan.FromHours(3)):
                _respond(stream, 504, {'ok': False, 'error': u'Revit не выполнил за 3 часа'})
                continue
            _respond(stream, 200, job.result)
        except:
            log(traceback.format_exc())
            try:
                _respond(stream, 500, {'ok': False, 'error': traceback.format_exc()})
            except:
                pass
        finally:
            try:
                client.Close()
            except:
                pass


def _start():
    old = AppDomain.CurrentDomain.GetData('ras-dev-listener')
    if old is not None:
        try:
            old.Stop()
        except:
            pass
    listener = TcpListener(IPAddress.Loopback, PORT)
    listener.Start()
    AppDomain.CurrentDomain.SetData('ras-dev-listener', listener)
    handler = Handler()
    event = ExternalEvent.Create(handler)
    thread = Thread(ThreadStart(lambda: _serve(listener, handler, event)))
    thread.IsBackground = True
    thread.Start()
    log(u'мост запущен: 127.0.0.1:{0}'.format(PORT))


try:
    _start()
except:
    log(u'мост не запущен: ' + traceback.format_exc())

# напоминание Revit о сохранении — «Не сохранять» (lib\ras_dev_dialogs.py)
try:
    from pyrevit import HOST_APP
    _dialogs = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'lib', 'ras_dev_dialogs.py')
    with io.open(_dialogs, encoding='utf-8') as _f:
        exec(compile(_f.read(), _dialogs, 'exec'), {'__name__': '__ras_dev__', 'uiapp': HOST_APP.uiapp})
except:
    log(u'напоминания о сохранении — не подключено: ' + traceback.format_exc())
