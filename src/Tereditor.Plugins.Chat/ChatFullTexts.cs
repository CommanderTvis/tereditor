using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Tereditor.Plugins.Chat;

/// <summary>
/// The whole texts of the outputs a chat's wire cuts at <see cref="ChatContract.OutputLimit"/>, held compressed: a long chat keeps
/// hundreds and shows one only when somebody opens or copies it. The text set last stays plain until another follows, since a
/// running tool sets its growing output again and again. Not synchronized: the owner's lock guards it.
/// </summary>
public sealed class ChatFullTexts
{
    private readonly Dictionary<string, (byte[] Data, int Length)> packed = [];
    private string? latestId, latest;

    public string? Get(string id)
    {
        if (id == latestId) return latest;
        return packed.TryGetValue(id, out var entry) ? Unpack(entry.Data, entry.Length) : null;
    }

    public void Set(string id, string text)
    {
        if (latestId is not null && latestId != id) packed[latestId] = (Pack(latest!), latest!.Length);
        packed.Remove(id);
        (latestId, latest) = (id, text);
    }

    public void Remove(string id)
    {
        packed.Remove(id);
        if (latestId == id) latestId = latest = null;
    }

    public void Clear()
    {
        packed.Clear();
        latestId = latest = null;
    }

    /// <summary>Every text by its id, unpacked, for saving.</summary>
    public Dictionary<string, string> All()
    {
        var all = packed.ToDictionary(entry => entry.Key, entry => Unpack(entry.Value.Data, entry.Value.Length));
        if (latestId is not null) all[latestId] = latest!;
        return all;
    }

    /// <summary>The bytes held, for the memory checks.</summary>
    public long RetainedBytes => packed.Values.Sum(entry => (long)entry.Data.Length) + (latest?.Length ?? 0) * 2L;

    // The UTF-16 characters as they are, not UTF-8: an output cut inside a surrogate pair comes back unchanged.
    private static byte[] Pack(string text)
    {
        using var stream = new MemoryStream();
        using (var deflate = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true)) deflate.Write(MemoryMarshal.AsBytes(text.AsSpan()));
        return stream.ToArray();
    }

    private static string Unpack(byte[] data, int length) => string.Create(length, data, static (text, data) =>
    {
        using var deflate = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
        deflate.ReadExactly(MemoryMarshal.AsBytes(text));
    });
}