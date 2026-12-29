using System.Text;

namespace Rxdk.Xsasm.Tests;

/// <summary>
/// The optimizer may pair, reorder, rename and drop instructions, but the program
/// must keep calculating the same outputs. Each shader is run through an
/// interpreter before and after and the results compared bit for bit.
/// </summary>
public class VertexOptimizerTests
{
    [Theory]
    [InlineData(nameof(VertexShaderKind.Ordinary))]
    [InlineData(nameof(VertexShaderKind.ReadWrite))]
    [InlineData(nameof(VertexShaderKind.State))]
    public void Random_shaders_calculate_the_same_after_optimizing(string kindName)
    {
        var kind = Enum.Parse<VertexShaderKind>(kindName);
        int shorter = 0;
        for (int seed = 0; seed < 20000; seed++)
        {
            var before = new RandomShader(seed, kind).Code;
            var after = Copy(before);
            VertexOptimizer.Optimize(after, kind != VertexShaderKind.Ordinary);
            AssertSame(before, after, seed, $"seed {seed}");
            if (after.Count < before.Count) shorter++;
        }
        Assert.True(shorter > 10000, $"the optimizer only shortened {shorter} shaders");
    }

    // The renamer hands out registers in turn, so after eleven values it is back at
    // the one still holding r0.xy. It used to put r7.xy in that register's .zw, but
    // left the mul reading its inputs for .xy, so both halves got y times c5.z.
    [Fact]
    public void Renamed_value_keeps_its_components()
    {
        AssertSourceSame("""
            xvs.1.1
            mov r0.xy, v0.xy
            rcc r9.w, v0.w
            mul r1.xyz, v1, c0
            add r1.xyz, r1, c1
            max r1.xyz, r1, c2
            add r1.xyz, r1, c3
            max r1.xyz, r1, c4
            add r1.xyz, r1, c0
            max r1.xyz, r1, c1
            add r1.xyz, r1, c2
            max r1.xyz, r1, c3
            add r1.xyz, r1, c4
            mul r7.xy, r1.xy, c5.yz
            add oT0.x, r7.x, r9.w
            add oT0.y, r7.y, r9.w
            mov oPos.xy, r0.xy
            mov oPos.zw, v0
            """);
    }

    // A shader that writes constants runs one vertex at a time, so it stalls where an
    // ordinary one does not. The expected order is what api.cpp's optimizer gives;
    // scheduled as an xvs the add comes before the dp3.
    [Fact]
    public void Read_write_shader_is_scheduled_as_single_threaded()
    {
        var diags = new List<Diagnostic>();
        var parsed = new Parser("""
            xvsw.1.1
            mul r0.xyz, v0, c0
            add r0.xyz, r0, c1
            mul r1.xyz, v1, c2
            dp3 r1.w, r1, r1
            rsq r1.w, r1.w
            mul r1.xyz, r1, r1.w
            mov c10, r1
            mul oPos.xyz, r0, c3
            mov oPos.w, v0
            mov oD0, v3
            """, diags).Parse();
        var code = new VertexShaderCompiler(diags).Compile(parsed);
        Assert.Empty(diags);
        Assert.Equal(new[]
        {
            "mul r2.xyz, v0, c0 + mov oPos.w, v0",
            "mul r3.xyz, v1, c2",
            "dp3 r4.w, r3, r3 + mov oD0, v3",
            "add r5.xyz, r2, c1",
            "mul oPos.xyz, r5, c3 + rsq r1.w, r4.w",
            "mul r1.xyz, r3, r1.w",
            "mov c10, r1",
            "mul oPos.xyz, r12, c-38 + rcc r1.x, r12.w",
            "mad oPos.xyz, r12, r1.x, c-37  // end",
        }, code.Select(VsDisassembler.Disassemble));
    }

    private static void AssertSourceSame(string source)
    {
        var diags = new List<Diagnostic>();
        var parsed = new Parser(source, diags).Parse();
        var before = new VertexShaderCompiler(diags).Compile(parsed, optimize: false);
        var after = new VertexShaderCompiler(diags).Compile(parsed);
        Assert.Empty(diags);
        Assert.True(after.Count < before.Count);
        for (int seed = 0; seed < 20; seed++) AssertSame(before, after, seed, "source shader");
    }

    private static List<VsInstruction> Copy(List<VsInstruction> code) => code.ConvertAll(i => i.Clone());

    private static void AssertSame(List<VsInstruction> before, List<VsInstruction> after, int seed, string what)
    {
        var a = Execute(before, seed);
        var b = Execute(after, seed);
        string? diff = Compare("o", a.O, b.O) ?? Compare("c", a.C, b.C);
        if (diff is null) return;

        var sb = new StringBuilder($"{what}: {diff}\nbefore:\n");
        foreach (var i in before) sb.AppendLine("  " + VsDisassembler.Disassemble(i));
        sb.AppendLine("after:");
        foreach (var i in after) sb.AppendLine("  " + VsDisassembler.Disassemble(i));
        Assert.Fail(sb.ToString());
    }

    private static VertexMicrocodeInterpreter Execute(List<VsInstruction> code, int seed)
    {
        var rng = new Random(seed);
        var vm = new VertexMicrocodeInterpreter();
        for (int i = 0; i < vm.V.Length; i++) vm.V[i] = rng.NextSingle() * 8 - 4;
        for (int i = 0; i < vm.C.Length; i++) vm.C[i] = rng.NextSingle() * 8 - 4;
        vm.V[15 * 4] = rng.Next(-8, 9);   // what the random shaders load a0.x from
        for (int k = 1; k < 4; k++) vm.V[15 * 4 + k] = vm.V[15 * 4];
        vm.Run(code);
        return vm;
    }

    private static string? Compare(string file, float[] a, float[] b)
    {
        for (int i = 0; i < a.Length; i++)
            if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])
                && !(float.IsNaN(a[i]) && float.IsNaN(b[i])))
                return $"{file}{i / 4}.{"xyzw"[i % 4]} was {a[i]:R}, is {b[i]:R}";
        return null;
    }
}
