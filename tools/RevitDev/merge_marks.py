# -*- coding: utf-8 -*-
# Склеить запомненное: всё — из прежнего (снятого с открытой модели: места надписей размеров верные), значки разрезов на
# планах — из нового (remember.py снимает с модели, открытой в фоне: у неё Revit не считает места надписей размеров —
# 02.12.2026, листы 23 и 25: сдвинутые человеком числа запомнились на обычном месте). Результат — новым файлом в «Запомнено».
# args: old — прежний файл, new — новый файл.
from __future__ import print_function
import os
import io
import datetime

import clr
from System import AppDomain, Array, Object, DateTime
from System.IO import File
from System.Reflection import Assembly, BindingFlags

ALL = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
ROOT = r'D:\Code\RAS_v_2.0\out\Releases\2026'
DATA = os.path.join(os.environ['LOCALAPPDATA'], 'RAS_v_2.0', 'RAS-Block Mirror Rotation')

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
dll = os.path.join(ROOT, build, 'RASv2.BlockMirrorRotation.dll')
alc = AssemblyLoadContext('ras-dev ' + build, True)
alc.Resolving += Func[AssemblyLoadContext, AssemblyName, Assembly](lambda ctx, an: _loaded(an.Name))
_latin = Encoding.GetEncoding(28591)
_raw = _latin.GetString(File.ReadAllBytes(dll))
asm = alc.LoadFromStream(MemoryStream(_latin.GetBytes(_raw.replace(u'RASv2.BlockMirrorRotation\x00', u'RASv2.BlockMirrorRotatioD\x00'))))


def F(obj, name):
    t = obj.GetType()
    f = t.GetField(name, ALL)
    if f is not None:
        return f.GetValue(obj)
    return t.GetProperty(name, ALL).GetValue(obj, None)


def M(t, name, obj, *a):
    ms = [m for m in t.GetMethods(ALL) if m.Name == name and len(m.GetParameters()) == len(a)]
    return ms[0].Invoke(obj, Array[Object](list(a)))


SnapshotFile = asm.GetType('RASv2.BlockMirrorRotation.Revit.SnapshotFile', True)
try:
    old = M(SnapshotFile, 'Load', None, args['old'])
    new = M(SnapshotFile, 'Load', None, args['new'])
    newViews = {}
    for v in F(F(new, 'Snapshot'), 'Views'):
        newViews[F(v, 'Id').Value] = v
    added = 0
    views = 0
    for v in F(F(old, 'Snapshot'), 'Views'):
        nv = newViews.get(F(v, 'Id').Value)
        if nv is None:
            continue
        om = F(v, 'Marks')
        nm = F(nv, 'Marks')
        if om.Count == 0 and nm.Count > 0:
            add = om.GetType().GetMethod('Add')
            for m in nm:
                add.Invoke(om, Array[Object]([m]))
            added += nm.Count
            views += 1
    old.GetType().GetField('At', ALL).SetValue(old, DateTime.Now.Ticks)
    stamp = datetime.datetime.now().strftime('%Y-%m-%d %H-%M-%S')
    out = os.path.join(DATA, u'Запомнено', u'{0} склеено {1}.bin'.format(F(old, 'Title'), stamp))
    M(SnapshotFile, 'Save', None, out, old)
    result = {'out': out, 'marks_added': added, 'views': views}
finally:
    old = new = None
    SnapshotFile = None
    asm = None
    alc.Unload()
    alc = None
