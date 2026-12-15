using System.Reflection;
using System.Text;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Utility;
using Robust.Shared.Prototypes;

if (args.Length < 1) { Console.Error.WriteLine("Usage: PrototypeBaker <out.baked>"); return 1; }
var outPath = Path.GetFullPath(args[0]);
var repo = Path.GetFullPath(args.Length > 1 ? args[1] : ".." + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "..");
var enginePrototypesRoot = Path.Combine(repo, "RobustToolbox", "Resources", "EnginePrototypes");
var contentPrototypesRoot = Path.Combine(repo, "Resources", "Prototypes");

// Match the in-browser boot exactly: parse with internStrings:true (internal engine overload).
var parseInternal = typeof(DataNodeParser).GetMethod("ParseYamlStream", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
    null, new[] { typeof(TextReader), typeof(bool) }, null)!;
if (parseInternal == null) { Console.Error.WriteLine("cannot find internal ParseYamlStream"); return 2; }

var registry = new Dictionary<ResPath, List<DataNodeDocument>>();
void AddDir(string root, string mountPrefix)
{
    if (!Directory.Exists(root)) { Console.WriteLine("note: missing " + root); return; }
    foreach (var f in Directory.EnumerateFiles(root, "*.yml", SearchOption.AllDirectories))
    {
        if (Path.GetFileName(f).StartsWith(".")) continue;
        var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
        var key = new ResPath(mountPrefix + "/" + rel);
        List<DataNodeDocument> docs;
        using (var sr = new StreamReader(f))
            docs = ((IEnumerable<DataNodeDocument>)parseInternal.Invoke(null, new object[] { sr, true })!).ToList();
        registry[key] = docs;
    }
}
AddDir(enginePrototypesRoot, "/EnginePrototypes");
AddDir(contentPrototypesRoot, "/Prototypes");

var writeAll = typeof(PrototypeBaking).GetMethod("WriteAll", BindingFlags.Static | BindingFlags.NonPublic)!;
Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
using (var outStream = File.Create(outPath))
    using (var w = new BinaryWriter(outStream, Encoding.UTF8, leaveOpen: true))
        writeAll.Invoke(null, new object[] { w, registry });

Console.WriteLine($"[baketool] wrote {outPath}: {registry.Count} prototype files ({new FileInfo(outPath).Length / 1e6:F2} MB)");
return 0;
