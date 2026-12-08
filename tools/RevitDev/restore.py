# -*- coding: utf-8 -*-
# «Только вернуть оформление» из свежей сборки модуля (out\Releases\2026, dev.txt) — без перезапуска Revit и без окон.
# Выполняется в Revit через /exec (startup.py): doc — открытая отражённая модель, args:
#   sheets — отбор листов, как в окне «Отразить блок» (номер или часть имени), обязательно;
#   bin    — файл запомненного (по умолчанию — самый свежий в «Запомнено»);
#   keep   — true: оставить результат в модели (одно Ctrl+Z); по умолчанию — откатить после снимков (модель как была);
#   shots  — false: без снимков листов.
# Пишет в %LocalAppData%\RAS_v_2.0\RAS-Block Mirror Rotation\Dev\<время>: журнал.txt, разбор.txt, после\*.png.
from __future__ import print_function
import os
import io
import glob
import datetime

import clr
from System import AppDomain, ResolveEventHandler, Activator, Array, Object, Type, Int32, Int64
from System.IO import File
from System.Reflection import Assembly, BindingFlags
from Autodesk.Revit.DB import FilteredElementCollector, ViewSheet, Viewport, TransactionGroup, ElementId

ALL = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
ROOT = r'D:\Code\RAS_v_2.0\out\Releases\2026'
DATA = os.path.join(os.environ['LOCALAPPDATA'], 'RAS_v_2.0', 'RAS-Block Mirror Rotation')


# Свежая сборка модуля — в своём выгружаемом контексте (AssemblyLoadContext, collectible), после прогона — выгрузить.
# Assembly.Load(байты) оставлял копии сборки в Revit навсегда, и WPF плагина по имени «RASv2.BlockMirrorRotation»
# находил копию моста — окно «Отразить блок» не открывалось: «отсутствует ресурс … ui/mirrorwindow.xaml» (01.12.2026).
from System import GC, Func
from System.IO import MemoryStream
from System.Reflection import AssemblyName
from System.Runtime.Loader import AssemblyLoadContext


def _loaded(name):
    # нужная зависимость (RASv2.Core и прочие) — та, что уже загружена плагином, не из контекста моста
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
pdb = os.path.join(folder, 'RASv2.BlockMirrorRotation.pdb')
alc = AssemblyLoadContext('ras-dev ' + build, True)
alc.Resolving += Func[AssemblyLoadContext, AssemblyName, Assembly](lambda ctx, an: _loaded(an.Name))
# имя сборки копии — другое («…RotatioD», та же длина): выгрузить копию нельзя (IronPython держит её типы), а окно
# «Отразить блок» плагина ищет свою сборку по имени и находило копию моста (01.12.2026). Меняется строка имени в
# метаданных (с нулём на конце): имя сборки и пространство имён корня модуля; .Revit и .Logic — другие строки
from System.Text import Encoding
_latin = Encoding.GetEncoding(28591)
_raw = _latin.GetString(File.ReadAllBytes(dll))
_renamed = _raw.replace(u'RASv2.BlockMirrorRotation\x00', u'RASv2.BlockMirrorRotatioD\x00')
if _renamed == _raw:
    raise Exception('имя сборки в метаданных не найдено — копия моста не переименована')
asm = alc.LoadFromStream(MemoryStream(_latin.GetBytes(_renamed)),
                         MemoryStream(File.ReadAllBytes(pdb)) if os.path.isfile(pdb) else None)


def T(name):
    return asm.GetType('RASv2.BlockMirrorRotation.' + name, True)


def F(obj, name):
    t = obj.GetType()
    f = t.GetField(name, ALL)
    if f is not None:
        return f.GetValue(obj)
    return t.GetProperty(name, ALL).GetValue(obj, None)


def M(t, name, obj, *a):
    ms = [m for m in t.GetMethods(ALL) if m.Name == name and len(m.GetParameters()) == len(a)]
    if not ms:
        raise Exception('нет метода {0}.{1}/{2}'.format(t.Name, name, len(a)))
    return ms[0].Invoke(obj, Array[Object](list(a)))


