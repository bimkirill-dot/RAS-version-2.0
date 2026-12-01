# -*- coding: utf-8 -*-
# Опыт: одна ссылка размера — где стоит она и все грани / рёбра её элемента из геометрии на виде (временными размерами
# от опорной ссылки, всё откатывается). args: id — номер размера, i — номер ссылки, a — номер опорной ссылки.
# Вывод латиницей (ответ моста).
from __future__ import print_function
from Autodesk.Revit.DB import (ElementId, ReferenceArray, Transaction, TransactionGroup, Line, Options, Solid,
                               GeometryInstance, Face, Edge, PlanarFace)
from System import Int64

dim = doc.GetElement(ElementId(Int64(int(args['id']))))
view = doc.GetElement(dim.OwnerViewId)
line = dim.Curve
d = line.Direction
o = line.Origin
mm = 304.8
refs = [r for r in dim.References]
i = int(args['i'])
a = int(args['a'])
anchor = refs[a]
target = refs[i]
e = doc.GetElement(target.ElementId)
out = ['ref {0}: {1}'.format(i, target.ConvertToStableRepresentation(doc).split(':', 1)[-1]),
       'anchor {0}: {1}'.format(a, anchor.ConvertToStableRepresentation(doc).split(':', 1)[-1]),
       'element {0} cat {1}'.format(e.Id.Value, e.Category.Id.Value if e.Category else '?')]
errs = []


def measure(x, y):
    ra = ReferenceArray()
    ra.Append(x)
    ra.Append(y)
    try:
        nd = doc.Create.NewDimension(view, Line.CreateBound(o - d, o + d), ra)
        return nd.Value * mm if nd is not None and nd.Value is not None else None
    except Exception as ex:
        errs.append(''.join(ch if ord(ch) < 128 else '?' for ch in u'{0}'.format(ex))[:100])
        return None


def walk(g, acc):
    for x in g:
        if isinstance(x, GeometryInstance):
            walk(x.GetInstanceGeometry(), acc)
        elif isinstance(x, Solid):
            for f in x.Faces:
                if f.Reference is not None:
                    acc.append(('face', f.Reference))
            for ed in x.Edges:
                if ed.Reference is not None:
                    acc.append(('edge', ed.Reference))
        elif hasattr(x, 'Reference') and x.Reference is not None:
            acc.append((type(x).__name__, x.Reference))


g = TransactionGroup(doc, 'probe')
g.Start()
try:
    t = Transaction(doc, 'probe')
    t.Start()
    cur = measure(anchor, target)
    out.append('now {0}'.format('?' if cur is None else '{0:.1f}'.format(cur)))
    for view_geo in (True, False):
        opt = Options()
        opt.ComputeReferences = True
        opt.IncludeNonVisibleObjects = True
        if view_geo:
            opt.View = view
        acc = []
        walk(e.get_Geometry(opt), acc)
        seen = set()
        res = []
        for kind, r in acc:
            s = r.ConvertToStableRepresentation(doc)
            if s in seen:
                continue
            seen.add(s)
            v = measure(anchor, r)
            if v is not None:
                res.append('{0} {1}={2:.1f}'.format(kind, s.split(':', 1)[-1], v))
        out.append(('view' if view_geo else 'model') + ' geometry ({0}): '.format(len(seen)) + ' | '.join(res))
    t.RollBack()
finally:
    g.RollBack()
out.append('errors: ' + ', '.join(sorted(set(errs))))
result = out
