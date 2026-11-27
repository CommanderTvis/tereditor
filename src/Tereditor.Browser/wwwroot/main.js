import { dotnet } from './_framework/dotnet.js';
// On .NET 11.0.0 a thread that finds every worker of the pool taken never starts, the runtime's timer thread among them,
// and then no timer or Task.Delay fires (dotnet/runtime#133984; the default pool is 7). The thread pool grows to one
// thread a processor, and the runtime, Avalonia and the app start about a dozen more.
dotnet.withConfig({ pthreadPoolInitialSize: Math.max(32, navigator.hardwareConcurrency + 20) });
const runtime = await dotnet.create();
globalThis.tereditorRuntime = runtime;
await runtime.runMain(runtime.getConfig().mainAssemblyName, []);
const exports = await runtime.getAssemblyExports(runtime.getConfig().mainAssemblyName);
const { registerEvents } = await import('./tereditor.js');
registerEvents(exports.Tereditor.UI.Browser.BrowserInterop.Event);
