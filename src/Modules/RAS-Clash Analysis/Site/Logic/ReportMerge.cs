using System;
using System.Collections.Generic;
using System.Linq;
using RASv2.ClashAnalysis.Reports;

namespace RASv2.ClashAnalysis.Site.Logic
{
    /// <summary>Коллизия, уже известная базе, — то, что нужно для слияния с новым отчётом.</summary>
    public sealed class KnownClash
    {
        public long Id { get; set; }
        public string IdentityKey { get; set; }
        public ClashState State { get; set; }
        /// <summary>Номер Navisworks в последнем появлении; null — не знаем (загружена до 18.11.2026).</summary>
        public string Guid { get; set; }
        /// <summary>Точка в последнем появлении; null — нет в отчёте.</summary>
        public ClashPoint Point { get; set; }
    }

    public enum MergeAction
    {
        /// <summary>Новая коллизия.</summary>
        New,
        /// <summary>Снова в отчёте, статус не меняется.</summary>
        Again,
        /// <summary>Была исправлена — и снова в отчёте: опять «Активная».</summary>
        Reappeared,
        /// <summary>Нет в отчёте (или Navisworks пишет «Исправлено»): «Активная» становится «Исправлена».</summary>
        Gone,
    }

    public sealed class MergeStep
    {
        public MergeAction Action { get; set; }
        /// <summary>Результат Navisworks из отчёта; у Gone — с пометкой «Исправлено», или null, если её нет в отчёте.</summary>
        public ClashResult Result { get; set; }
        /// <summary>Известная коллизия; у New — null.</summary>
        public KnownClash Known { get; set; }
        public string IdentityKey { get; set; }
        public ClashState NewState { get; set; }
        /// <summary>Статус меняется (событие в истории коллизии).</summary>
        public bool StateChanged { get; set; }
        /// <summary>Коллизия в отчёте и не исправлена — «есть в последнем отчёте».</summary>
        public bool Present { get; set; }
        /// <summary>Вернулась после исправления: была «Исправлена» — и снова в отчёте.</summary>
        public bool Returned { get; set; }
    }

    /// <summary>
    /// Слияние нового отчёта одной проверки с тем, что уже известно (DECISIONS.md модуля, «Коллизии: пара элементов, три
    /// статуса», «Связанные коллизии»). Без базы — проверяется тестами.
    /// <list type="bullet">
    /// <item>Коллизия — результат Navisworks: сколько в отчёте, столько и на сайте (с 18.11.2026; до того результаты одной
    /// пары элементов склеивались в одну коллизию). Результаты одной пары элементов (ClashRules.IdentityKey; порядок
    /// элементов не важен) — «связанные коллизии»: ключ пары, «~2», «~3»… (ClashRules.RelatedKey).</item>
    /// <item>Внутри пары коллизия узнаётся по номеру Navisworks (guid), иначе — по ближайшей точке, иначе — по порядку.</item>
    /// <item>Новая — статус из Navisworks («Исправлено» → «Исправлена», остальное — «Активная»).</item>
    /// <item>Известная — статус на сайте главнее статуса Navisworks: «Допущена» остаётся «Допущена».</item>
    /// <item>«Активная», которой нет в отчёте своей проверки (или Navisworks пишет «Исправлено»), — «Исправлена».</item>
    /// <item>«Исправлена», которая снова в отчёте, — опять «Активная», «вернулась после исправления».</item>
    /// <item>Отчёт неполный (в нём меньше коллизий, чем Navisworks насчитал в проверке, — выгружены не все статусы):
    /// пропавшие ничего не меняют.</item>
    /// </list>
    /// </summary>
    public static class ReportMerge
    {
        public static List<MergeStep> Plan(string testName, IEnumerable<KnownClash> known, IEnumerable<ClashResult> results, bool complete = true)
        {
            var knownList = known.ToList();
            var byPair = new Dictionary<string, List<KnownClash>>(StringComparer.Ordinal);
            foreach (var k in knownList)
            {
                var pair = ClashRules.PairOf(k.IdentityKey);
                if (!byPair.TryGetValue(pair, out var list)) byPair[pair] = list = new List<KnownClash>();
                list.Add(k);
            }
            // занятые ключи — и у исправленных: новой коллизии пары — свободный номер
            var used = new HashSet<string>(knownList.Select(k => k.IdentityKey), StringComparer.Ordinal);
            var matched = new HashSet<long>();
            var steps = new List<MergeStep>();

            // результаты по парам элементов; порядок — как в отчёте
            var all = results.ToList();
            var keys = ClashRules.IdentityKeys(testName, all);
            foreach (var group in Enumerable.Range(0, all.Count).GroupBy(i => keys[i], StringComparer.Ordinal))
            {
                var pairResults = group.Select(i => all[i]).ToList();
                var candidates = byPair.TryGetValue(group.Key, out var ks) ? ks.Where(k => !matched.Contains(k.Id)).ToList() : new List<KnownClash>();
                var found = Match(pairResults, candidates);
                for (var n = 0; n < pairResults.Count; n++)
                {
                    var r = pairResults[n];
                    var k = found[n];
                    // «Исправлено» в Navisworks — этого места в модели уже нет, хоть оно и в отчёте
                    var present = r.Status != NavisworksStatus.Resolved;
                    if (k == null)
                    {
                        steps.Add(new MergeStep
                        {
                            Action = MergeAction.New, Result = r, IdentityKey = FreeKey(group.Key, used),
                            NewState = present ? ClashRules.StateOf(r.Status) : ClashState.Fixed, Present = present,
                        });
                        continue;
                    }
                    matched.Add(k.Id);
                    if (!present)
                    {
                        steps.Add(Gone(k, r));
                        continue;
                    }
                    var reappeared = k.State == ClashState.Fixed;
                    steps.Add(new MergeStep
                    {
                        Action = reappeared ? MergeAction.Reappeared : MergeAction.Again, Result = r, Known = k, IdentityKey = k.IdentityKey,
                        NewState = reappeared ? ClashState.Active : k.State, StateChanged = reappeared, Present = true, Returned = reappeared,
                    });
                }
            }
            // неполный отчёт: про пропавшие ничего не известно — не трогаем
            if (complete)
                foreach (var k in knownList.Where(k => !matched.Contains(k.Id)))
                    steps.Add(Gone(k, null));
            return steps;
        }

