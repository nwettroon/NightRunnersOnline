using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

var dir = args[0];
var outFile = args[1];
var patterns = args.Skip(2).Select(p => new Regex(p)).ToArray();

var files = Directory.GetFiles(dir, "*.dll");
var resolver = new PathAssemblyResolver(files);
using var mlc = new MetadataLoadContext(resolver, Environment.GetEnvironmentVariable("CORE_ASM") ?? "Il2Cppmscorlib");
var sb = new StringBuilder();

foreach (var f in files)
{
    Assembly asm;
    try { asm = mlc.LoadFromAssemblyPath(f); } catch { continue; }
    foreach (var t in asm.GetTypes())
    {
        string full;
        try { full = t.FullName ?? t.Name; } catch { continue; }
        bool hit = patterns.Any(p => p.IsMatch(full));
        try
        {
            hit |= t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Any(fl => patterns.Any(p => p.IsMatch(fl.Name)));
        }
        catch { }
        if (!hit) continue;

        sb.AppendLine($"== {Path.GetFileName(f)} :: {Safe(() => t.IsValueType ? "struct" : "class")} {full} : {Safe(() => t.BaseType?.FullName)}");
        foreach (var fl in Safe(() => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).ToList(), new()))
            sb.AppendLine($"   F {(fl.IsPublic ? "+" : "-")} {Safe(() => fl.FieldType.Name)} {fl.Name}");
        foreach (var pr in Safe(() => t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).ToList(), new()))
            sb.AppendLine($"   P {Safe(() => pr.PropertyType.Name)} {pr.Name} {(pr.CanRead ? "get" : "")}{(pr.CanWrite ? "set" : "")}");
        foreach (var m in Safe(() => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).ToList(), new()))
            sb.AppendLine($"   M {(m.IsPublic ? "+" : "-")}{(m.IsStatic ? "s" : "")} {Safe(() => m.ReturnType.Name)} {m.Name}({string.Join(", ", Safe(() => m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToList(), new()))})");
        sb.AppendLine();
    }
}

File.WriteAllText(outFile, sb.ToString());
Console.WriteLine($"Wrote {outFile} ({sb.Length} chars)");

static T Safe<T>(Func<T> f, T? fallback = default) { try { return f(); } catch { return fallback!; } }
