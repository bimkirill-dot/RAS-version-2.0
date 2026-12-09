using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using RASv2.Core;

namespace RASv2.BlockMirrorRotation.Revit
{
    /// <summary>
    /// Отражение, запомненное в файл: оформление до отражения, что Revit сказал при отражении, снимки «до» — чтобы оформление
    /// возвращать отдельно, по листам, сколько угодно раз (разработчик, 24.11.2026: «отзеркалить блок, сохранить, а потом
    /// запускать исправитель оформления на отдельно выбранных листах — там сразу Ctrl+Z и быстрее проверять»).
    /// </summary>
    internal sealed class SavedRun
    {
        public string Doc;
        public string Title;
        public long At;
        public string Build;
        // видов запомнено — до Snapshot: для окна читается только начало файла (ReadInfo)
        public int Views;
        public string Journal;
        public string ShotsDir;
        public Dictionary<string, int> Warnings = new Dictionary<string, int>();
        public List<RevitFailure> Failures = new List<RevitFailure>();
        public Snapshot Snapshot;
    }

    /// <summary>
    /// Файл запомненного отражения: %LocalAppData%\RAS_v_2.0\RAS-Block Mirror Rotation\Запомнено\&lt;модель&gt;.bin — сжатый,
    /// поля по именам: файл, записанный прежней сборкой, читает и новая (лишнее пропускается, новое — по умолчанию).
    /// </summary>
    internal static class SnapshotFile
    {
        private const string Magic = "RASv2.BlockMirror.Saved";
        private const int Version = 1;

        public static string Folder(string localDataDir) => Path.Combine(localDataDir, "Запомнено");

