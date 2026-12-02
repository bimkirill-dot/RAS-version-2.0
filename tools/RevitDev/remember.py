# -*- coding: utf-8 -*-
# «Запомнить» заново из свежей сборки модуля — с неотражённой копии модели (её номера элементов — те же, что у отражённой):
# модель открывается в фоне отсоединённой, оформление видов на листах запоминается, файл — в «Запомнено» (restore.py берёт
# самый свежий), модель закрывается без сохранения. Снимки листов «до» не делаются — берутся из прежнего запомненного.
# args: path — файл неотражённой модели (обязательно); bin — прежний запомненный (откуда папка снимков; по умолчанию — самый
# свежий в «Запомнено»).
# ВНИМАНИЕ: у модели, открытой в фоне, Revit не считает места надписей размеров — сдвинутые человеком числа запоминаются на
# обычном месте (02.12.2026, листы 23 и 25). Для прогонов — merge_marks.py: прежний снимок + нужное из нового.
from __future__ import print_function
import os
import io
import glob
import datetime

import clr
from System import AppDomain, Activator, Array, Object, Type, Int64, DateTime
from System.IO import File
from System.Reflection import Assembly, BindingFlags
from Autodesk.Revit.DB import (ModelPathUtils, OpenOptions, DetachFromCentralOption, WorksetConfiguration,
                               WorksetConfigurationOption)

ALL = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
ROOT = r'D:\Code\RAS_v_2.0\out\Releases\2026'
DATA = os.path.join(os.environ['LOCALAPPDATA'], 'RAS_v_2.0', 'RAS-Block Mirror Rotation')

# сборка модуля — как в restore.py: свой выгружаемый контекст, имя сборки копии изменено
from System import GC, Func
from System.IO import MemoryStream
from System.Reflection import AssemblyName
from System.Runtime.Loader import AssemblyLoadContext
from System.Text import Encoding


def _loaded(name):
    for a in AppDomain.CurrentDomain.GetAssemblies():
        if a.GetName().Name != name or a.IsDynamic:
            continue
        ctx = AssemblyLoadContext.GetLoadContext(a)
        if ctx is not None and (ctx.Name or '').startswith('ras-dev'):
            continue
        return a
    return None


GC.Collect()
GC.WaitForPendingFinalizers()
build = io.open(os.path.join(ROOT, 'dev.txt'), encoding='utf-8-sig').read().strip()
folder = os.path.join(ROOT, build)
dll = os.path.join(folder, 'RASv2.BlockMirrorRotation.dll')
alc = AssemblyLoadContext('ras-dev ' + build, True)
alc.Resolving += Func[AssemblyLoadContext, AssemblyName, Assembly](lambda ctx, an: _loaded(an.Name))
_latin = Encoding.GetEncoding(28591)
_raw = _latin.GetString(File.ReadAllBytes(dll))
_renamed = _raw.replace(u'RASv2.BlockMirrorRotation\x00', u'RASv2.BlockMirrorRotatioD\x00')
if _renamed == _raw:
    raise Exception('имя сборки в метаданных не найдено — копия моста не переименована')
asm = alc.LoadFromStream(MemoryStream(_latin.GetBytes(_renamed)))


def T(name):
    return asm.GetType('RASv2.BlockMirrorRotation.' + name, True)


def F(obj, name):
    t = obj.GetType()
    f = t.GetField(name, ALL)
    if f is not None:
        return f.GetValue(obj)
    return t.GetProperty(name, ALL).GetValue(obj, None)


def S(obj, name, value):
    obj.GetType().GetField(name, ALL).SetValue(obj, value)


def M(t, name, obj, *a):
    ms = [m for m in t.GetMethods(ALL) if m.Name == name and len(m.GetParameters()) == len(a)]
    if not ms:
        raise Exception('нет метода {0}.{1}/{2}'.format(t.Name, name, len(a)))
    return ms[0].Invoke(obj, Array[Object](list(a)))


SnapshotFile = T('Revit.SnapshotFile')
Snapshot = T('Revit.Snapshot')
SavedRun = T('Revit.SavedRun')

path = args['path']
oldbin = args.get('bin') or sorted(glob.glob(os.path.join(DATA, u'Запомнено', '*.bin')), key=os.path.getmtime)[-1]
old = M(SnapshotFile, 'Load', None, oldbin)

o = OpenOptions()
o.Audit = False
o.DetachFromCentralOption = DetachFromCentralOption.DetachAndPreserveWorksets
o.SetOpenWorksetsConfiguration(WorksetConfiguration(WorksetConfigurationOption.OpenAllWorksets))
d0 = uiapp.Application.OpenDocumentFile(ModelPathUtils.ConvertUserVisiblePathToModelPath(path), o)
try:
    views = M(Snapshot, 'ViewsOnSheets', None, d0)
    snap = M(Snapshot, 'Capture', None, d0, views, None)
    run = Activator.CreateInstance(SavedRun)
    S(run, 'Doc', d0.PathName)
    S(run, 'Title', d0.Title)
    S(run, 'At', DateTime.Now.Ticks)
    S(run, 'Build', build)
    S(run, 'Views', views.Count)
    S(run, 'Journal', u'запомнено мостом (tools\\RevitDev\\remember.py) с ' + path)
    S(run, 'ShotsDir', F(old, 'ShotsDir'))
    S(run, 'Snapshot', snap)
    stamp = datetime.datetime.now().strftime('%Y-%m-%d %H-%M-%S')
    out = os.path.join(DATA, u'Запомнено', u'{0} {1}.bin'.format(d0.Title, stamp))
    M(SnapshotFile, 'Save', None, out, run)
    marks = sum(F(v, 'Marks').Count for v in F(snap, 'Views'))
    result = {'out': out, 'views': views.Count, 'marks': marks, 'shots': F(old, 'ShotsDir'), 'build': build}
finally:
    d0.Close(False)
    run = snap = old = None
    SnapshotFile = Snapshot = SavedRun = None
    asm = None
    alc.Unload()
    alc = None
