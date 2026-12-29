namespace Rxdk.Xsasm.Tests;

/// <summary>
/// An instruction holds one v register number and one c register number, whatever
/// the number of operands. Two different ones used to assemble without a word, with
/// the last one read in both places.
/// </summary>
public class VertexShaderCompilerTests
{
    [Theory]
    [InlineData("mul r0, v0, v1", "v0", "v1")]
    [InlineData("mad oPos, r0, c3, c4", "c3", "c4")]
    [InlineData("mad oPos, c-3, v0, c4", "c-3", "c4")]
    [InlineData("add r0, c1, -c2", "c1", "c2")]
    [InlineData("add r0, c[a0.x+1], c1", "c[a0.x+1]", "c1")]
    [InlineData("add r0, c[a0.x], c[a0.x-2]", "c[a0.x]", "c[a0.x-2]")]
    [InlineData("m3x3 r0.xyz, c0, c5", "c0", "c5")]
    [InlineData("m4x4 r0, c0, c0", "c0", "c1")]
    public void Two_registers_of_a_kind_in_one_instruction_are_an_error(string instruction, string first, string second)
    {
        var error = Assert.Single(Compile(instruction));
        Assert.True(error.IsError);
        Assert.Equal(4, error.Line);
        Assert.Contains($"not both {first} and {second}", error.Message);
    }

    [Theory]
    [InlineData("mad r0, v0, c3, r0")]
    [InlineData("mad r0, c3.x, v0, c3.y")]
    [InlineData("mul r0, v0, -v0.yzxw")]
    [InlineData("add r0, c[a0.x+1], c[a0.x+1].wzyx")]
    [InlineData("mad r0, r0, r1, r2")]
    [InlineData("m4x4 oPos, v0, c0")]
    public void The_same_register_may_be_read_twice(string instruction) => Assert.Empty(Compile(instruction));

    [Fact]
    public void Co_issued_instructions_share_the_constant_too()
    {
        var diags = Compile("mul r0, v0, c0\n+ rcp r1.x, c1.x");
        Assert.Equal(5, Assert.Single(diags).Line);
    }

    // Used to write c1 and read c[a0.x+2].
    [Fact]
    public void An_indexed_destination_is_an_error()
    {
        var error = Assert.Single(Compile("mov c[a0.x+1], c2", "xvsw"));
        Assert.Equal(4, error.Line);
        Assert.Contains("a0.x cannot be used within a destination register", error.Message);
        Assert.Empty(Compile("mov c1, c[a0.x+2]", "xvsw"));
    }

    // The instruction lands on line 4.
    private static List<Diagnostic> Compile(string instruction, string version = "xvs")
    {
        var diags = new List<Diagnostic>();
        var parsed = new Parser($"{version}.1.1\nmov a0.x, v0.x\nmov r0, v0\n{instruction}\nmov oD0, r0\n", diags).Parse();
        Assert.Empty(diags);
        new VertexShaderCompiler(diags).Compile(parsed);
        return diags;
    }
}