        /// <summary>
        /// Какая известная коллизия пары — какой результат отчёта (null — новая): сначала тот же номер Navisworks, потом —
        /// ближайшие точки (парами, от самой близкой), без точек — по порядку.
        /// </summary>
        private static KnownClash[] Match(List<ClashResult> results, List<KnownClash> candidates)
        {
            var found = new KnownClash[results.Count];
            var free = new List<KnownClash>(candidates);
            for (var i = 0; i < results.Count && free.Count > 0; i++)
            {
                var guid = results[i].Guid;
                if (string.IsNullOrEmpty(guid)) continue;
                var k = free.FirstOrDefault(x => string.Equals(x.Guid, guid, StringComparison.OrdinalIgnoreCase));
                if (k == null) continue;
                found[i] = k;
                free.Remove(k);
            }
            if (free.Count == 0) return found;
            var options = new List<(double Distance, int Result, int Known)>();
            for (var i = 0; i < results.Count; i++)
            {
                if (found[i] != null) continue;
                for (var j = 0; j < free.Count; j++)
                {
                    var a = results[i].Point;
                    var b = free[j].Point;
                    // без точек — по порядку: дальше любой настоящей точки
                    var d = a != null && b != null
                        ? Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z))
                        : 1e12 + i * 1e4 + j;
                    options.Add((d, i, j));
                }
            }
            var taken = new HashSet<int>();
            foreach (var (_, i, j) in options.OrderBy(o => o.Distance).ThenBy(o => o.Result).ThenBy(o => o.Known))
            {
                if (found[i] != null || taken.Contains(j)) continue;
                found[i] = free[j];
                taken.Add(j);
            }
            return found;
        }

        /// <summary>Первый свободный ключ пары: сам ключ пары, потом «~2», «~3»…</summary>
        private static string FreeKey(string pairKey, HashSet<string> used)
        {
            for (var n = 1; ; n++)
            {
                var key = ClashRules.RelatedKey(pairKey, n);
                if (used.Add(key)) return key;
            }
        }

        /// <summary>Отчёт полный — в нём все коллизии проверки (итог Navisworks «всего» не больше, чем коллизий в отчёте; итога нет — полный).</summary>
        /// <remarks>
        /// Статусы Navisworks сайт не ведёт (DECISIONS.md, «Полный отчёт — все нерешённые коллизии»): нужно только, чтобы в файле
        /// были все нерешённые коллизии проверки. «Исправлено» в Navisworks можно и не выгружать — пропавшая и так «Исправлена».
        /// </remarks>
        public static bool IsComplete(ClashTest test)
        {
            if (test.Summary == null) return true;
            var open = test.Summary.Total - test.Summary.Resolved;
            var openInFile = Math.Max(test.OpenInFile, test.Results.Count(r => r.Status != NavisworksStatus.Resolved));
            return open <= openInFile;
        }

        /// <summary>
        /// Предохранитель: из отчёта пропало подозрительно много активных — больше 10 и больше половины. Так бывает, если
        /// в Navisworks не подгрузилась модель; но и если проверку честно исправили целиком. Поэтому — предупреждение у
        /// отчёта и «Вернуть активными», а не запрет (DECISIONS.md, «Предохранитель»).
        /// </summary>
        public static bool TooManyGone(int activeBefore, int gone) => gone > 10 && gone * 2 > activeBefore;

        private static MergeStep Gone(KnownClash k, ClashResult r)
        {
            var open = k.State == ClashState.Active;
            return new MergeStep
            {
                Action = MergeAction.Gone, Result = r, Known = k, IdentityKey = k.IdentityKey,
                NewState = open ? ClashState.Fixed : k.State, StateChanged = open, Present = false,
            };
        }
    }
}