def ListOf(t):
    return Activator.CreateInstance(Type.GetType('System.Collections.Generic.List`1').MakeGenericType(Array[Type]([t])))


def Add(lst, item):
    lst.GetType().GetMethod('Add').Invoke(lst, Array[Object]([item]))


SnapshotFile = T('Revit.SnapshotFile')
Snapshot = T('Revit.Snapshot')
Restorer = T('Revit.Restorer')
SheetShots = T('Revit.SheetShots')
PlanTransform = T('Logic.PlanTransform')
PointPair = T('Logic.PointPair')

# только копия для опытов: мост работает с активным документом, а разработчик может переключиться на рабочую модель
# (02.12.2026 — в том же Revit открыли рабочую модель КЖ)
# args.doc — начало имени (по умолчанию «Тест_Зеркало_5»: отражённая копия; 02.12.2026 активной стала неотражённая
# «Тест_Зеркало_0» после выгрузки её листов в картинки)
_want = args.get('doc') or u'Тест_Зеркало_5'
if doc is None or not doc.Title.startswith(_want):
    raise Exception(u'активен не «{0}…» ({1}) — прогон не запущен'.format(_want, doc.Title if doc else u'нет документа'))

filt = (args.get('sheets') or u'').strip()
numbers = args.get('numbers')
if not filt and not numbers:
    raise Exception('укажите sheets — отбор листов, или numbers — номера листов')
binpath = args.get('bin')
if not binpath:
    bins = sorted(glob.glob(os.path.join(DATA, u'Запомнено', '*.bin')), key=os.path.getmtime)
    binpath = bins[-1]
saved = M(SnapshotFile, 'Load', None, binpath)
snapshot = F(saved, 'Snapshot')

sheets = M(SheetShots, 'Sheets', None, doc, filt)
if numbers:
    wanted = set(u'{0}'.format(n) for n in numbers)
    sheets = [s for s in sheets if s.SheetNumber in wanted]
    filt = u'номера ' + u', '.join(sorted(wanted, key=lambda x: (len(x), x)))
only = set()
sheetIds = ListOf(clr.GetClrType(ElementId))
for s in sheets:
    Add(sheetIds, s.Id)
    for v in s.GetAllPlacedViews():
        only.add(v.Value)
views = F(snapshot, 'Views')
vsType = views.GetType().GetGenericArguments()[0]
chosen = ListOf(vsType)
for v in views:
    if F(v, 'Id').Value in only:
        Add(chosen, v)
if chosen.Count == 0:
    raise Exception(u'на листах «{0}» нет запомненных видов'.format(filt))
sub = M(Snapshot, 'With', snapshot, chosen)

# модель — как сразу после отражения? размеры и отметки этих видов, которых нет, — оформление уже возвращали
gone = 0
total = 0
for v in chosen:
    for d in list(F(v, 'Dimensions')) + list(F(v, 'Spots')):
        total += 1
        if doc.GetElement(F(d, 'Id')) is None:
            gone += 1

points = F(snapshot, 'ModelPoints')
now = M(Snapshot, 'ModelPointsOf', None, doc, points.Keys)
pairs = ListOf(PointPair)
for key in list(now.Keys):
    was = points[key]
    got = now[key]
    Add(pairs, Activator.CreateInstance(PointPair, Array[Object]([was.X, was.Y, got.X, got.Y])))
transform = M(PlanTransform, 'Fit', None, pairs)
if transform is None:
    raise Exception('не понять отражение — мало точек')

