import { dotnet } from './_framework/dotnet.js';
// .NET 11.0.0 creates no worker once its pool is spent (dotnet/runtime#133984): the runtime's timer thread then never
// starts, and no timer or Task.Delay ever fires. The default pool is 7; this one holds every thread the app starts.
dotnet.withConfig({ pthreadPoolInitialSize: 32 });
const runtime = await dotnet.create();
globalThis.tereditorRuntime = runtime;
await runtime.runMain(runtime.getConfig().mainAssemblyName, []);
const exports = await runtime.getAssemblyExports(runtime.getConfig().mainAssemblyName);
const { registerEvents } = await import('./tereditor.js');
registerEvents(exports.Tereditor.UI.Browser.BrowserInterop.Event);
