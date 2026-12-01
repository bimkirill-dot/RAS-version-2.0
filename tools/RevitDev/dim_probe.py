# -*- coding: utf-8 -*-
# Опыт: размер с изменившимися значениями — его ссылки и где стоят другие грани тех же стержней (временными размерами,
# всё откатывается). args: id — номер размера. Вывод латиницей (ответ моста).
from __future__ import print_function
import re
from Autodesk.Revit.DB import (ElementId, Reference, ReferenceArray, Transaction, TransactionGroup, Line, Dimension)

from System import Int64
dim = doc.GetElement(ElementId(Int64(int(args['id']))))
view = doc.GetElement(dim.OwnerViewId)
line = dim.Curve
d = line.Direction
o = line.Origin
mm = 304.8
refs = [r for r in dim.References]
stables = [r.ConvertToStableRepresentation(doc) for r in refs]
vals = [round(s.Value * mm, 1) for s in dim.Segments] if dim.NumberOfSegments else [round(dim.Value * mm, 1)]
out = ['values ' + ' / '.join(str(v) for v in vals)]
for i, s in enumerate(stables):
    e = doc.GetElement(refs[i].ElementId)
    out.append('{0}: {1} | {2}'.format(i, s.split(':', 1)[-1] if ':' in s else s, e.Category.Id.Value if e and e.Category else '?'))


def measure(a, b):
    ra = ReferenceArray()
    ra.Append(a)
    ra.Append(b)
    try:
        nd = doc.Create.NewDimension(view, Line.CreateBound(o - d, o + d), ra)
        v = nd.Value * mm if nd is not None and nd.Value is not None else None
        return v
    except Exception as ex:
        errs.append(''.join(ch if ord(ch) < 128 else '?' for ch in u'{0}'.format(ex))[:120])
        return None


errs = []


rx = re.compile(r':11(\d\d)(\d{3})$')
g = TransactionGroup(doc, 'probe')
g.Start()
try:
    t = Transaction(doc, 'probe')
    t.Start()
    anchor = None
    for k in range(len(refs)):
        if all(measure(refs[k], refs[j]) is not None for j in range(len(refs)) if j != k and j < 4 and not rx.search(stables[j])):
            anchor = refs[k]
            out.append('anchor ' + str(k))
            break
    if anchor is None:
        anchor = refs[1]
    for i, s in enumerate(stables):
        m = rx.search(s)
        if not m:
            continue
        cur = measure(anchor, refs[i])
        cands = []
        for code in range(0, 13):
            for tail in sorted(set([m.group(2), '000', '001', '002', '003'])):
                c = s[:m.start()] + ':11{0:02d}{1}'.format(code, tail)
                try:
                    cr = Reference.ParseFromStableRepresentation(doc, c)
                except Exception:
                    continue
                v = measure(anchor, cr)
                if v is not None:
                    cands.append('{0:02d}{1}={2:.1f}'.format(code, tail, v))
        out.append('ref {0} now {1} | variants: {2}'.format(i, '{0:.1f}'.format(cur) if cur is not None else '?', ', '.join(cands)))
    t.RollBack()
finally:
    g.RollBack()
out.append('errors: ' + ', '.join(sorted(set(errs))))
result = out
