using System.Globalization;
using System.Text.Json;

namespace TICPatcher.Core.Memory;

/// <summary>
/// A change to the game's code, from a mod's TIC/patches/*.json, applied by TIC Loader at
/// start-up before the game runs it. Every byte it replaces is checked first (patches: their
/// original bytes; the code cave: zeros), and nothing is written unless all of them match, so a
/// game update can't get half a patch.
/// <code>
/// {
///   "blob": { "610BA0": "hex", ... },                     new code/data in a free (zero) area
///   "patches": [ { "rva": "133390", "orig": "bd14000000", "new": "bd16000000", "note": "..." } ],
///   "allocations": [ { "size": 3256, "pointers": [ { "rva": "610BA0", "add": -9192 } ] } ]
/// }
/// </code>
/// Addresses are module offsets in hex. An allocation is fresh read-write memory whose address
/// plus "add" is written (8 bytes) at each pointer's offset, e.g. a bigger array the patched code uses.
/// </summary>
public sealed class CodePatch
{
    public sealed record Patch(long Rva, byte[] Original, byte[] New, string? Note);
    public sealed record Pointer(long Rva, long Add);
    public sealed record Allocation(int Size, IReadOnlyList<Pointer> Pointers);

    public required string Name { get; init; }
    public required IReadOnlyList<(long Rva, byte[] Bytes)> Blob { get; init; }
    public required IReadOnlyList<Patch> Patches { get; init; }
    public required IReadOnlyList<Allocation> Allocations { get; init; }

    public static CodePatch Parse(string name, string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = document.RootElement;
        static long Hex(string text) => long.Parse(text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var blob = new List<(long, byte[])>();
        if (root.TryGetProperty("blob", out var b))
            foreach (var part in b.EnumerateObject())
                blob.Add((Hex(part.Name), Convert.FromHexString(part.Value.GetString()!)));
        var patches = new List<Patch>();
        if (root.TryGetProperty("patches", out var p))
            foreach (var patch in p.EnumerateArray())
            {
                var original = Convert.FromHexString(patch.GetProperty("orig").GetString()!);
                var replacement = Convert.FromHexString(patch.GetProperty("new").GetString()!);
                if (original.Length != replacement.Length)
                    throw new FormatException($"{name}: patch at {patch.GetProperty("rva").GetString()} changes the length");
                patches.Add(new Patch(Hex(patch.GetProperty("rva").GetString()!), original, replacement,
                    patch.TryGetProperty("note", out var note) ? note.GetString() : null));
            }
        var allocations = new List<Allocation>();
        if (root.TryGetProperty("allocations", out var a))
            foreach (var allocation in a.EnumerateArray())
                allocations.Add(new Allocation(allocation.GetProperty("size").GetInt32(),
                    [.. allocation.GetProperty("pointers").EnumerateArray().Select(x => new Pointer(Hex(x.GetProperty("rva").GetString()!), x.GetProperty("add").GetInt64()))]));
        return new CodePatch { Name = name, Blob = blob, Patches = patches, Allocations = allocations };
    }

    /// <summary>What doesn't match the game as it is (empty if the patch fits): <paramref name="read"/> reads module bytes.</summary>
    public List<string> Check(Func<long, int, byte[]> read)
    {
        var problems = new List<string>();
        foreach (var patch in Patches)
            if (!read(patch.Rva, patch.Original.Length).AsSpan().SequenceEqual(patch.Original))
                problems.Add($"+0x{patch.Rva:X} isn't {Convert.ToHexString(patch.Original)}{(patch.Note is { } n ? $" ({n})" : "")}");
        foreach (var (rva, bytes) in Blob)
            if (read(rva, bytes.Length).AsSpan().ContainsAnyExcept((byte)0))
                problems.Add($"+0x{rva:X}: the space for new code isn't free");
        foreach (var pointer in Allocations.SelectMany(a => a.Pointers))
            if (!Blob.Any(x => pointer.Rva >= x.Rva && pointer.Rva + 8 <= x.Rva + x.Bytes.Length)
                && read(pointer.Rva, 8).AsSpan().ContainsAnyExcept((byte)0))
                problems.Add($"+0x{pointer.Rva:X}: the place for an address isn't free");
        return problems;
    }

    /// <summary>
    /// Writes the patch: allocations and their addresses first, then new code, then the jumps
    /// to it. <paramref name="allocate"/> returns fresh memory; <paramref name="write"/> writes at a module offset.
    /// </summary>
    public void Apply(Func<int, long> allocate, Action<long, byte[]> write)
    {
        var blob = Blob.ToDictionary(b => b.Rva, b => (byte[])b.Bytes.Clone());
        foreach (var allocation in Allocations)
        {
            var at = allocate(allocation.Size);
            if (at == 0)
                throw new InvalidOperationException($"{Name}: couldn't allocate {allocation.Size} bytes");
            foreach (var pointer in allocation.Pointers)
            {
                var value = BitConverter.GetBytes(at + pointer.Add);
                // An address inside the new code goes in with it; otherwise on its own.
                if (blob.FirstOrDefault(b => pointer.Rva >= b.Key && pointer.Rva + 8 <= b.Key + b.Value.Length) is { Value: not null } part)
                    value.CopyTo(part.Value, (int)(pointer.Rva - part.Key));
                else
                    write(pointer.Rva, value);
            }
        }
        foreach (var (rva, bytes) in blob)
            write(rva, bytes);
        foreach (var patch in Patches)
            write(patch.Rva, patch.New);
    }
}
