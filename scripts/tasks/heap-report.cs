#!/usr/bin/env dotnet
// `scripts/mise run heap-report [--pid N] [--top N] [--paths N]`: the managed heap of a running NativeAOT app by type, with type
// names, what each type keeps alive and the shortest paths from a GC root to the biggest types. `dotnet-gcdump report` prints no names
// for NativeAOT: the heap events identify a type only by the address of its MethodTable. That address minus the load address is the
// address of a `_ZTV<length><type>` symbol in the binary (or its dSYM), which the NativeAOT compiler emits for every type.
// The statics of a class share a MethodTable per field layout, so their owner is read another way: the runtime allocates them in the
// order of the binary's `__GCStaticRegion` table, whose entries point at `__GCSTATICS<type>` slots, and their addresses ascend in it.
// The app needs EventPipe and its symbols: an instrumented build (scripts/mise run instrumented-native). The dump runs one full GC in
// the app and prints type names, counts and sizes only, never a value. Needs `nm` and `objdump`; the load address comes from /proc (Linux) or
// vmmap (macOS).
#:include ../lib/Tasks.cs
#:package Microsoft.Diagnostics.NETCore.Client@0.2.750501
#:package Microsoft.Diagnostics.Tracing.TraceEvent@3.2.8
#:property ManagePackageVersionsCentrally=false
#:property NuGetLockFilePath=heap-report.packages.lock.json
#:property PublishAot=false
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;
using static Tasks;

const string Unowned = "(statics of one type)";

