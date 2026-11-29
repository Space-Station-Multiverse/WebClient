using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using SSMV.WebClient;

// Web-only: ONE wasm worker (WasmMaxThreads=1) avoids mono-wasm's intermittent TimerQueue
// Lock race. All render/font JS interop is synchronous (IJSInProcessRuntime), so pool tasks are
// rare; still allow a couple of pool threads for any Task.Run usage without starving.
System.Threading.ThreadPool.SetMinThreads(1, 1);
System.Threading.ThreadPool.SetMaxThreads(1, 1);
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    // Best effort: log it (mono-wasm may still abort, but this confirms the source in console).
    System.Console.WriteLine("[web-unhandled] " + e.ExceptionObject);
};

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });

await builder.Build().RunAsync();
