# -*- coding: utf-8 -*-
# Открывается ли окно «Отразить блок» у плагина (не моста): создать окно сборки плагина и закрыть, без показа.
# После прогонов моста — проверка, что мост не мешает кнопке (01.12.2026: копии сборки ломали окно).
# Вывод — латиницей: ответ моста с русским текстом из .NET-строк не кодируется (json IronPython).
from __future__ import print_function
from System import AppDomain, Array, Object, Activator
from System.Runtime.Loader import AssemblyLoadContext

found = []
for a in AppDomain.CurrentDomain.GetAssemblies():
    if a.GetName().Name != 'RASv2.BlockMirrorRotation' or a.IsDynamic:
        continue
    ctx = AssemblyLoadContext.GetLoadContext(a)
    found.append((a, str(ctx.Name) if ctx is not None else 'none'))
bridge = len([1 for _, n in found if n.startswith('ras-dev')])
plugin = [a for a, n in found if not n.startswith('ras-dev')]
ok = False
err = ''
if plugin:
    t = plugin[0].GetType('RASv2.BlockMirrorRotation.UI.MirrorWindow', True)
    try:
        w = Activator.CreateInstance(t, Array[Object]([1, None, False]))
        w.Close()
        ok = True
    except Exception as ex:
        inner = getattr(ex, 'clsException', None)
        while inner is not None and inner.InnerException is not None:
            inner = inner.InnerException
        err = str(inner.GetType().FullName) if inner is not None else type(ex).__name__
result = {'copies': len(found), 'bridge_copies': bridge, 'plugin': len(plugin), 'window_ok': ok, 'error': err}
