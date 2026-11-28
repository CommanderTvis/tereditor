using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Tereditor.Checks;

/// <summary>
/// Every assembly this build produced follows the runtime async switch (Directory.Build.targets). Off, no method carries
/// the runtime's flag. On, each Task and ValueTask method carries it and none runs on a compiler state machine. The check
/// reads the built output, since the XAML compiler rewrites the UI assemblies after C# compiled them. Browser WASM, which
/// cannot run such methods, is held to none by scripts/verify-preserved-assemblies.cs.
/// </summary>
internal static class RuntimeAsyncChecks
{
    internal static void Run()
    {
        // The switch this build compiled with, written into this assembly by its project.
        var on = typeof(RuntimeAsyncChecks).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "TereditorRuntimeAsync").Value == "true";
        // A build for one runtime (-r) or a publish leaves another whole output below this one, which this build did not make.
        var others = Directory.EnumerateDirectories(AppContext.BaseDirectory)
            .Where(folder => File.Exists(Path.Combine(folder, "Tereditor.Checks.dll")))
            .Select(folder => folder + Path.DirectorySeparatorChar).ToArray();
        var assemblies = Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll", SearchOption.AllDirectories)
            .Where(file => !others.Any(other => file.StartsWith(other, StringComparison.Ordinal)))
            .Where(file => Path.GetFileName(file) is var name && (name.StartsWith("tereditor", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Ghostty.", StringComparison.Ordinal))
                // A compiler component: netstandard2.0, which has no runtime async.
                && name != "Tereditor.Plugins.Isolation.Generator.dll")
            .Order(StringComparer.Ordinal).ToArray();
        var flagged = new List<string>();
        var machines = new List<string>();
        foreach (var file in assemblies)
        {
            var found = Read(file);
            var from = Path.GetRelativePath(AppContext.BaseDirectory, file) + ": ";
            flagged.AddRange(found.Flagged.Select(method => from + method));
            machines.AddRange(found.Machines.Select(method => from + method));
        }
        var wrong = on ? machines : flagged;
        Require(wrong.Count == 0, wrong.Count + (on ? " Task methods compiled to state machines instead of runtime async:\n" : " methods compiled as runtime async while it is off:\n") + string.Join('\n', wrong.Take(30)));
        foreach (var name in new[] { "Tereditor.Host.Core.dll", "Tereditor.UI.dll", "Tereditor.PluginRunner.dll", "tereditor-headless.dll", "Tereditor.Checks.dll" })
            Require(assemblies.Any(file => Path.GetFileName(file) == name && Read(file) is var found && (on ? found.Flagged : found.Machines).Count > 0),
                name + " is missing or has no " + (on ? "runtime-async method." : "async state machine."));
        // The runtime that runs the checks agrees. On the pool, since the gate's UI checks leave a dispatcher context on
        // this thread, which a blocked thread never pumps.
        Require((Task.Run(Probe).GetAwaiter().GetResult() & MethodImplAttributes.Async) != 0 == on, "The running method does not follow the runtime async switch.");
        Console.WriteLine(on ? $"PASS runtime async is on: {flagged.Count} methods in {assemblies.Length} assemblies, no Task state machine"
            : $"PASS runtime async is off: no flagged method in {assemblies.Length} assemblies, {machines.Count} Task state machines");
    }

    private static async Task<MethodImplAttributes> Probe()
    {
        await Task.Yield();
        return typeof(RuntimeAsyncChecks).GetMethod(nameof(Probe), BindingFlags.Static | BindingFlags.NonPublic)!.MethodImplementationFlags;
    }

    /// <summary>An assembly's runtime-async methods, and its Task or ValueTask methods that have a state machine.</summary>
    private static (List<string> Flagged, List<string> Machines) Read(string file)
    {
        using var stream = File.OpenRead(file);
        using var image = new PEReader(stream);
        var metadata = image.GetMetadataReader();
        var flagged = new List<string>();
        var machines = new List<string>();
        foreach (var handle in metadata.MethodDefinitions)
        {
            var method = metadata.GetMethodDefinition(handle);
            if ((method.ImplAttributes & MethodImplAttributes.Async) != 0) { flagged.Add(Name(method)); continue; }
            // async void and async iterators stay state machines by design; only task-returning methods can be runtime async.
            if (!method.GetCustomAttributes().Any(attribute => AttributeName(metadata, attribute) == "AsyncStateMachineAttribute")) continue;
            var returns = method.DecodeSignature(new TypeNames(), null).ReturnType;
            if (returns is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask" || returns.StartsWith("System.Threading.Tasks.Task`1<", StringComparison.Ordinal)
                || returns.StartsWith("System.Threading.Tasks.ValueTask`1<", StringComparison.Ordinal))
                machines.Add(Name(method));
        }
        return (flagged, machines);

        string Name(MethodDefinition method) => metadata.GetString(metadata.GetTypeDefinition(method.GetDeclaringType()).Name) + "." + metadata.GetString(method.Name);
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