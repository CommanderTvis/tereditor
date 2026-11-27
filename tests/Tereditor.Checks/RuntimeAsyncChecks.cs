using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Tereditor.Checks;

/// <summary>
/// Every assembly this build produced compiled its Task and ValueTask methods as runtime async (Directory.Build.targets):
/// each such method carries the runtime's flag and none runs on a compiler state machine. It reads the built output, since
/// the XAML compiler rewrites the UI assemblies after C# compiled them. Browser WASM, which cannot run such methods, is
/// held to the opposite by scripts/verify-preserved-assemblies.cs.
/// </summary>
internal static class RuntimeAsyncChecks
{
    internal static void Run()
    {
        var assemblies = Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) is var name && (name.StartsWith("Tereditor.", StringComparison.Ordinal) || name.StartsWith("Ghostty.", StringComparison.Ordinal))
                // A compiler component: netstandard2.0, which has no runtime async.
                && name != "Tereditor.Plugins.Isolation.Generator.dll")
            .Order(StringComparer.Ordinal).ToArray();
        var total = 0;
        var offenders = new List<string>();
        foreach (var file in assemblies)
        {
            var (flagged, machines) = Read(file);
            total += flagged;
            offenders.AddRange(machines.Select(method => Path.GetRelativePath(AppContext.BaseDirectory, file) + ": " + method));
        }
        Require(offenders.Count == 0, $"{offenders.Count} Task methods compiled to state machines instead of runtime async:\n" + string.Join('\n', offenders.Take(30)));
        foreach (var name in new[] { "Tereditor.Host.Core.dll", "Tereditor.UI.dll", "Tereditor.PluginRunner.dll", "Tereditor.Checks.dll" })
            Require(assemblies.Any(file => Path.GetFileName(file) == name && Read(file).Flagged > 0), name + " is missing or has no runtime-async method.");
        // The runtime that runs the checks must take them: a flagged method runs. On the pool, since the gate's UI checks
        // leave a dispatcher context on this thread, which a blocked thread never pumps.
        Require((Task.Run(Probe).GetAwaiter().GetResult() & MethodImplAttributes.Async) != 0, "The running method is not runtime async.");
        Console.WriteLine($"PASS runtime async: {total} methods in {assemblies.Length} assemblies, no Task state machine");
    }

    private static async Task<MethodImplAttributes> Probe()
    {
        await Task.Yield();
        return typeof(RuntimeAsyncChecks).GetMethod(nameof(Probe), BindingFlags.Static | BindingFlags.NonPublic)!.MethodImplementationFlags;
    }

    /// <summary>The number of runtime-async methods of an assembly, and its Task or ValueTask methods that have a state machine.</summary>
    private static (int Flagged, List<string> Machines) Read(string file)
    {
        using var stream = File.OpenRead(file);
        using var image = new PEReader(stream);
        var metadata = image.GetMetadataReader();
        var flagged = 0;
        var machines = new List<string>();
        foreach (var handle in metadata.MethodDefinitions)
        {
            var method = metadata.GetMethodDefinition(handle);
            if ((method.ImplAttributes & MethodImplAttributes.Async) != 0) { flagged++; continue; }
            // async void and async iterators stay state machines by design; only task-returning methods can be runtime async.
            if (!method.GetCustomAttributes().Any(attribute => AttributeName(metadata, attribute) == "AsyncStateMachineAttribute")) continue;
            var returns = method.DecodeSignature(new TypeNames(), null).ReturnType;
            if (returns is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask" || returns.StartsWith("System.Threading.Tasks.Task`1<", StringComparison.Ordinal)
                || returns.StartsWith("System.Threading.Tasks.ValueTask`1<", StringComparison.Ordinal))
                machines.Add(metadata.GetString(metadata.GetTypeDefinition(method.GetDeclaringType()).Name) + "." + metadata.GetString(method.Name));
        }
        return (flagged, machines);
    }

    private static string AttributeName(MetadataReader metadata, CustomAttributeHandle handle)
    {
        var constructor = metadata.GetCustomAttribute(handle).Constructor;
        if (constructor.Kind != HandleKind.MemberReference) return "";
        var type = metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent;
        return type.Kind == HandleKind.TypeReference ? metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)type).Name) : "";
    }

    private sealed class TypeNames : ISignatureTypeProvider<string, object?>
    {
        private static string Name(MetadataReader reader, StringHandle space, StringHandle name) => reader.GetString(space) + "." + reader.GetString(name);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            reader.GetTypeReference(handle) is var type ? Name(reader, type.Namespace, type.Name) : "";
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            reader.GetTypeDefinition(handle) is var type ? Name(reader, type.Namespace, type.Name) : "";
        public string GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind) => "";
        public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) => genericType + "<" + string.Join(",", typeArguments) + ">";
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[]";
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => elementType;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetGenericMethodParameter(object? context, int index) => "!!" + index;
        public string GetGenericTypeParameter(object? context, int index) => "!" + index;
        public string GetFunctionPointerType(MethodSignature<string> signature) => "method";
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}