return Guard(() =>
{
    int? pid = null;
    var top = 30;
    var paths = 8;
    for (var index = 0; index < args.Length; index++)
    {
        int? value = index + 1 < args.Length && int.TryParse(args[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        if (args[index] == "--pid" && value is > 0) pid = value;
        else if (args[index] == "--top" && value is > 0) top = value.Value;
        else if (args[index] == "--paths" && value is not null) paths = value.Value;
        else throw new TaskFailure("Usage: scripts/mise run heap-report [--pid N] [--top N] [--paths N]");
        index++;
    }
    if (OperatingSystem.IsWindows()) throw new TaskFailure("heap-report reads symbols with nm: Linux and macOS only.");
    var target = pid ?? FindApp();
    var executable = Executable(target);
    var (names, statics) = Symbols(executable);
    var slide = LoadAddress(target, executable) - (OperatingSystem.IsMacOS() ? 0x100000000UL : 0);
    var heap = Collect(target);
    string Name(ulong type) => type >= slide && names.TryGetValue(type - slide, out var name) ? name : $"(no symbol for MethodTable 0x{type:x})";
    var owned = NameStatics(heap, statics, Name);
    Report(heap, type => owned.TryGetValue(type, out var owner) ? owner : Name(type), top, paths);
    return 0;
});

static int FindApp()
{
    // Only processes with a diagnostics socket can be dumped.
    var found = DiagnosticsClient.GetPublishedProcesses().Where(id =>
    {
        try { using var process = Process.GetProcessById(id); return process.ProcessName is "tereditor" or "Tereditor.UI"; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
    }).Distinct().ToList();
    return found.Count switch
    {
        1 => found[0],
        0 => throw new TaskFailure("No running app with a diagnostics socket. Start the instrumented build, or pass --pid."),
        _ => throw new TaskFailure($"Several apps are running (pids {string.Join(", ", found)}). Pass --pid."),
    };
}

static string Executable(int pid)
{
    if (OperatingSystem.IsLinux())
        return new FileInfo($"/proc/{pid}/exe").LinkTarget ?? throw new TaskFailure($"Cannot read the executable of process {pid}.");
    var path = Capture("ps", ["-o", "comm=", "-p", pid.ToString(CultureInfo.InvariantCulture)]).Output.Trim();
    return path.Length > 0 ? path : throw new TaskFailure($"No process {pid}.");
}

// Static address -> readable type name of every MethodTable, and the owner of each statics object in allocation order.
static (Dictionary<ulong, string> Types, List<string> Statics) Symbols(string executable)
{
    var file = executable;
    var symbols = Read(file);
    // A stripped macOS binary keeps its symbols in the dSYM beside the bundle (<output>/tereditor.dSYM).
    if (symbols.Types.Count == 0 && OperatingSystem.IsMacOS() && Path.GetDirectoryName(executable) is { } directory)
    {
        var dwarf = Path.GetFullPath(Path.Combine(directory, "..", "..", "..", "tereditor.dSYM", "Contents", "Resources", "DWARF", Path.GetFileName(executable)));
        if (File.Exists(dwarf)) symbols = Read(dwarf);
    }
    if (symbols.Types.Count == 0) throw new TaskFailure($"{executable} has no type symbols (it is stripped). Build it with: scripts/mise run instrumented-native");
    return (symbols.Types, Owners(executable, symbols.Region, symbols.RegionEnd, symbols.Slots));

    static (Dictionary<ulong, string> Types, Dictionary<ulong, string> Slots, ulong Region, ulong RegionEnd) Read(string file)
    {
        var types = new Dictionary<ulong, string>();
        var slots = new Dictionary<ulong, string>();
        var addresses = new List<ulong>();
        ulong region = 0;
        foreach (var line in Capture("nm", [file], discardError: true).Output.Split('\n'))
        {
            var parts = line.Split(' ', 3);
            if (parts.Length != 3 || !ulong.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var address)) continue;
            addresses.Add(address);
            var symbol = parts[2].TrimStart('_');
            if (symbol.StartsWith("ZTV", StringComparison.Ordinal)) types[address] = Readable(symbol[3..].TrimStart("0123456789".ToCharArray()));
            else if (symbol.StartsWith("GCStaticEEType_", StringComparison.Ordinal)) types.TryAdd(address, Unowned);
            else if (symbol.StartsWith("GCSTATICS", StringComparison.Ordinal)) slots[address] = Readable(symbol["GCSTATICS".Length..]);
            else if (symbol == "GCStaticRegion") region = address;
        }
        // The table ends where the next symbol starts.
        var end = region == 0 ? 0 : addresses.Where(address => address > region).DefaultIfEmpty(region).Min();
        return (types, slots, region, end);
    }

    // The region's entries are 32-bit offsets, each from its own address to a statics slot.
    static List<string> Owners(string executable, ulong region, ulong end, Dictionary<ulong, string> slots)
    {
        var owners = new List<string>();
        if (end <= region) return owners;
        var bytes = new List<byte>();
        var dump = Capture("objdump", ["-s", $"--start-address=0x{region:x}", $"--stop-address=0x{end:x}", executable], discardError: true).Output;
        foreach (var line in dump.Split('\n'))
        {
            // " 2920020 e01f0200 e41f0200 ...  ascii": an address, up to four groups of hex bytes, then the same as text.
            if (!line.StartsWith(' ')) continue;
            var groups = line.TrimStart().Split("  ")[0].Split(' ').Skip(1);
            foreach (var group in groups) bytes.AddRange(Convert.FromHexString(group));
        }
        for (var offset = 0; offset + 4 <= bytes.Count; offset += 4)
        {
            var relative = bytes[offset] | bytes[offset + 1] << 8 | bytes[offset + 2] << 16 | bytes[offset + 3] << 24;
            if (!slots.TryGetValue(region + (ulong)offset + (ulong)(long)relative, out var owner)) break;
            owners.Add(owner);
        }
        return owners;
    }

    // The mangled name already spells assembly, namespace and type with underscores; only the core library prefix and arrays are noise.
    static string Readable(string name)
    {
        name = name.Replace("S_P_CoreLib_", "", StringComparison.Ordinal);
        for (var previous = ""; previous != name;)
        {
            previous = name;
            name = Regex.Replace(name, "__Array<((?>[^<>]+|<(?<open>)|>(?<-open>))*(?(open)(?!)))>", "$1[]");
        }
        return name;
    }
}

// Gives every statics object a type of its own, named after the class it holds the statics of. The runtime keeps them in one
// object[] with one element per table entry, in table order, and a dump lists an array's references in element order. Only an array
// of exactly that shape counts, so a runtime that lays them out differently shows no owner instead of a wrong one.
static Dictionary<ulong, string> NameStatics(Heap heap, List<string> owners, Func<ulong, string> name)
{
    var named = new Dictionary<ulong, string>();
    var indexOf = new Dictionary<ulong, int>(heap.Nodes.Count);
    for (var index = 0; index < heap.Nodes.Count; index++) indexOf[heap.Nodes[index].Address] = index;
    var edge = 0;
    foreach (var node in heap.Nodes)
    {
        var first = edge;
        edge += node.EdgeCount;
        if (owners.Count == 0 || node.EdgeCount != owners.Count || edge > heap.Edges.Count || name(node.Type) != "Object[]") continue;
        var elements = heap.Edges.GetRange(first, node.EdgeCount);
        if (!elements.All(address => indexOf.TryGetValue(address, out var index) && name(heap.Nodes[index].Type) == Unowned)) continue;
        for (var order = 0; order < elements.Count; order++)
        {
            var index = indexOf[elements[order]];
            // No MethodTable has the top bit set.
            var type = elements[order] | 1UL << 63;
            named[type] = "statics of " + owners[order];
            heap.Nodes[index] = heap.Nodes[index] with { Type = type };
        }
        return named;
    }
    Console.WriteLine($"Statics are not named: no array of the {owners.Count:N0} statics objects the binary lists.");
    return named;
}

static ulong LoadAddress(int pid, string executable)
{
    if (OperatingSystem.IsMacOS())
    {
        var summary = Capture("vmmap", ["-summary", pid.ToString(CultureInfo.InvariantCulture)], discardError: true).Output;
        return Regex.Match(summary, @"Load Address:\s*0x([0-9a-fA-F]+)") is { Success: true } match
            ? ulong.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : throw new TaskFailure("vmmap printed no load address.");
    }
    // The mapping of file offset 0 is the image's base (the binary is position independent, so it links at 0).
    foreach (var line in File.ReadLines($"/proc/{pid}/maps"))
    {
        var parts = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 6 && parts[5] == executable && parts[2].Trim('0').Length == 0)
            return ulong.Parse(parts[0].Split('-')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }
    throw new TaskFailure($"Process {pid} does not map {executable}.");
}

// One heap dump through EventPipe: enabling these keywords makes the runtime run a full blocking GC and describe every live object.
static Heap Collect(int pid)
{
    const long GcHeapSnapshot = 0x1980001;
    var client = new DiagnosticsClient(pid);
    using var session = client.StartEventPipeSession(new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Verbose, GcHeapSnapshot), requestRundown: false, circularBufferMB: 1024);
    using var source = new EventPipeEventSource(session.EventStream);
    var heap = new Heap();
    var induced = -1;
    var complete = false;
    Task? stop = null;
    source.Clr.GCStart += data => { if (induced < 0 && data.Depth == 2 && data.Reason == GCReason.Induced) induced = data.Count; };
    source.Clr.GCStop += data =>
    {
        if (data.Count != induced) return;
        complete = true;
        stop ??= Task.Run(session.Stop);
    };
    source.Clr.GCBulkNode += data =>
    {
        if (induced < 0) return;
        for (var index = 0; index < data.Count; index++)
        {
            var node = data.Values(index);
            heap.Nodes.Add(((ulong)node.Address, (long)node.Size, (ulong)node.TypeID, (int)node.EdgeCount));
        }
    };
    source.Clr.GCBulkEdge += data => { if (induced >= 0) for (var index = 0; index < data.Count; index++) heap.Edges.Add((ulong)data.Values(index).Target); };
    source.Clr.GCBulkRootEdge += data =>
    {
        if (induced < 0) return;
        for (var index = 0; index < data.Count; index++) { var root = data.Values(index); heap.Roots.Add(((ulong)root.RootedNodeAddress, root.GCRootKind.ToString())); }
    };
    source.Clr.GCBulkRootConditionalWeakTableElementEdge += data =>
    {
        if (induced < 0) return;
        for (var index = 0; index < data.Count; index++) { var pair = data.Values(index); heap.Dependent.Add(((ulong)pair.GCKeyNodeID, (ulong)pair.GCValueNodeID)); }
    };
    using var timeout = new Timer(_ => session.Stop(), null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
    source.Process();
#pragma warning disable RS0030 // A command-line tool: nothing else runs on this thread.
    stop?.Wait();
#pragma warning restore RS0030
    if (!complete || heap.Nodes.Count == 0) throw new TaskFailure("The app sent no complete heap dump. Is it an instrumented build?");
    if (source.EventsLost > 0) Console.WriteLine($"WARNING: {source.EventsLost} events were lost; the numbers are too low.");
    return heap;
}

static void Report(Heap heap, Func<ulong, string> name, int top, int paths)
{
    // Node 0 is a virtual root above every GC root.
    var count = heap.Nodes.Count + 1;
    var indexOf = new Dictionary<ulong, int>(count);
    for (var node = 1; node < count; node++) indexOf[heap.Nodes[node - 1].Address] = node;
    var children = new List<int>[count];
    var rootKind = new Dictionary<int, string>();
    children[0] = [];
    foreach (var (address, kind) in heap.Roots)
        if (indexOf.TryGetValue(address, out var node) && rootKind.TryAdd(node, kind)) children[0].Add(node);
    var edge = 0;
    for (var node = 1; node < count; node++)
    {
        var edges = heap.Nodes[node - 1].EdgeCount;
        children[node] = new List<int>(edges);
        for (var index = 0; index < edges && edge < heap.Edges.Count; index++, edge++)
            if (indexOf.TryGetValue(heap.Edges[edge], out var child)) children[node].Add(child);
    }
    foreach (var (key, value) in heap.Dependent)
        if (indexOf.TryGetValue(key, out var from) && indexOf.TryGetValue(value, out var to)) children[from].Add(to);

    // Breadth first from the root: each node's shortest path, and the order for the dominators below.
    var parent = new int[count];
    Array.Fill(parent, -1);
    parent[0] = 0;
    var order = new List<int>(count) { 0 };
    var head = 0;
    void Walk()
    {
        for (; head < order.Count; head++)
            foreach (var child in children[order[head]])
                if (parent[child] < 0) { parent[child] = order[head]; order.Add(child); }
    }
    Walk();
    // The runtime does not report every root (objects the compiler built into the binary are one kind). What the roots do not
    // reach is still allocated, so it is counted too, under a root of its own: first the objects nothing else unreached points to.
    var unreported = count - order.Count;
    var pointedTo = new bool[count];
    for (var node = 1; node < count; node++)
        if (parent[node] < 0)
            foreach (var child in children[node]) if (child != node) pointedTo[child] = true;
    for (var pass = 0; pass < 2; pass++)
        for (var node = 1; node < count; node++)
            if (parent[node] < 0 && (pass == 1 || !pointedTo[node]))
            {
                parent[node] = 0;
                order.Add(node);
                rootKind[node] = "unreported";
                children[0].Add(node);
                Walk();
            }

    // Dominators (Cooper, Harvey, Kennedy) over a depth-first postorder: what an object alone keeps alive.
    var postorder = new int[count];
    Array.Fill(postorder, -1);
    var sorted = new List<int>(order.Count);
    var stack = new Stack<(int Node, int Next)>();
    var visited = new bool[count];
    stack.Push((0, 0));
    visited[0] = true;
    while (stack.Count > 0)
    {
        var (node, next) = stack.Pop();
        if (next == children[node].Count) { postorder[node] = sorted.Count; sorted.Add(node); continue; }
        stack.Push((node, next + 1));
        var child = children[node][next];
        if (!visited[child]) { visited[child] = true; stack.Push((child, 0)); }
    }
    var parents = new List<int>[count];
    foreach (var node in sorted)
        foreach (var child in children[node]) (parents[child] ??= []).Add(node);
    var dominator = new int[count];
    Array.Fill(dominator, -1);
    dominator[0] = 0;
    for (var changed = true; changed;)
    {
        changed = false;
        for (var position = sorted.Count - 2; position >= 0; position--)
        {
            var node = sorted[position];
            var best = -1;
            foreach (var from in parents[node])
            {
                if (dominator[from] < 0) continue;
                if (best < 0) { best = from; continue; }
                var other = from;
                while (best != other)
                {
                    while (postorder[best] < postorder[other]) best = dominator[best];
                    while (postorder[other] < postorder[best]) other = dominator[other];
                }
            }
            if (dominator[node] != best) { dominator[node] = best; changed = true; }
        }
    }
    var retained = new long[count];
    for (var node = 1; node < count; node++) retained[node] = heap.Nodes[node - 1].Size;
    foreach (var node in sorted) if (node != 0) retained[dominator[node]] += retained[node];

    // A type's retained bytes count an instance only when no dominator of it has the same type, so a linked list is not counted twice.
    var dominated = new List<int>[count];
    foreach (var node in sorted) if (node != 0) (dominated[dominator[node]] ??= []).Add(node);
    var types = new Dictionary<ulong, TypeTotal>();
    var above = new Dictionary<ulong, int>();
    stack.Push((0, 0));
    while (stack.Count > 0)
    {
        var (node, next) = stack.Pop();
        var type = node == 0 ? 0 : heap.Nodes[node - 1].Type;
        if (next == 0 && node != 0)
        {
            if (!types.TryGetValue(type, out var total)) types[type] = total = new TypeTotal(type);
            total.Count++;
            total.Bytes += heap.Nodes[node - 1].Size;
            if (above.GetValueOrDefault(type) == 0) total.Retained += retained[node];
            above[type] = above.GetValueOrDefault(type) + 1;
        }
        if (dominated[node] is { } below && next < below.Count) { stack.Push((node, next + 1)); stack.Push((below[next], 0)); }
        else if (node != 0) above[type]--;
    }

    var reached = sorted.Count - 1;
    var bytes = types.Values.Sum(total => total.Bytes);
    Console.WriteLine($"{reached:N0} live objects, {Mb(bytes)} MB in {types.Count:N0} types.");
    if (unreported > 0) Console.WriteLine($"{unreported:N0} of them hang from no root the runtime reported (root kind \"unreported\").");
    Table("By size", types.Values.OrderByDescending(total => total.Bytes));
    Table("By retained size (what the instances of a type keep alive)", types.Values.OrderByDescending(total => total.Retained));
    if (paths == 0) return;

    // Paths as a trie of types, so instances reached the same way group together; a run of one type (a list's nodes) is one step.
    var trie = new Dictionary<(int Parent, ulong Type), int>();
    var steps = new List<(int Parent, ulong Type, string Root)> { (0, 0, "") };
    var path = new int[count];
    foreach (var node in order.Skip(1))
    {
        var from = parent[node];
        var type = heap.Nodes[node - 1].Type;
        if (from != 0 && heap.Nodes[from - 1].Type == type) { path[node] = path[from]; continue; }
        var key = (path[from], from == 0 ? type ^ ((ulong)rootKind[node].GetHashCode() << 48) : type);
        if (!trie.TryGetValue(key, out var id))
        {
            trie[key] = id = steps.Count;
            steps.Add((path[from], type, from == 0 ? rootKind[node] : ""));
        }
        path[node] = id;
    }
    Console.WriteLine("\nShortest paths from a GC root to the biggest types");
    foreach (var total in types.Values.OrderByDescending(total => total.Bytes).Take(paths))
    {
        Console.WriteLine($"\n{name(total.Type)}: {total.Count:N0} objects, {Mb(total.Bytes)} MB");
        var groups = order.Skip(1).Where(node => heap.Nodes[node - 1].Type == total.Type).GroupBy(node => path[node])
            .Select(group => (Path: group.Key, Count: group.Count(), Bytes: group.Sum(node => heap.Nodes[node - 1].Size)))
            .OrderByDescending(group => group.Bytes).Take(3);
        foreach (var group in groups)
        {
            var chain = new List<string>();
            var root = "";
            for (var step = group.Path; step != 0; step = steps[step].Parent)
            {
                chain.Add(name(steps[step].Type));
                root = steps[step].Root;
            }
            chain.Reverse();
            // Long paths keep the root end (the owner) and the object end.
            if (chain.Count > 16) chain = [.. chain.Take(8), "…", .. chain.TakeLast(7)];
            Console.WriteLine($"  {group.Count:N0} objects, {Mb(group.Bytes)} MB via {root} root");
            foreach (var step in chain) Console.WriteLine($"    {step}");
        }
    }

    void Table(string title, IEnumerable<TypeTotal> rows)
    {
        Console.WriteLine($"\n{title}\n{"MB",10}{"retained MB",14}{"count",12}  type");
        foreach (var total in rows.Take(top)) Console.WriteLine($"{Mb(total.Bytes),10}{Mb(total.Retained),14}{total.Count,12:N0}  {name(total.Type)}");
    }

    static string Mb(long value) => (value / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);
}

sealed class Heap
{
    public readonly List<(ulong Address, long Size, ulong Type, int EdgeCount)> Nodes = [];
    public readonly List<ulong> Edges = [];
    public readonly List<(ulong Address, string Kind)> Roots = [];
    public readonly List<(ulong Key, ulong Value)> Dependent = [];
}

sealed class TypeTotal(ulong type)
{
    public readonly ulong Type = type;
    public long Count, Bytes, Retained;
}