using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Mono.Cecil;

static class Pruner2 {
    // Paths are resolved relative to this tool's location (Tools/PruneTerraFX),
// so the tool works from any checkout.
// AppContext.BaseDirectory = <repo>/WebClient/Tools/PruneTerraFX/bin/{Debug,Release}/net10.0/
// 6 levels up = repo root. Resolve relative to source dir instead (safer):
// BaseDirectory = <repo>/WebClient/Tools/PruneTerraFX/bin/{Debug,Release}/net10.0/.
// Up 3 -> the tool's source dir; up 3 more -> repo root.
static string ToolDir => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../.."));
static string RepoRoot => Path.GetFullPath(Path.Combine(ToolDir, "../../.."));
static string EngineDir => Path.Combine(RepoRoot, "RobustToolbox", "bin", "Client");
static string OutDir => Path.Combine(RepoRoot, "WebClient", "nativelib", "stub");
    static void WriteLine(string s){ Console.WriteLine(s); Console.Out.Flush(); }
    static void Main() {
        Directory.CreateDirectory(OutDir);
        var resolver = new DefaultAssemblyResolver(); resolver.AddSearchDirectory(EngineDir);
        var rp = new ReaderParameters { AssemblyResolver = resolver };
        var engineAsms = Directory.GetFiles(EngineDir, "*.dll")
            .Where(f => !f.Contains("TerraFX"))
            .Select(f => { try { return AssemblyDefinition.ReadAssembly(f, rp); } catch { return null; } })
            .Where(a => a != null).ToList();

        foreach (var tgt in new[]{"TerraFX.Interop.Windows.dll","TerraFX.Interop.Xlib.dll"}) {
            var path = Path.Combine(EngineDir, tgt);
            if (!File.Exists(path)) continue;
            WriteLine("### " + tgt);
            var outPath = Path.Combine(OutDir, tgt);
            var asm = AssemblyDefinition.ReadAssembly(path, rp);
            var byNameFull = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
            foreach (var top in asm.MainModule.Types.ToList()) foreach (var d in SubTree(top)) byNameFull[d.FullName] = d;

            var keep = new HashSet<string>(StringComparer.Ordinal);
            var work = new Queue<TypeDefinition>();
            void KeepDef(TypeDefinition def) {
                if (def==null) return;
                if (keep.Add(def.FullName)) { work.Enqueue(def); for (var d=def.DeclaringType; d!=null; d=d.DeclaringType) keep.Add(d.FullName); }
            }
            void DoTypeRef(TypeReference tr) {
                if (tr==null) return;
                foreach (var e in ExpandAll(tr)) { if (e is GenericParameter) continue; string ffn = e.FullName; if (e.Scope!=null && e.Scope.Name.StartsWith("TerraFX", StringComparison.Ordinal) && byNameFull.TryGetValue(ffn, out var def)) KeepDef(def); }
            }
            void ScanAttr(ICustomAttributeProvider cap) { try { foreach (var ca in cap.CustomAttributes) { DoTypeRef(ca.AttributeType); foreach (var a in ca.ConstructorArguments) DoTypeRef(a.Type); foreach (var p in ca.Properties) DoTypeRef(p.Argument.Type); foreach (var f in ca.Fields) DoTypeRef(f.Argument.Type); } } catch { } }
            void ScanSig(IMethodSignature ms) {
                DoTypeRef(ms.ReturnType);
                foreach (var p in ms.Parameters) DoTypeRef(p.ParameterType);
            }
            void ScanType(TypeDefinition ty) {
                foreach (var m in ty.Methods) {
                    ScanSig(m); ScanAttr(m);
                    if (m.HasBody) foreach (var i in m.Body.Instructions) {
                        if (i.Operand is MethodReference mr) { DoTypeRef(mr.DeclaringType); if (mr is GenericInstanceMethod gim) foreach (var ga in gim.GenericArguments) DoTypeRef(ga); foreach(var p in mr.Parameters) DoTypeRef(p.ParameterType); }
                        else if (i.Operand is FieldReference fr) { DoTypeRef(fr.DeclaringType); DoTypeRef(fr.FieldType); }
                        else if (i.Operand is TypeReference tr) DoTypeRef(tr);
                    }
                    foreach (var gp in m.GenericParameters) foreach (var c in gp.Constraints) DoTypeRef(c.ConstraintType);
                }
                foreach (var f in ty.Fields) { DoTypeRef(f.FieldType); ScanAttr(f); }
                foreach (var gp in ty.GenericParameters) foreach (var c in gp.Constraints) DoTypeRef(c.ConstraintType);
                ScanAttr(ty);
            }

            foreach (var ea in engineAsms) foreach (var top in ea.MainModule.Types.ToList()) foreach (var ty in SubTree(top)) ScanType(ty);
            int scanBudget = 0;
            while (work.Count>0 && scanBudget++<8_000_000) {
                var cur = work.Dequeue();
                if (cur.BaseType != null) DoTypeRef(cur.BaseType);
                foreach (var ii in cur.Interfaces) DoTypeRef(ii.InterfaceType);
                ScanType(cur);
                foreach (var n in cur.NestedTypes) KeepDef(n);
            }

            // rescue loop (fast, no re-read) — over-approximates until Cecil writer is happy
            var skippedLog = new HashSet<string>(StringComparer.Ordinal);
            for (int attempt = 0; ; attempt++) {
                try {
                    ApplyKeep(asm, keep, byNameFull);
                    asm.Write(outPath);
                    WriteLine($"  WROTE {tgt}: {new FileInfo(outPath).Length/1024.0:F1} KB (orig {new FileInfo(path).Length/1024.0:F0} KB) kept={CountKept(asm)} attempts={attempt}");
                    break;
                } catch (ArgumentException ex) {
                    var m = Regex.Match(ex.Message, @"Member '([^']+)' is declared in another module");
                    if (!m.Success) { throw; }
                    var name = m.Groups[1].Value;
                    var baseName = name.Split('`')[0].Split('/').Last().Trim();
                    if (!skippedLog.Add(baseName)) throw new Exception("rescue stuck on " + baseName);
                    var hit = byNameFull.Keys.FirstOrDefault(k => k.EndsWith("/"+baseName, StringComparison.Ordinal) || k==baseName || k=="TerraFX.Interop.Windows."+baseName || k=="TerraFX.Interop.Xlib."+baseName || k.Split('`')[0].Split('/').Last()==baseName);
                    if (hit == null) { WriteLine("   ! no def for " + name); throw; }
                    keep.Add(hit);
                    WriteLine("   rescue keep: " + hit);
                    for (var d = byNameFull[hit].DeclaringType; d!=null; d=d.DeclaringType) keep.Add(d.FullName);
                    if (attempt>300) throw new Exception("too many rescue attempts");
                }
            }
        }
    }

