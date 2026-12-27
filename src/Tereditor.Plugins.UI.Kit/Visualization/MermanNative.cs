using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Tereditor.Plugins.UI.Kit.Visualization;

/// <summary>
/// Merman's native C ABI 3 (include/merman.h of the SDK): one exported function hands out a table of function pointers.
/// An engine runs one operation at a time and answers "busy" otherwise, so concurrent renders each take an idle engine
/// from a pool. Every record carries its own size, and every result is freed through the table. The kit only binds the library by name: the
/// app's project puts it beside the program.
/// </summary>
internal static unsafe class MermanNative
{
    internal const int OperationSvg = 1;
    internal const int OperationExportThemePreset = 16;
    private const uint AbiVersion = 3;
    // MERMAN_NATIVE_ABI_MINIMUM_PREFIX_LAYOUT_DIGEST: the layout of the table prefix this code reads.
    private const string LayoutDigest = "sha256:623c099f91282a88bf4d4e9cc7cdf728fc39c3b71a3ae7392007dd74f2b6ab41";

    private static readonly Lazy<Api?> Table = new(Discover);
    private static readonly ConcurrentBag<ulong> Idle = [];

    /// <summary>The library's version, such as 0.11.0, or null when no compatible library loads.</summary>
    internal static string? Version => Table.Value is { } api ? Text(api.PackageVersion) : null;

    /// <summary>Runs one operation; null when no compatible library loads. A nonzero code comes with Merman's error JSON.</summary>
    internal static (int Code, string Text)? Execute(int operation, string input, string options)
    {
        if (Table.Value is not { } api) return null;
        if (!Idle.TryTake(out var engine) && (engine = NewEngine(api)) == 0) return (9, """{"message":"The diagram renderer could not start."}""");
        var inputBytes = Encoding.UTF8.GetBytes(input);
        var optionBytes = Encoding.UTF8.GetBytes(options);
        var result = new Result { StructSize = (uint)sizeof(Result) };
        try
        {
            fixed (byte* inputData = inputBytes)
            fixed (byte* optionData = optionBytes)
            {
                var request = new OperationRequest
                {
                    StructSize = (uint)sizeof(OperationRequest),
                    Operation = operation,
                    Source = Slice(inputData, inputBytes.Length),
                    Uri = Slice(null, 0),
                    Options = Slice(optionData, optionBytes.Length)
                };
                var status = api.ExecuteCollect(engine, &request, &result);
                if (status == 0 && result.Status == 0) return (0, Text(result.Data));
                var error = result.Error.Length > 0 ? Text(result.Error) : $$"""{"message":"The diagram renderer failed with status {{status}}."}""";
                return (status != 0 ? status : result.Status, error);
            }
        }
        finally
        {
            api.ResultFree(&result);
            Idle.Add(engine);
        }
    }

    private static Api? Discover()
    {
        var digest = Encoding.ASCII.GetBytes(LayoutDigest);
        var api = new Api { StructSize = (uint)sizeof(Api) };
        try
        {
            fixed (byte* digestData = digest)
            {
                var request = new ApiRequest { StructSize = (uint)sizeof(ApiRequest), ExpectedAbiVersion = AbiVersion, ExpectedLayoutDigest = Slice(digestData, digest.Length) };
                if (GetNativeApi(&request, &api) != 0) return null;
            }
        }
        // No library for this platform, or one without the version 3 entry point.
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return null; }
        // MERMAN_NATIVE_API_MINIMUM_PREFIX_SIZE: the table must reach past engine_new_with_services.
        var prefix = (uint)((byte*)&api.EngineNewWithServices - (byte*)&api) + (uint)sizeof(nint);
        var complete = api.StructSize >= prefix;
        return api.AbiVersion == AbiVersion && complete && api.EngineNew != null && api.ExecuteCollect != null && api.ResultFree != null ? api : null;
    }

    private static ulong NewEngine(Api api)
    {
        var options = "{\"version\":3}"u8.ToArray();
        ulong engine = 0;
        var result = new Result { StructSize = (uint)sizeof(Result) };
        fixed (byte* optionData = options)
        {
            var config = new EngineConfig { StructSize = (uint)sizeof(EngineConfig), Options = Slice(optionData, options.Length) };
            var status = api.EngineNew(&config, &engine, &result);
            api.ResultFree(&result);
            return status == 0 ? engine : 0;
        }
    }

    private static NativeSlice Slice(byte* data, int length) => new() { StructSize = (uint)sizeof(NativeSlice), Data = length == 0 ? null : data, Length = (nuint)length };

    private static string Text(NativeSlice slice) => slice.Length == 0 ? "" : Encoding.UTF8.GetString(slice.Data, checked((int)slice.Length));

    [DllImport("TereditorMermaid", EntryPoint = "merman_get_native_api")]
    private static extern int GetNativeApi(ApiRequest* request, Api* api);

    // The records of merman.h. A slice and a buffer share one layout: a size, a pointer and a length.
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSlice
    {
        public uint StructSize;
        public byte* Data;
        public nuint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EngineConfig
    {
        public uint StructSize;
        public NativeSlice Options;
        public nint TextMeasure;
        public nint TextMeasureUserData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OperationRequest
    {
        public uint StructSize;
        public int Operation;
        public NativeSlice Source;
        public NativeSlice Uri;
        public NativeSlice Options;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Result
    {
        public uint StructSize;
        public ulong AllocationToken;
        public int Status;
        public int Operation;
        public NativeSlice MediaType;
        public NativeSlice Data;
        public NativeSlice Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ApiRequest
    {
        public uint StructSize;
        public uint ExpectedAbiVersion;
        public NativeSlice ExpectedLayoutDigest;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Api
    {
        public uint StructSize;
        public uint AbiVersion;
        public NativeSlice LayoutDigest;
        public NativeSlice DescriptorDigest;
        public NativeSlice CatalogDigest;
        public NativeSlice PackageVersion;
        public nint RuntimeCatalog;
        public delegate* unmanaged<EngineConfig*, ulong*, Result*, int> EngineNew;
        public nint EngineTryClose;
        public delegate* unmanaged<ulong, OperationRequest*, Result*, int> ExecuteCollect;
        public delegate* unmanaged<Result*, void> ResultFree;
        public nint MetadataCollect;
        public nint EngineNewWithServices;
        public nint OperationControlNew;
        public nint OperationControlCancel;
        public nint OperationControlRelease;
        public nint ExecuteCollectControlled;
        public nint EngineNewWithFonts;
    }
}