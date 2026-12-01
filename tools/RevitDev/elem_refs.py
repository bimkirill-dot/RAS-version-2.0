# -*- coding: utf-8 -*-
# Опыт: грани и рёбра элемента (геометрия вида и модели) — их место вдоль направления вида «вправо» или «вверх» (мм).
# args: view — имя вида (латиницей не обязательно: сравнение по подстроке), id — номер элемента, dir — "right" | "up".
# Вывод латиницей (ответ моста).
from __future__ import print_function
from Autodesk.Revit.DB import (ElementId, FilteredElementCollector, View, Options, Solid, GeometryInstance, PlanarFace,
                               Line, Grid)
from System import Int64

name = args['view']
view = [v for v in FilteredElementCollector(doc).OfClass(View) if v.Name == name][0]
e = doc.GetElement(ElementId(Int64(int(args['id']))))
d = view.RightDirection if args.get('dir', 'right') == 'right' else view.UpDirection
mm = 304.8
out = ['view {0}, element {1}'.format(view.Id.Value, e.Id.Value)]


def walk(g, acc):
    for x in g:
        if isinstance(x, GeometryInstance):
            walk(x.GetInstanceGeometry(), acc)
        elif isinstance(x, Solid):
            for f in x.Faces:
                if f.Reference is not None and isinstance(f, PlanarFace) and abs(f.FaceNormal.DotProduct(d)) > 0.99:
                    acc.append(('face', f.Reference, f.Origin.DotProduct(d)))
            for ed in x.Edges:
                c = ed.AsCurve()
                if ed.Reference is not None and isinstance(c, Line) and abs(c.Direction.DotProduct(d)) < 0.01:
                    acc.append(('edge', ed.Reference, c.Origin.DotProduct(d)))


for withView in (True, False):
    opt = Options()
    opt.ComputeReferences = True
    opt.IncludeNonVisibleObjects = True
    if withView:
        opt.View = view
    acc = []
    walk(e.get_Geometry(opt), acc)
    seen = {}
    for k, r, pos in acc:
        s = r.ConvertToStableRepresentation(doc).split(':', 1)[-1]
        seen.setdefault(round(pos * mm, 1), []).append(k + ' ' + s)
    out.append(('view' if withView else 'model') + ': ' + ' | '.join('{0}: {1}'.format(p, ', '.join(v)) for p, v in sorted(seen.items())))
grids = []
for g in FilteredElementCollector(doc, view.Id).OfClass(Grid):
    c = g.Curve
    if isinstance(c, Line) and abs(c.Direction.DotProduct(d)) < 0.01:
        grids.append('{0}={1:.1f}'.format(''.join(ch if ord(ch) < 128 else '?' for ch in g.Name), c.Origin.DotProduct(d) * mm))
out.append('grids: ' + ', '.join(grids))
result = out