        /// <summary>Файл этой модели: имя модели и короткая метка её пути (две модели с одним именем не путаются).</summary>
        public static string PathFor(string localDataDir, Document doc)
        {
            var key = string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName;
            string hash;
            using (var md5 = MD5.Create())
                hash = string.Concat(md5.ComputeHash(Encoding.UTF8.GetBytes(key.ToLowerInvariant())).Take(4).Select(b => b.ToString("x2")));
            var name = new string(doc.Title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            return Path.Combine(Folder(localDataDir), name + " " + hash + ".bin");
        }

        /// <summary>Запомненное для этой модели; его нет (модель сохранена под другим именем) — самое свежее; нет ничего — null.</summary>
        public static string Find(string localDataDir, Document doc)
        {
            var own = PathFor(localDataDir, doc);
            if (File.Exists(own)) return own;
            var dir = Folder(localDataDir);
            if (!Directory.Exists(dir)) return null;
            return new DirectoryInfo(dir).GetFiles("*.bin").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
        }

        public static void Save(string path, SavedRun run)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temp = path + ".tmp";
            using (var file = File.Create(temp))
            using (var zip = new GZipStream(file, CompressionLevel.Fastest))
            using (var w = new BinaryWriter(zip, Encoding.UTF8))
            {
                w.Write(Magic);
                w.Write(Version);
                Write(w, run);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
        }

        public static SavedRun Load(string path)
        {
            using (var file = File.OpenRead(path))
            using (var zip = new GZipStream(file, CompressionMode.Decompress))
            using (var r = new BinaryReader(zip, Encoding.UTF8))
            {
                if (r.ReadString() != Magic) throw new InvalidDataException("не файл запомненного отражения");
                var version = r.ReadInt32();
                if (version > Version) throw new InvalidDataException("файл записан более новой сборкой плагина");
                return (SavedRun)Bind(Read(r), typeof(SavedRun));
            }
        }

        /// <summary>Что показать в окне — имя, когда, видов; читается начало файла, до оформления (Snapshot — последнее поле).</summary>
        public static SavedRun ReadInfo(string path)
        {
            using (var file = File.OpenRead(path))
            using (var zip = new GZipStream(file, CompressionMode.Decompress))
            using (var r = new BinaryReader(zip, Encoding.UTF8))
            {
                if (r.ReadString() != Magic) throw new InvalidDataException("не файл запомненного отражения");
                if (r.ReadInt32() > Version) throw new InvalidDataException("файл записан более новой сборкой плагина");
                if (r.ReadByte() != Obj) throw new InvalidDataException("файл повреждён");
                var info = new SavedRun();
                var n = r.ReadInt32();
                for (var i = 0; i < n; i++)
                {
                    var name = r.ReadString();
                    if (name == nameof(SavedRun.Snapshot) || name == nameof(SavedRun.Journal)) break;
                    var v = Read(r);
                    if (name == nameof(SavedRun.Title)) info.Title = v as string;
                    else if (name == nameof(SavedRun.At) && v is long at) info.At = at;
                    else if (name == nameof(SavedRun.Views) && v is int views) info.Views = views;
                }
                return info;
            }
        }

        // ── запись: у каждого значения — метка вида ──

        private const byte Null = 0, Bool = 1, Int = 2, Long = 3, Double = 4, Str = 5, Id = 6, Point = 7, List = 8, Dict = 9, Obj = 10,
                           EnumValue = 11, Pair = 12;

        private static void Write(BinaryWriter w, object v)
        {
            switch (v)
            {
                case null: w.Write(Null); return;
                case ElementId id: w.Write(Id); w.Write(RevitCompat.Value(id)); return;
                case XYZ p: w.Write(Point); w.Write(p.X); w.Write(p.Y); w.Write(p.Z); return;
                case string s: w.Write(Str); w.Write(s); return;
                case bool b: w.Write(Bool); w.Write(b); return;
                case int i: w.Write(Int); w.Write(i); return;
                case long l: w.Write(Long); w.Write(l); return;
                case double d: w.Write(Double); w.Write(d); return;
            }
            var t = v.GetType();
            if (t.IsEnum)
            {
                w.Write(EnumValue);
                w.Write(Convert.ToInt64(v));
                return;
            }
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            {
                w.Write(Pair);
                Write(w, t.GetProperty("Key").GetValue(v));
                Write(w, t.GetProperty("Value").GetValue(v));
                return;
            }
            if (v is IDictionary dict)
            {
                w.Write(Dict);
                w.Write(dict.Count);
                foreach (DictionaryEntry e in dict)
                {
                    Write(w, e.Key);
                    Write(w, e.Value);
                }
                return;
            }
            if (v is IEnumerable items)
            {
                var list = items.Cast<object>().ToList();
                w.Write(List);
                w.Write(list.Count);
                foreach (var item in list) Write(w, item);
                return;
            }
            var fields = t.GetFields(BindingFlags.Public | BindingFlags.Instance);
            w.Write(Obj);
            w.Write(fields.Length);
            foreach (var f in fields)
            {
                w.Write(f.Name);
                Write(w, f.GetValue(v));
            }
        }

        // ── чтение: сначала дерево, потом — в нужные типы по именам полей ──

        private sealed class EnumNode { public long Value; }
        private sealed class PairNode { public object Key, Value; }
        private sealed class DictNode { public List<PairNode> Items = new List<PairNode>(); }
        private sealed class ObjNode { public Dictionary<string, object> Fields = new Dictionary<string, object>(); }

        private static object Read(BinaryReader r)
        {
            var tag = r.ReadByte();
            switch (tag)
            {
                case Null: return null;
                case Bool: return r.ReadBoolean();
                case Int: return r.ReadInt32();
                case Long: return r.ReadInt64();
                case Double: return r.ReadDouble();
                case Str: return r.ReadString();
                case Id: return RevitCompat.Id(r.ReadInt64());
                case Point: return new XYZ(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
                case EnumValue: return new EnumNode { Value = r.ReadInt64() };
                case Pair: return new PairNode { Key = Read(r), Value = Read(r) };
                case List:
                {
                    var n = r.ReadInt32();
                    var list = new List<object>(n);
                    for (var i = 0; i < n; i++) list.Add(Read(r));
                    return list;
                }
                case Dict:
                {
                    var n = r.ReadInt32();
                    var d = new DictNode();
                    for (var i = 0; i < n; i++) d.Items.Add(new PairNode { Key = Read(r), Value = Read(r) });
                    return d;
                }
                case Obj:
                {
                    var n = r.ReadInt32();
                    var o = new ObjNode();
                    for (var i = 0; i < n; i++)
                    {
                        var name = r.ReadString();
                        o.Fields[name] = Read(r);
                    }
                    return o;
                }
                default: throw new InvalidDataException("файл повреждён: метка " + tag);
            }
        }

        private static object Bind(object node, Type t)
        {
            if (node == null) return t.IsValueType ? Activator.CreateInstance(t) : null;
            if (node is EnumNode en)
                return t.IsEnum ? Enum.ToObject(t, en.Value) : (object)en.Value;
            if (t == typeof(object))
            {
                if (node is PairNode || node is DictNode || node is ObjNode || node is List<object>)
                    throw new InvalidDataException("файл повреждён: сложное значение без типа");
                return node;
            }
            if (t.IsAssignableFrom(node.GetType())) return node;
            if (t.IsEnum) return Enum.ToObject(t, Convert.ToInt64(node));
            if (t.IsPrimitive) return Convert.ChangeType(node, t);
            if (t.IsArray && node is List<object> items)
            {
                var e = t.GetElementType();
                var array = Array.CreateInstance(e, items.Count);
                for (var i = 0; i < items.Count; i++) array.SetValue(Bind(items[i], e), i);
                return array;
            }
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>) && node is List<object> listItems)
            {
                var e = t.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(t);
                foreach (var item in listItems) list.Add(Bind(item, e));
                return list;
            }
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>) && node is DictNode dn)
            {
                var a = t.GetGenericArguments();
                var dict = (IDictionary)Activator.CreateInstance(t);
                foreach (var p in dn.Items) dict[Bind(p.Key, a[0])] = Bind(p.Value, a[1]);
                return dict;
            }
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>) && node is PairNode pn)
            {
                var a = t.GetGenericArguments();
                return Activator.CreateInstance(t, Bind(pn.Key, a[0]), Bind(pn.Value, a[1]));
            }
            if (node is ObjNode on && t.IsClass)
            {
                var o = Activator.CreateInstance(t, true);
                foreach (var kv in on.Fields)
                {
                    var f = t.GetField(kv.Key, BindingFlags.Public | BindingFlags.Instance);
                    if (f != null) f.SetValue(o, Bind(kv.Value, f.FieldType));
                }
                return o;
            }
            throw new InvalidDataException("файл повреждён: " + node.GetType().Name + " вместо " + t.Name);
        }
    }
}
