namespace Rxdk.Xsasm.Tests;

/// <summary>
/// Runs vertex microcode the way the NV2A does, for comparing what a program
/// calculates before and after the optimizer. Both units of an instruction read
/// their operands before either writes, r12 is oPos read back, and an ILU paired
/// with a MAC always writes r1.
///
/// Every result is rounded to a float, so a mad equals the mul and add it was
/// fused from and two equivalent programs give the same bits.
/// </summary>
internal sealed class VertexMicrocodeInterpreter
{
    public readonly float[] V = new float[16 * 4];
    public readonly float[] C = new float[192 * 4];
    public readonly float[] O = new float[16 * 4];
    public readonly float[] R = new float[13 * 4];
    private int _a0;

    public void Run(IEnumerable<VsInstruction> program)
    {
        foreach (var i in program) Step(i);
    }

    private void Step(VsInstruction i)
    {
        bool mac = i.Mac != VsInstruction.MacNop, ilu = i.Ilu != VsInstruction.IluNop;
        float[] a = Read(i, i.Amx, i.Arr, i.Ane, i.Axs, i.Ays, i.Azs, i.Aws);
        float[] b = Read(i, i.Bmx, i.Brr, i.Bne, i.Bxs, i.Bys, i.Bzs, i.Bws);
        float[] c = Read(i, i.Cmx, i.Crr, i.Cne, i.Cxs, i.Cys, i.Czs, i.Cws);
        float[] macOut = Mac(i.Mac, a, b, c), iluOut = Ilu(i.Ilu, c);

        if (mac && ilu && i.Rwm != 0 && i.Rw == 1)
            throw new InvalidOperationException("a paired mac cannot write r1");
        if (i.Owm != 0 && !(i.Om == VsInstruction.OmMac ? mac : ilu))
            throw new InvalidOperationException("output written from an idle unit");

        if (i.Mac == VsInstruction.MacArl) _a0 = (int)MathF.Floor(a[0]);
        if (mac) Write(R, i.Rw, i.Rwm, macOut);
        if (ilu) Write(R, mac ? 1 : i.Rw, i.Swm, iluOut);
        if (i.Owm != 0)
        {
            float[] result = i.Om == VsInstruction.OmMac ? macOut : iluOut;
            if ((i.Oc & 0x100) == 0) Write(C, i.Oc, i.Owm, result);
            else
            {
                Write(O, i.Oc & 0xff, i.Owm, result);
                if ((i.Oc & 0xff) == 0) Write(R, 12, i.Owm, result);
            }
        }
    }

    private float[] Read(VsInstruction i, uint mux, uint r, uint neg, uint x, uint y, uint z, uint w)
    {
        (float[] file, long reg) = mux switch
        {
            VsInstruction.MuxR => (R, r),
            VsInstruction.MuxV => (V, i.Va),
            VsInstruction.MuxC => (C, i.Ca + (i.Cin != 0 ? _a0 : 0)),
            _ => throw new InvalidOperationException("bad operand mux"),
        };
        float Get(uint sel) => neg != 0 ? -file[reg * 4 + sel] : file[reg * 4 + sel];
        return new[] { Get(x), Get(y), Get(z), Get(w) };
    }

    /// <summary>Write masks are x=8, y=4, z=2, w=1.</summary>
    private static void Write(float[] file, uint reg, uint mask, float[] value)
    {
        for (int k = 0; k < 4; k++)
            if ((mask & (8u >> k)) != 0) file[reg * 4 + k] = value[k];
    }

    // Anything times zero is zero on this hardware, infinities included.
    private static float Mul(float x, float y) => x == 0 || y == 0 ? 0 : (float)(x * y);

    private static float[] Each(Func<int, float> f) => new[] { f(0), f(1), f(2), f(3) };
    private static float[] Splat(float f) => new[] { f, f, f, f };

    private static float Dot3(float[] a, float[] b) =>
        (float)((float)(Mul(a[0], b[0]) + Mul(a[1], b[1])) + Mul(a[2], b[2]));

    private static float[] Mac(uint op, float[] a, float[] b, float[] c) => op switch
    {
        VsInstruction.MacNop or VsInstruction.MacArl => Splat(0),
        VsInstruction.MacMov => a,
        VsInstruction.MacMul => Each(k => Mul(a[k], b[k])),
        VsInstruction.MacAdd => Each(k => (float)(a[k] + c[k])),
        VsInstruction.MacMad => Each(k => (float)(Mul(a[k], b[k]) + c[k])),
        VsInstruction.MacDp3 => Splat(Dot3(a, b)),
        VsInstruction.MacDph => Splat((float)(Dot3(a, b) + b[3])),
        VsInstruction.MacDp4 => Splat((float)(Dot3(a, b) + Mul(a[3], b[3]))),
        VsInstruction.MacDst => new[] { 1, Mul(a[1], b[1]), a[2], b[3] },
        VsInstruction.MacMin => Each(k => a[k] < b[k] ? a[k] : b[k]),
        VsInstruction.MacMax => Each(k => a[k] >= b[k] ? a[k] : b[k]),
        VsInstruction.MacSlt => Each(k => a[k] < b[k] ? 1 : 0),
        VsInstruction.MacSge => Each(k => a[k] >= b[k] ? 1 : 0),
        _ => throw new InvalidOperationException("bad mac opcode"),
    };

    private static float[] Ilu(uint op, float[] c)
    {
        float x = c[0], ax = MathF.Abs(x);
        switch (op)
        {
            case VsInstruction.IluNop: return Splat(0);
            case VsInstruction.IluMov: return c;
            case VsInstruction.IluRcp: return Splat(1 / x);
            case VsInstruction.IluRcc:
                return Splat(MathF.CopySign(Math.Clamp(1 / ax, 5.42101e-20f, 1.884467e+19f), x));
            case VsInstruction.IluRsq: return Splat(1 / MathF.Sqrt(ax));
            case VsInstruction.IluExp:
                return new[] { MathF.Pow(2, MathF.Floor(x)), x - MathF.Floor(x), MathF.Pow(2, x), 1 };
            case VsInstruction.IluLog:
                float e = MathF.Floor(MathF.Log2(ax));
                return new[] { e, ax / MathF.Pow(2, e), MathF.Log2(ax), 1 };
            case VsInstruction.IluLit:
                float d = MathF.Max(x, 0);
                float s = x > 0 ? MathF.Pow(MathF.Max(c[1], 0), Math.Clamp(c[3], -127.9961f, 127.9961f)) : 0;
                return new[] { 1, d, s, 1 };
            default: throw new InvalidOperationException("bad ilu opcode");
        }
    }
}