stamp = datetime.datetime.now().strftime('%Y-%m-%d %H-%M-%S')
out = os.path.join(DATA, 'Dev', stamp)
os.makedirs(out)
restorer = Activator.CreateInstance(Restorer, ALL, None, Array[Object]([doc, transform]), None)
group = TransactionGroup(doc, 'RAS dev: оформление')
group.Start()
report = None
shots = None
probe = []
# watch: «id,id» — в какой операции Revit удалил эти элементы (DocumentChanged)
watch = set(int(x) for x in str(args.get('watch', '')).split(',') if x.strip())
watchHandler = None
if watch:
    from System import EventHandler
    from Autodesk.Revit.DB.Events import DocumentChangedEventArgs

    def _changed(sender, e):
        gone_ = [int(i.Value) for i in e.GetDeletedElementIds() if int(i.Value) in watch]
        if gone_:
            probe.append(u'удалены {0} в «{1}»'.format(gone_, u'; '.join(e.GetTransactionNames())))
        changed_ = [int(i.Value) for i in e.GetModifiedElementIds() if int(i.Value) in watch]
        if changed_:
            probe.append(u'изменены {0} в «{1}»'.format(changed_, u'; '.join(e.GetTransactionNames())))
    watchHandler = EventHandler[DocumentChangedEventArgs](_changed)
    doc.Application.DocumentChanged += watchHandler
# предупреждения, дошедшие до Revit мимо обработчиков операций (окна у человека), — счёт и удаление, как в MirrorApp
from System import EventHandler as _EH
from Autodesk.Revit.DB.Events import FailuresProcessingEventArgs
from Autodesk.Revit.DB import FailureSeverity
_late = {}


def _failures(sender, e):
    fa = e.GetFailuresAccessor()
    if not fa.GetDocument().Equals(doc):
        return
    for m in fa.GetFailureMessages():
        if m.GetSeverity() != FailureSeverity.Warning:
            # ошибка мимо обработчиков операций — окно Revit «Ошибка - необходимо исправить» останавливало прогон мостом
            # до нажатия «Отмена» (07.12.2026, прогон 80–109: «Зависимости не выполняются»): запомнить и откатить операцию
            key = u'ОШИБКА {0} | {1} | {2}'.format(m.GetDescriptionText(), fa.GetTransactionName(),
                                                   u', '.join(str(i.Value) for i in list(m.GetFailingElementIds())[:5]))
            _late[key] = _late.get(key, 0) + 1
            from Autodesk.Revit.DB import FailureProcessingResult
            e.SetProcessingResult(FailureProcessingResult.ProceedWithRollBack)
            continue
        key = u'{0} | {1}'.format(m.GetDescriptionText(), u'; '.join(e.GetFailuresAccessor().GetTransactionName() for _ in [0]))
        _late[key] = _late.get(key, 0) + 1
        fa.DeleteWarning(m)
failHandler = _EH[FailuresProcessingEventArgs](_failures)
doc.Application.FailuresProcessing += failHandler
# exp: «шаг,шаг» — выключить правила модуля на этот прогон (Restorer.Off, переменная RAS_MIRROR_EXP)
from System import Environment as _Env
_Env.SetEnvironmentVariable('RAS_MIRROR_EXP', args.get('exp') or '')
try:
    # оси переименовываются, как делает разработчик (01.12.2026: «мы и так оси переназываем, чтобы снизу вверх шли А Б В»);
    # rename: false — без переименования
    report = M(Restorer, 'Run', restorer, sub, bool(args.get('rename', True)), None)
    if args.get('shots', True):
        errors = ListOf(clr.GetClrType(str))
        n = M(SheetShots, 'Export', None, doc, sheetIds, os.path.join(out, u'после'), None, errors)
        shots = u'{0} из {1}'.format(n, sheetIds.Count) + (u'; ' + u'; '.join(list(errors)) if errors.Count else u'')
    # probe_file: файл Python — выполнить перед откатом (doc, args; дописывает строки в probe)
    if args.get('probe_file'):
        with io.open(args['probe_file'], encoding='utf-8') as pf:
            exec(pf.read(), {'doc': doc, 'args': args, 'probe': probe, 'snapshot': snapshot, 'transform': transform, 'F': F})
    # probe: «id,id» — размеры перед откатом (значения, ссылки, скрыт ли на виде)
    for pid in [x for x in str(args.get('probe', '')).split(',') if x.strip()]:
        el = doc.GetElement(ElementId(Int64(int(pid))))
        if el is None:
            probe.append(u'{0}: нет'.format(pid))
            continue
        try:
            loc = el.Location
            if loc is not None and hasattr(loc, 'Curve'):
                c = loc.Curve
                probe.append(u'{0}: линия {1} → {2}'.format(pid, c.GetEndPoint(0) * 304.8, c.GetEndPoint(1) * 304.8))
                continue
            if loc is not None and hasattr(loc, 'Point'):
                probe.append(u'{0}: точка {1}'.format(pid, loc.Point * 304.8))
                continue
            vals = [round(sg.Value * 304.8, 1) for sg in el.Segments] if el.NumberOfSegments else [round(el.Value * 304.8, 1)]
            rs = [r.ConvertToStableRepresentation(doc).split(':', 1)[-1] + u' e' + str(r.ElementId.Value) for r in el.References]
            ov = doc.GetElement(el.OwnerViewId)
            probe.append(u'{0}: {1}; ссылки {2}; скрыт {3}'.format(pid, vals, rs, el.IsHidden(ov)))
        except Exception as ex:
            probe.append(u'{0}: {1}'.format(pid, ex))
