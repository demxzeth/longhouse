using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Longhouse.UE5;

public sealed record SdkPropertyDescriptor(string Name, string CSharpType, int Offset, int ElementSize = 0);

public sealed record SdkFunctionDescriptor(string Name, string FullName, string ReturnType = "void");

public sealed record SdkClassDescriptor(
    string ClassName,
    string? SuperClassName,
    IReadOnlyList<SdkPropertyDescriptor> Properties,
    IReadOnlyList<SdkFunctionDescriptor> Functions);

/// <summary>
/// SDK Dumper and strongly-typed C# SDK generator for <c>Longhouse.SDK.MedievalDynasty</c>.
/// </summary>
public static class SdkDumper
{
    public const string DefaultSdkNamespace = "Longhouse.SDK.MedievalDynasty";

    private static readonly Regex ClassHeaderRegex = new(
        @"^(?:\[\d+\]\s+)?(?:Class|WidgetBlueprintGeneratedClass|BlueprintGeneratedClass)\s+(?<path>\S+?)(?:\s+\(0x[0-9A-Fa-f]+\))?$",
        RegexOptions.Compiled);

    private static readonly Regex PropRegex = new(
        @"FProperty:\s+(?<name>[^\s(]+)\s+\(Offset=0x(?<off>[0-9A-Fa-f]+),\s*Size=(?<size>\d+)\)",
        RegexOptions.Compiled);

    private static readonly Regex FuncRegex = new(
        @"UFunction:\s+(?<name>[^\s(]+)",
        RegexOptions.Compiled);

    public static IReadOnlyList<SdkClassDescriptor> DumpLiveClasses(int maxObjects = 4096)
    {
        int count = Math.Min(UObject.TotalObjectCount, maxObjects);
        var classes = new List<SdkClassDescriptor>();

        for (int i = 0; i < count; i++)
        {
            var obj = UObject.GetByIndex(i);
            if (obj == null)
            {
                continue;
            }

            string fullName = obj.GetFullName();
            if (!fullName.StartsWith("Class ", StringComparison.Ordinal))
            {
                continue;
            }

            var uclass = new UClass(obj.Address);
            var super = uclass.GetSuperClass();
            classes.Add(new SdkClassDescriptor(
                SanitizeIdentifier(uclass.GetName()),
                super != null ? SanitizeIdentifier(super.GetName()) : null,
                Array.Empty<SdkPropertyDescriptor>(),
                Array.Empty<SdkFunctionDescriptor>()));
        }

        return classes;
    }

    public static IReadOnlyList<SdkClassDescriptor> ParseUmgDump(string dumpFilePath, string? classFilter = null)
    {
        if (!File.Exists(dumpFilePath))
        {
            throw new FileNotFoundException("UMG dump file not found.", dumpFilePath);
        }

        var classes = new List<SdkClassDescriptor>();
        string? currentClass = null;
        var props = new List<SdkPropertyDescriptor>();
        var funcs = new List<SdkFunctionDescriptor>();

        void Flush()
        {
            if (currentClass == null) return;
            if (string.IsNullOrWhiteSpace(classFilter) ||
                currentClass.Contains(classFilter, StringComparison.OrdinalIgnoreCase))
            {
                classes.Add(new SdkClassDescriptor(
                    currentClass,
                    null,
                    props.ToList(),
                    funcs.ToList()));
            }
            props.Clear();
            funcs.Clear();
            currentClass = null;
        }

        foreach (var rawLine in File.ReadLines(dumpFilePath))
        {
            string line = rawLine.Trim();
            var hm = ClassHeaderRegex.Match(line);
            if (hm.Success)
            {
                Flush();
                string path = hm.Groups["path"].Value;
                int lastDot = path.LastIndexOf('.');
                currentClass = (lastDot >= 0 ? path[(lastDot + 1)..] : path).Trim();
                continue;
            }

            if (currentClass == null)
            {
                continue;
            }

            var pm = PropRegex.Match(line);
            if (pm.Success)
            {
                string propName = pm.Groups["name"].Value;
                int offset = int.Parse(pm.Groups["off"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                int size = int.Parse(pm.Groups["size"].Value, CultureInfo.InvariantCulture);
                string csType = MapSizeToCSharpType(propName, size);
                props.Add(new SdkPropertyDescriptor(propName, csType, offset, size));
                continue;
            }

            var fm = FuncRegex.Match(line);
            if (fm.Success)
            {
                string fnName = fm.Groups["name"].Value;
                funcs.Add(new SdkFunctionDescriptor(fnName, $"{currentClass}.{fnName}"));
            }
        }

        Flush();
        return classes;
    }

    public static int GenerateFromUmgDump(
        string dumpFilePath,
        string outputDir,
        string? classFilter = null,
        string sdkNamespace = DefaultSdkNamespace)
    {
        var descriptors = ParseUmgDump(dumpFilePath, classFilter);
        return WriteSdkFiles(descriptors, outputDir, sdkNamespace);
    }

    public static string GenerateClassFromMetadataJson(
        string json,
        string sdkNamespace = DefaultSdkNamespace)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string className = root.GetProperty("name").GetString() ?? "UnknownClass";
        string? superName = root.TryGetProperty("super", out var sup) ? sup.GetString() : null;

        var props = new List<SdkPropertyDescriptor>();
        if (root.TryGetProperty("properties", out var propsEl) && propsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in propsEl.EnumerateArray())
            {
                string pName = p.GetProperty("name").GetString() ?? "Prop";
                int offset = p.TryGetProperty("offset", out var o) ? o.GetInt32() : 0;
                int size = p.TryGetProperty("size", out var s) ? s.GetInt32() : 0;
                props.Add(new SdkPropertyDescriptor(pName, MapSizeToCSharpType(pName, size), offset, size));
            }
        }

        var funcs = new List<SdkFunctionDescriptor>();
        if (root.TryGetProperty("functions", out var funcsEl) && funcsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in funcsEl.EnumerateArray())
            {
                string fName = f.GetString() ?? "Func";
                funcs.Add(new SdkFunctionDescriptor(fName, $"{className}.{fName}"));
            }
        }

