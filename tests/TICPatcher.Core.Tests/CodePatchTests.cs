using TICPatcher.Core.Memory;

namespace TICPatcher.Core.Tests;

// Generated data only: a made-up "module" of bytes.
public class CodePatchTests
{
    private const string Json = """
        {
          "blob": { "100": "0000000000000000C3" },
          "patches": [ { "rva": "10", "orig": "BD14000000", "new": "BD16000000", "note": "count" } ],
          "allocations": [ { "size": 64, "pointers": [ { "rva": "100", "add": -8 } ] } ]
        }
        """;

    private static byte[] Module()
    {
        var module = new byte[0x200];
        new byte[] { 0xBD, 0x14, 0, 0, 0 }.CopyTo(module, 0x10);
        return module;
    }

    [Fact]
    public void AppliesEverythingWhenItAllMatches()
    {
        var module = Module();
        var patch = CodePatch.Parse("test", Json);
        Assert.Empty(patch.Check((rva, length) => module.AsSpan((int)rva, length).ToArray()));
        patch.Apply(_ => 0x5000, (rva, bytes) => bytes.CopyTo(module, (int)rva));
        Assert.Equal(0x16, module[0x11]);
        Assert.Equal(0x5000L - 8, BitConverter.ToInt64(module, 0x100)); // the allocation's address, in the new code
        Assert.Equal(0xC3, module[0x108]);
    }

    [Fact]
    public void RefusesAGameItDoesntFit()
    {
        var module = Module();
        module[0x11] = 0x15; // another game version
        module[0x104] = 1;   // the code space is used
        var problems = CodePatch.Parse("test", Json).Check((rva, length) => module.AsSpan((int)rva, length).ToArray());
        Assert.Equal(2, problems.Count);
    }
}