    static void ApplyKeep(AssemblyDefinition asm, HashSet<string> keep, Dictionary<string,TypeDefinition> byNameFull) {
        foreach (var top in asm.MainModule.Types.ToList())
            if (!SubtreeNeeded(top, keep)) asm.MainModule.Types.Remove(top);
            else PruneNested(top, keep);
        foreach (var m in asm.MainModule.Types.SelectMany(SubTree).SelectMany(t=>t.Methods)) {
            if (!m.HasBody) continue;
            try { m.Body.Instructions.Clear(); m.Body.Variables.Clear(); m.Body.ExceptionHandlers.Clear(); m.Body.GetILProcessor().Emit(Mono.Cecil.Cil.OpCodes.Ret); } catch {}
        }
    }
    static int CountKept(AssemblyDefinition asm) => asm.MainModule.Types.Sum(t=>SubTree(t).Count());
    static IEnumerable<TypeReference> ExpandAll(TypeReference tr) {
        if (tr==null) yield break;
        if (tr is RequiredModifierType rmt) { yield return rmt.ModifierType; foreach (var e in ExpandAll(rmt.ElementType)) yield return e; yield break; }
        if (tr is OptionalModifierType omt) { yield return omt.ModifierType; foreach (var e in ExpandAll(omt.ElementType)) yield return e; yield break; }
        if (tr is GenericInstanceType git) { yield return git.ElementType; foreach (var ga in git.GenericArguments) foreach (var e in ExpandAll(ga)) yield return e; yield break; }
        if (tr is ArrayType at) { foreach (var e in ExpandAll(at.ElementType)) yield return e; yield break; }
        if (tr is ByReferenceType brt) { foreach (var e in ExpandAll(brt.ElementType)) yield return e; yield break; }
        if (tr is PointerType pt) { foreach (var e in ExpandAll(pt.ElementType)) yield return e; yield break; }
        if (tr is GenericParameter) { yield return tr; yield break; }
        if (tr is FunctionPointerType fpt) {
            foreach (var e in ExpandAll(fpt.ReturnType)) yield return e;
            foreach (var rp in fpt.Parameters) foreach (var e in ExpandAll(rp.ParameterType)) yield return e;
            yield break;
        }
        yield return tr;
    }
    static IEnumerable<TypeDefinition> SubTree(TypeDefinition t) { yield return t; foreach(var n in t.NestedTypes) foreach(var nn in SubTree(n)) yield return nn; }
    static bool SubtreeNeeded(TypeDefinition t, HashSet<string> keep){
        if (keep.Contains(t.FullName)) return true;
        foreach (var n in t.NestedTypes) if (SubtreeNeeded(n,keep)) return true;
        return false;
    }
    static void PruneNested(TypeDefinition t, HashSet<string> keep){
        var rem = t.NestedTypes.Where(n=>!SubtreeNeeded(n,keep)).ToList();
        foreach (var r in rem) t.NestedTypes.Remove(r);
        foreach (var n in t.NestedTypes.ToList()) PruneNested(n,keep);
    }
}
