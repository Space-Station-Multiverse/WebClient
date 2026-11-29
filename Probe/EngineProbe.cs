using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Robust.Shared.IoC;
using Robust.Shared.Maths;

namespace SSMV.WebClient.Probe;

/// <summary>
/// Phase 1 spike: exercise real RobustToolbox engine code paths inside the browser WASM
/// runtime to prove the engine assemblies execute correctly here.
///
/// The critical thing being validated is the WASM-riskiest part of the engine: dynamic code
/// generation (Reflection.Emit / DynamicMethod) used by the IoC injectors and the serializer,
/// which on Mono WASM runs through the interpreter.
/// </summary>
public static class EngineProbe
{
    public static IReadOnlyList<(string Name, string Result)> RunAll()
    {
        var results = new List<(string, string)>
        {
            ("Maths", ProbeMaths()),
            ("Reflection.Emit (DynamicType)", ProbeEmitType()),
            ("Reflection.Emit (DynamicMethod delegate)", ProbeEmitDelegate()),
            ("IoC register+resolve", ProbeIoCResolve()),
        ("IoC InjectDependencies (emitted injector)", ProbeIoCInject()),
        ("Pidgin SkipUntil (direct)", ProbePidginSkipUntil()),
    };
    return results;
}

    private static string ProbePidginSkipUntil()
    {
        try
        {
            // Mirror exactly what Content.Client.Guidebook.DocumentParsingManager does: an instance
            // generic method (Parser<T,T2>.SkipUntil<T3>) on a constructed generic type.
            var whitespace = Pidgin.Parser<char>.Any.SkipMany().IgnoreResult();
            var parser = whitespace.SkipUntil(Pidgin.Parser<char>.Any);
            return $"SkipUntil constructed ok ({parser})";
        }
        catch (Exception e)
        {
            return $"FAILED: {e.GetType().Name}: {e.Message}";
        }
    }

    private static string ProbeMaths()
    {
        var sb = new StringBuilder();
        sb.Append($"Angle.FromDegrees(90)={Angle.FromDegrees(90)}; ");
        sb.Append($"Lerp(0,10,0.5)={MathHelper.Lerp(0f, 10f, 0.5f)}; ");
        sb.Append($"Clamp(5,0,3)={MathHelper.Clamp(5, 0, 3)}; ");
        sb.Append($"MulAdd={Vector2Helpers.MulAdd(new Vector2(1, 1), 2f, new Vector2(3, 3))}");
        return sb.ToString();
    }

    // Emits a whole dynamic type at runtime: assembly + module + type + method + ctor,
    // instantiates it and invokes the method. This is the most demanding Reflection.Emit path.
    private static string ProbeEmitType()
    {
        var assemblyName = new AssemblyName("DynamicProbeAssembly");
        var assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.Run);
        var module = assemblyBuilder.DefineDynamicModule("DynamicProbeModule");
        var typeBuilder = module.DefineType(
            "DynamicProbeType",
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit);
        typeBuilder.DefineDefaultConstructor(MethodAttributes.Public);

        var compute = typeBuilder.DefineMethod("Compute", MethodAttributes.Public, typeof(int), Type.EmptyTypes);
        var il = compute.GetILGenerator();
        il.Emit(OpCodes.Ldc_I4, 40);
        il.Emit(OpCodes.Ldc_I4, 2);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ret);

        var type = typeBuilder.CreateType();
        var instance = Activator.CreateInstance(type)!;
        var result = (int)type.GetMethod("Compute")!.Invoke(instance, null)!;
        return $"40+2={result} (type={type.FullName}, assembly={assemblyBuilder.GetName().Name})";
    }

    // Emits a DynamicMethod and turns it into a delegate — exactly what the engine's IoC
    // injector cache does (DependencyCollection.CacheInjector).
    private static string ProbeEmitDelegate()
    {
        var dm = new DynamicMethod("ProbeIncrement", typeof(int), new[] { typeof(int) }, typeof(EngineProbe), true);
        var gen = dm.GetILGenerator();
        gen.Emit(OpCodes.Ldarg_0);
        gen.Emit(OpCodes.Ldc_I4, 1);
        gen.Emit(OpCodes.Add);
        gen.Emit(OpCodes.Ret);
        var fn = (Func<int, int>)dm.CreateDelegate(typeof(Func<int, int>));
        return $"41+1={fn(41)}";
    }

    private static string ProbeIoCResolve()
    {
        IoCManager.InitThread();
        IoCManager.Register<IProbeService, ProbeService>();
        IoCManager.BuildGraph();
        var svc = IoCManager.Resolve<IProbeService>();
        return $"resolved={svc.GetType().Name}, says={svc.Greet()}";
    }

    // Hits the emitted injector path: DependencyCollection.CacheInjector builds a DynamicMethod
    // that writes services into [Dependency]-attributed fields.
    private static string ProbeIoCInject()
    {
        var target = IoCManager.InjectDependencies(new ProbeTarget());
        var got = target.InjectedService != null ? target.InjectedService.Greet() : "null";
        return $"injected field says={got}";
    }

    public interface IProbeService
    {
        string Greet();
    }

    internal sealed class ProbeService : IProbeService
    {
        public string Greet() => "hello-from-wasm";
    }

    internal sealed class ProbeTarget
    {
        [Dependency] private IProbeService? _service;
        public IProbeService? InjectedService => _service;
    }
}
