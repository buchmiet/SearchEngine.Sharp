using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using SearchEngine;

namespace SearchEngine.Profiling;

/// <summary>
/// Where the memory of an index goes: builds an index with <c>IndexUpdater.RebuildFrom</c>
/// and sums the size of every object that the published snapshot reaches, grouped by the path of fields it is reached
/// through.
/// The strings of the input names are left out: the snapshot shares them with the caller (its sort texts).
/// </summary>
static class MemoryBreakdown
{
    const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Run(Args a)
    {
        int n = a.Int("n", 1_000_000);
        int seed = a.Int("seed", 2026);
        var (_, files) = Corpus.Generate(n, seed);
        var names = files.Select(f => f.Name).ToArray();

        var provider = new IndexSnapshotProvider();
        var updater = new IndexUpdater(provider);
        var entries = new Dictionary<int, string>(n);
        for (int i = 0; i < n; i++)
            entries[i] = names[i];

        updater.RebuildFrom(entries);
        entries = null;

        var shared = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (string name in names)
            shared.Add(name);

        var totals = Sum(provider, shared);
        long total = totals.Values.Sum();
        foreach (var (field, bytes) in totals.OrderByDescending(t => t.Value).Where(t => t.Value >= 1024))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                mode = "memory",
                label = a.Opt("label"),
                n,
                field,
                bytes,
                bytesPerEntry = (double)bytes / n,
            }));
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            mode = "memory",
            label = a.Opt("label"),
            n,
            field = "TOTAL",
            bytes = total,
            bytesPerEntry = (double)total / n,
        }));
        GC.KeepAlive(names);
        GC.KeepAlive(provider);
    }

    // Shallow size of each object reachable from root (object header and method table 16 bytes, arrays 24 bytes plus
    // the elements, a string 22 bytes plus two per character), summed per path of field names.
    static Dictionary<string, long> Sum(object root, HashSet<object> skip)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var totals = new Dictionary<string, long>();
        var pending = new Stack<(object Value, string Path)>();
        pending.Push((root, "snapshot"));
        while (pending.Count > 0)
        {
            var (value, path) = pending.Pop();
            if (value is Type or Delegate or Assembly or Module || skip.Contains(value) || !seen.Add(value))
                continue;

            var type = value.GetType();
            long size;
            if (value is string s)
            {
                size = 22 + 2L * s.Length;
            }
            else if (type.IsArray)
            {
                var element = type.GetElementType()!;
                var array = (Array)value;
                if (element.IsPrimitive)
                {
                    size = 24 + (long)array.Length * Marshal.SizeOf(element);
                }
                else if (!element.IsValueType)
                {
                    size = 24 + 8L * array.Length;
                    foreach (object? item in array)
                    {
                        if (item is not null)
                            pending.Push((item, Child(path, "[]")));
                    }
                }
                else
                {
                    size = 24 + (long)array.Length * StructSize(element);
                    foreach (object? item in array)
                        Visit(item, Child(path, "[]"), pending);
                }
            }
            else
            {
                size = 16 + InstanceSize(type);
                Visit(value, path, pending);
            }

            totals[path] = totals.GetValueOrDefault(path) + size;
        }

        return totals;
    }

    // One string per distinct path, not one per object that is reached through it.
    static readonly Dictionary<(string, string), string> Paths = [];

    static string Child(string path, string suffix)
    {
        if (!Paths.TryGetValue((path, suffix), out string? child))
            Paths[(path, suffix)] = child = path + suffix;
        return child;
    }

    static long StructSize(Type type)
    {
        long size = 0;
        foreach (var field in type.GetFields(Fields))
            size += field.FieldType.IsPrimitive ? Marshal.SizeOf(field.FieldType) : field.FieldType.IsValueType ? StructSize(field.FieldType) : 8;
        return (size + 7) / 8 * 8;
    }

    static long InstanceSize(Type type)
    {
        long size = 0;
        for (var t = type; t is not null; t = t.BaseType)
        {
            foreach (var field in t.GetFields(Fields | BindingFlags.DeclaredOnly))
            {
                var fieldType = field.FieldType;
                size += fieldType.IsEnum ? 4 : fieldType.IsPrimitive ? Marshal.SizeOf(fieldType) : fieldType.IsValueType ? StructSize(fieldType) : 8;
            }
        }

        return (size + 7) / 8 * 8;
    }

    // Queues the objects that the fields of value (and of its struct fields) refer to.
    static void Visit(object? value, string path, Stack<(object, string)> pending)
    {
        if (value is null)
            return;

        for (var t = value.GetType(); t is not null; t = t.BaseType)
        {
            foreach (var field in t.GetFields(Fields | BindingFlags.DeclaredOnly))
            {
                var fieldType = field.FieldType;
                if (fieldType.IsPrimitive || fieldType.IsEnum || field.IsStatic)
                    continue;

                if (fieldType.IsPointer || fieldType == typeof(IntPtr) || fieldType == typeof(UIntPtr))
                    continue;

                object? child = field.GetValue(value);
                if (child is null or Pointer)
                    continue;

                if (fieldType.IsValueType)
                    Visit(child, path, pending);
                else
                    pending.Push((child, Child(path, "." + field.Name)));
            }
        }
    }
}
