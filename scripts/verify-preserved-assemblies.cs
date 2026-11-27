// Fails unless every managed assembly in the browser build's manifest was published byte for byte, and none has a
// runtime-async method: Mono, which runs the browser, cannot execute one (Directory.Build.targets).
// Run: dotnet run --file scripts/verify-preserved-assemblies.cs -- <manifest> (lines "original|published")
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

if (args.Length < 1) { Console.Error.WriteLine("usage: dotnet run --file scripts/verify-preserved-assemblies.cs -- <manifest>"); return 2; }
var entries = File.ReadAllText(args[0]).Trim().Split(["\r\n", "\n"], StringSplitOptions.None).Where(line => line.Length > 0).ToArray();
if (entries.Length == 0) return Fail("The browser copy-only publication must preserve managed assemblies.");
foreach (var entry in entries)
{
    var parts = entry.Split('|');
    if (parts[0].Length == 0 || parts.Length < 2 || parts[1].Length == 0) return Fail("The preserved-assembly manifest must name both files.");
    if (!SHA256.HashData(File.ReadAllBytes(parts[1])).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(parts[0])))) return Fail("Browser publication changed managed IL: " + parts[0]);
    using var image = new PEReader(File.OpenRead(parts[1]));
    var metadata = image.GetMetadataReader();
    if (metadata.MethodDefinitions.Any(method => (metadata.GetMethodDefinition(method).ImplAttributes & MethodImplAttributes.Async) != 0))
        return Fail("Mono cannot execute the runtime-async methods of " + parts[0]);
}
Console.WriteLine("Verified " + entries.Length + " browser managed assemblies: preserved byte for byte, with no runtime-async method.");
return 0;

static int Fail(string message) { Console.Error.WriteLine(message); return 1; }
