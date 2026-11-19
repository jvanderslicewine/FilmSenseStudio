// Keeps an XML documentation file to the assembly's public API: each <member name="X:..."> is looked up in the
// assembly (MetadataLoadContext: nothing is run) and kept only when its type is visible outside the assembly and a
// public or protected member of that name (and, for methods, parameter count) exists.
//   xmldoc [--strip] <assembly.dll> <assembly.xml> [references.txt]
//   xmldoc --friends <assembly.dll>   (its InternalsVisibleTo friends, for the release check)
// --strip rewrites the file without the others; otherwise they are listed and the exit code is 1 when there are any.
// references.txt: the assembly's references, one path per line (the build passes them; else its own folder is used).
using System.Reflection;
using System.Xml.Linq;

// xmldoc --friends <assembly.dll>: lists the assembly's InternalsVisibleTo friends (the release check reads them).
if (args.Length == 2 && args[0] == "--friends")
{
    using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(args[1]));
    var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
    foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
    {
        var ca = md.GetCustomAttribute(h);
        if (ca.Constructor.Kind != System.Reflection.Metadata.HandleKind.MemberReference) continue;
        var parent = md.GetMemberReference((System.Reflection.Metadata.MemberReferenceHandle)ca.Constructor).Parent;
        if (parent.Kind != System.Reflection.Metadata.HandleKind.TypeReference) continue;
        if (md.GetString(md.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)parent).Name) != "InternalsVisibleToAttribute") continue;
        var blob = md.GetBlobReader(ca.Value);
        blob.ReadUInt16();   // prolog
        Console.WriteLine(blob.ReadSerializedString());
    }
    return 0;
}

bool strip = args.Contains("--strip");
var rest = args.Where(a => a != "--strip").ToArray();
if (rest.Length < 2) { Console.Error.WriteLine("usage: xmldoc [--strip] <assembly.dll> <assembly.xml> [references.txt]"); return 2; }
string dll = Path.GetFullPath(rest[0]), xml = Path.GetFullPath(rest[1]);
var paths = new List<string>(Directory.GetFiles(Path.GetDirectoryName(dll)!, "*.dll"));
if (rest.Length > 2) paths.AddRange(File.ReadAllLines(rest[2]).Select(l => l.Trim()).Where(l => l.Length > 0 && File.Exists(l)));
paths.AddRange(Directory.GetFiles(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"));
// the desktop runtime / Windows App SDK references of a UI assembly: any framework folder next to the runtime
foreach (var fw in Directory.GetDirectories(Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", ".."))))
    foreach (var ver in Directory.GetDirectories(fw)) paths.AddRange(Directory.GetFiles(ver, "*.dll"));
using var mlc = new MetadataLoadContext(new PathAssemblyResolver(paths.GroupBy(Path.GetFileName).Select(g => g.First())));
var asm = mlc.LoadFromAssemblyPath(dll);

Type? FindType(string docName)
{
    // nested types are separated by '.' in doc IDs: try each split from the right as '+'
    var parts = docName.Split('.');
    for (int ns = parts.Length - 1; ns >= 0; ns--)
    {
        string name = string.Join(".", parts.Take(ns)) + (ns > 0 ? "." : "") + string.Join("+", parts.Skip(ns));
        var t = asm.GetType(name.Replace('{', '<'), false);
        if (t != null) return t;
        // generic arity `1 is part of the metadata name
        t = asm.GetType(name, false);
        if (t != null) return t;
    }
    return null;
}

static bool Visible(Type t) => t.IsPublic || (t.IsNestedPublic || t.IsNestedFamily || t.IsNestedFamORAssem) && Visible(t.DeclaringType!);
static bool Api(MethodBase m) => m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly;
static bool ApiField(FieldInfo f) => f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly;
const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

int ParamCount(string id)
{
    int open = id.IndexOf('(');
    if (open < 0) return 0;
    string inner = id[(open + 1)..id.LastIndexOf(')')];
    if (inner.Length == 0) return 0;
    int depth = 0, n = 1;
    foreach (char c in inner)
    {
        if (c is '{' or '[' or '(') depth++;
        else if (c is '}' or ']' or ')') depth--;
        else if (c == ',' && depth == 0) n++;
    }
    return n;
}

var bad = new List<string>();
var doc = XDocument.Load(xml, LoadOptions.PreserveWhitespace);
foreach (var member in doc.Descendants("member").ToList())
{
    string id = (string?)member.Attribute("name") ?? "";
    if (id.Length < 3) continue;
    char kind = id[0];
    string body = id[2..];
    bool ok;
    try
    {
    if (kind == 'T')
    {
        var t = FindType(body);
        ok = t != null && Visible(t);
    }
    else
    {
        string noParams = body.Contains('(') ? body[..body.IndexOf('(')] : body;
        int dot = noParams.LastIndexOf('.');
        // explicit interface implementations (Ns#IFace#Member) and operators keep their own names
        var t = dot > 0 ? FindType(noParams[..dot]) : null;
        string name = noParams[(dot + 1)..].Replace('#', '.');
        if (name.Contains("``")) name = name[..name.IndexOf("``")];
        if (t == null || !Visible(t)) ok = false;
        else ok = kind switch
        {
            'M' when name == "#ctor" || name == ".ctor" => t.GetConstructors(All).Any(c => Api(c) && c.GetParameters().Length == ParamCount(id)),
            'M' => t.GetMethods(All).Any(m => m.Name == name && Api(m) && m.GetParameters().Length == ParamCount(id)),
            'P' => t.GetProperties(All).Any(p => p.Name == name && (p.GetMethod is { } g && Api(g) || p.SetMethod is { } s && Api(s))),
            'F' => t.GetFields(All).Any(f => f.Name == name && ApiField(f)),
            'E' => t.GetEvents(All).Any(e => e.Name == name && e.AddMethod is { } a && Api(a)),
            _ => true,
        };
    }
    }
    catch (Exception ex) when (ex is FileNotFoundException or TypeLoadException or BadImageFormatException)
    {
        ok = false;   // a signature that can't be read is not kept: the file may only lose a public entry, never leak one
    }
    if (!ok)
    {
        bad.Add(id);
        if (strip)
        {
            // the member and the line break before it
            if (member.PreviousNode is XText ws && string.IsNullOrWhiteSpace(ws.Value)) ws.Remove();
            member.Remove();
        }
    }
}
if (strip)
{
    if (bad.Count > 0) doc.Save(xml, SaveOptions.DisableFormatting);
    Console.WriteLine($"xmldoc: {Path.GetFileName(xml)} kept to the public API ({bad.Count} internal entr{(bad.Count == 1 ? "y" : "ies")} removed)");
    return 0;
}
foreach (var b in bad) Console.WriteLine(b);
Console.Error.WriteLine($"{bad.Count} non-public member(s) documented in {Path.GetFileName(xml)}");
return bad.Count == 0 ? 0 : 1;