        return GenerateCSharpSource(new SdkClassDescriptor(className, superName, props, funcs), sdkNamespace);
    }

    public static string GenerateCSharpSource(
        SdkClassDescriptor descriptor,
        string sdkNamespace = DefaultSdkNamespace)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated by Longhouse.UE5.SdkDumper />");
        sb.AppendLine("using Longhouse.UE5;");
        sb.AppendLine();
        sb.AppendLine($"namespace {sdkNamespace};");
        sb.AppendLine();

        string baseType = string.IsNullOrWhiteSpace(descriptor.SuperClassName)
            ? "UObject"
            : SanitizeIdentifier(descriptor.SuperClassName);

        string className = SanitizeIdentifier(descriptor.ClassName);
        sb.AppendLine($"public partial class {className} : {baseType}");
        sb.AppendLine("{");
        sb.AppendLine($"    public {className}(nint address) : base(address) {{ }}");

        foreach (var prop in descriptor.Properties)
        {
            string safeProp = SanitizeIdentifier(prop.Name);
            sb.AppendLine();
            sb.AppendLine($"    // Offset: 0x{prop.Offset:X}, Size: {prop.ElementSize}");
            if (prop.CSharpType == "UObject?")
            {
                sb.AppendLine($"    public UObject? {safeProp} => GetObjectProperty(\"{prop.Name}\");");
            }
            else if (prop.CSharpType == "string?")
            {
                sb.AppendLine($"    public string? {safeProp} => TryGetStringProperty(\"{prop.Name}\", out var v) ? v : null;");
            }
            else if (prop.CSharpType is "bool" or "int" or "float" or "double" or "byte")
            {
                sb.AppendLine($"    public {prop.CSharpType} {safeProp}");
                sb.AppendLine("    {");
                sb.AppendLine($"        get => TryGetProperty<{prop.CSharpType}>(\"{prop.Name}\", out var v) ? v : default;");
                sb.AppendLine($"        set => TrySetProperty(\"{prop.Name}\", value);");
                sb.AppendLine("    }");
            }
            else
            {
                sb.AppendLine($"    public {prop.CSharpType} {safeProp} => default!;");
            }
        }

        foreach (var fn in descriptor.Functions)
        {
            string safeFn = SanitizeIdentifier(fn.Name);
            sb.AppendLine();
            sb.AppendLine($"    // UE Function: {fn.FullName}");
            sb.AppendLine($"    public void {safeFn}(nint @params = 0)");
            sb.AppendLine("    {");
            sb.AppendLine("        if (@params == 0) { InvokeNoParams(\"" + fn.Name + "\"); return; }");
            sb.AppendLine($"        var fn = GetClass()?.FindFunction(\"{fn.Name}\");");
            sb.AppendLine("        if (fn != null) ProcessEvent(fn, @params);");
            sb.AppendLine("    }");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    public static int WriteSdkFiles(
        IEnumerable<SdkClassDescriptor> descriptors,
        string outputDirectory,
        string sdkNamespace = DefaultSdkNamespace)
    {
        Directory.CreateDirectory(outputDirectory);
        int written = 0;
        foreach (var desc in descriptors)
        {
            string fileName = $"{SanitizeIdentifier(desc.ClassName)}.g.cs";
            string path = Path.Combine(outputDirectory, fileName);
            File.WriteAllText(path, GenerateCSharpSource(desc, sdkNamespace));
            written++;
        }

        return written;
    }

    private static string MapSizeToCSharpType(string propName, int size)
    {
        if (size == 24 || size == 16)
        {
            if (propName.Contains("Text", StringComparison.OrdinalIgnoreCase) ||
                propName.Contains("Name", StringComparison.OrdinalIgnoreCase) ||
                propName.Contains("String", StringComparison.OrdinalIgnoreCase))
            {
                return "string?";
            }
        }

        return size switch
        {
            1 => "bool",
            4 => propName.Contains("Index", StringComparison.OrdinalIgnoreCase) ||
                 propName.Contains("Count", StringComparison.OrdinalIgnoreCase) ||
                 propName.Contains("Year", StringComparison.OrdinalIgnoreCase) ||
                 propName.Contains("Day", StringComparison.OrdinalIgnoreCase)
                ? "int"
                : "float",
            8 => "UObject?",
            16 or 24 => "string?",
            _ => "nint"
        };
    }

    private static string SanitizeIdentifier(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "UnknownType";
        }

        var chars = name.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        if (char.IsDigit(chars[0]))
        {
            return "_" + new string(chars);
        }

        return new string(chars);
    }
}
