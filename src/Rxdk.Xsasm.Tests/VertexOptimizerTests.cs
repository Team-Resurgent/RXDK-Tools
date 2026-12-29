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
    [InlineData(false)]
    [InlineData(true)]
    public void Random_shaders_calculate_the_same_after_optimizing(bool stateShader)
    {
        int shorter = 0;
        for (int seed = 0; seed < 20000; seed++)
        {
            var before = new RandomShader(seed, stateShader).Code;
            var after = Copy(before);
            VertexOptimizer.Optimize(after, stateShader);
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

    private static void AssertSourceSame(string source)
    {
        var diags = new List<Diagnostic>();
        var parsed = new Parser(source, diags).Parse();
        List<VsInstruction> Compile(bool optimize) => new VertexShaderCompiler(diags)
            .Compile(parsed.Code, parsed.Kind, parsed.ScreenSpace, parsed.StateShader, optimize);
        var before = Compile(false);
        var after = Compile(true);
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