finally:
    doc.Application.FailuresProcessing -= failHandler
    for k, v in sorted(_late.items(), key=lambda x: -x[1]):
        probe.append(u'предупреждение мимо операции: {0} — {1}'.format(k, v))
    if watchHandler is not None:
        doc.Application.DocumentChanged -= watchHandler
    if args.get('keep'):
        group.Assimilate()
    else:
        group.RollBack()

sheetOf = {}
for vp in FilteredElementCollector(doc).OfClass(Viewport):
    sh = doc.GetElement(vp.SheetId)
    if sh is not None:
        sheetOf[vp.ViewId.Value] = u'{0} · {1}'.format(sh.SheetNumber, sh.Name)
counts = {}
for f in report.GetType().GetFields(ALL):
    if f.FieldType == clr.GetClrType(Int32):
        counts[f.Name] = f.GetValue(report)
rows = []
for r in F(report, 'Rows'):
    vid = F(r, 'ViewId')
    rows.append(u'{0} | {1} | {2} | {3}'.format(sheetOf.get(vid.Value, u'—') if vid is not None else u'—', F(r, 'View'), F(r, 'Element'), F(r, 'Problem')))
notes = [u'  · ' + n for n in F(report, 'Notes')]
before = os.path.join(F(saved, 'ShotsDir') or u'', u'до')
with io.open(os.path.join(out, u'журнал.txt'), 'w', encoding='utf-8') as f:
    f.write(u'сборка {0}; запомнено {1}; листы «{2}»: видов {3}; уже возвращали (нет размеров и отметок) {4} из {5}; {6}\n'.format(
        build, binpath, filt, chosen.Count, gone, total, u'оставлено в модели' if args.get('keep') else u'откачено'))
    f.write(u'снимки после: {0}; до — {1}\n'.format(shots, before))
    f.write(u'; '.join(u'{0} {1}'.format(k, counts[k]) for k in sorted(counts)) + u'\n')
    for n in notes:
        f.write(n + u'\n')
    for r in rows:
        f.write(r + u'\n')
with io.open(os.path.join(out, u'разбор.txt'), 'w', encoding='utf-8') as f:
    for line in F(report, 'Debug'):
        f.write(line + u'\n')
result = {'build': build, 'out': out, 'before': before, 'views': chosen.Count, 'gone': gone, 'total': total,
          'rows': len(rows), 'shots': shots, 'kept': bool(args.get('keep'))}
if probe:
    result['probe'] = probe
print(u'готово: {0}'.format(out))

# контекст моста — выгрузить: сборка уйдёт из Revit, когда на неё не останется ссылок (следующий прогон начинается с GC)
restorer = report = saved = snapshot = sub = transform = None
SnapshotFile = Snapshot = Restorer = SheetShots = PlanTransform = PointPair = None
asm = None
alc.Unload()
alc = None
