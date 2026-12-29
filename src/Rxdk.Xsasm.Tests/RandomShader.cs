namespace Rxdk.Xsasm.Tests;

/// <summary>
/// Random microcode as the translator would produce it: one operation per
/// instruction, partial write masks, and swizzled reads of only those register
/// components that have been written (a never-written one has no value the
/// optimizer would have to preserve).
/// </summary>
internal sealed class RandomShader
{
    private const uint ConstBase = 96;   // c0

    private static readonly uint[] ComponentwiseMac =
    {
        VsInstruction.MacMov, VsInstruction.MacMul, VsInstruction.MacAdd, VsInstruction.MacMad,
        VsInstruction.MacMin, VsInstruction.MacMax, VsInstruction.MacSlt, VsInstruction.MacSge,
    };
    private static readonly uint[] OtherMac =
        { VsInstruction.MacDp3, VsInstruction.MacDph, VsInstruction.MacDp4, VsInstruction.MacDst };
    private static readonly uint[] Masks = { 8, 4, 2, 1, 12, 6, 3, 14, 7, 10, 9, 15, 15 };

    private readonly Random _rng;
    private readonly VertexShaderKind _kind;
    private readonly int _temps;
    private readonly uint[] _written = new uint[13];   // per temp, as a write mask; 12 = oPos
    private bool _a0Loaded;

    public readonly List<VsInstruction> Code = new();

    /// <param name="kind">Decides where results go: outputs, constants, or for a read/write shader both.</param>
    public RandomShader(int seed, VertexShaderKind kind)
    {
        _rng = new Random(seed);
        _kind = kind;
        _temps = _rng.Next(2, 13);
        int length = _rng.Next(5, 50);
        for (int n = 0; n < length; n++) Code.Add(Operation(_rng.Next(5) == 0));

        // Make what is left in the temps visible, or most of the program is dead.
        for (uint r = 0; r < _temps; r++)
        {
            if (_written[r] == 0) continue;
            var mov = Blank();
            mov.Mac = VsInstruction.MacMov;
            Operand(mov, 'A', _written[r], r);
            Output(mov, VsInstruction.OmMac, _written[r]);
            Code.Add(mov);
        }
    }

    private bool OneIn(int n) => _rng.Next(n) == 0;
    private uint Pick(uint[] from) => from[_rng.Next(from.Length)];

    private static VsInstruction Blank() => new()
    {
        Axs = 0, Ays = 1, Azs = 2, Aws = 3, Bxs = 0, Bys = 1, Bzs = 2, Bws = 3, Cxs = 0, Cys = 1, Czs = 2, Cws = 3,
        Amx = VsInstruction.MuxV, Bmx = VsInstruction.MuxV, Cmx = VsInstruction.MuxV, Rw = 7, Oc = 0x1ff,
    };

    private VsInstruction Operation(bool toOutput)
    {
        var i = Blank();
        i.Va = (uint)_rng.Next(8);
        i.Ca = ConstBase + (uint)_rng.Next(8);
        if (_a0Loaded && OneIn(8)) i.Cin = 1;

        if (OneIn(25))
        {
            i.Mac = VsInstruction.MacArl;
            i.Amx = VsInstruction.MuxV; i.Va = 15; i.Cin = 0;
            _a0Loaded = true;
            return i;
        }

        uint mask = Pick(Masks);
        bool ilu = OneIn(4);
        if (ilu)
        {
            i.Ilu = (uint)_rng.Next(1, 8);
            uint reads = i.Ilu switch { VsInstruction.IluMov => mask, VsInstruction.IluLit => 0xdu, _ => 8u };
            Operand(i, 'C', reads, null);
            if (i.Ilu is not (VsInstruction.IluMov or VsInstruction.IluLit)) i.Cys = i.Czs = i.Cws = i.Cxs;
        }
        else
        {
            i.Mac = Pick(OneIn(4) ? OtherMac : ComponentwiseMac);
            (uint a, uint b, uint c) = i.Mac switch
            {
                VsInstruction.MacMov => (mask, 0u, 0u),
                VsInstruction.MacAdd => (mask, 0u, mask),
                VsInstruction.MacMad => (mask, mask, mask),
                VsInstruction.MacDp3 => (0xeu, 0xeu, 0u),
                VsInstruction.MacDph => (0xeu, 0xfu, 0u),
                VsInstruction.MacDp4 => (0xfu, 0xfu, 0u),
                VsInstruction.MacDst => (0x6u, 0x5u, 0u),
                _ => (mask, mask, 0u),
            };
            if (a != 0) Operand(i, 'A', a, null);
            if (b != 0) Operand(i, 'B', b, null);
            if (c != 0) Operand(i, 'C', c, null);
        }

        if (toOutput) Output(i, ilu ? VsInstruction.OmIlu : VsInstruction.OmMac, mask);
        else
        {
            i.Rw = (uint)_rng.Next(_temps);
            if (ilu) i.Swm = mask; else i.Rwm = mask;
            _written[i.Rw] |= mask;
        }
        return i;
    }

    private void Output(VsInstruction i, uint unit, uint mask)
    {
        i.Om = unit;
        i.Owm = mask;
        if (_kind == VertexShaderKind.State || (_kind == VertexShaderKind.ReadWrite && OneIn(2)))
        {
            i.Oc = ConstBase + (uint)_rng.Next(8);
            i.Cin = 0;
        }
        else
        {
            uint o = (uint)_rng.Next(13);
            i.Oc = 0x100 | o;
            if (o == 0) _written[12] |= mask;
        }
    }

    /// <summary>Fill an operand slot. <paramref name="reads"/> is the components the operation looks at.</summary>
    private void Operand(VsInstruction i, char slot, uint reads, uint? temp)
    {
        var usable = new List<uint>();
        for (uint r = 0; r < 13; r++) if (_written[r] != 0) usable.Add(r);

        uint mux, reg = 0, available = 0xf;
        if (temp is not null || (usable.Count > 0 && !OneIn(3)))
        {
            mux = VsInstruction.MuxR;
            reg = temp ?? usable[_rng.Next(usable.Count)];
            available = _written[reg];
        }
        else mux = OneIn(2) ? VsInstruction.MuxV : VsInstruction.MuxC;

        // Straight reads where possible most of the time, else any written component.
        var sel = new uint[4];
        bool straight = temp is not null || !OneIn(3);
        uint last = 0;
        for (uint k = 0; k < 4; k++)
        {
            if ((reads & (8u >> (int)k)) == 0) { sel[k] = straight ? k : last; continue; }
            sel[k] = k;
            if (!straight || (available & (8u >> (int)k)) == 0)
                do sel[k] = (uint)_rng.Next(4); while ((available & (8u >> (int)sel[k])) == 0);
            last = sel[k];
        }

        uint neg = temp is null && OneIn(5) ? 1u : 0u;
        switch (slot)
        {
            case 'A': (i.Amx, i.Arr, i.Ane, i.Axs, i.Ays, i.Azs, i.Aws) = (mux, reg, neg, sel[0], sel[1], sel[2], sel[3]); break;
            case 'B': (i.Bmx, i.Brr, i.Bne, i.Bxs, i.Bys, i.Bzs, i.Bws) = (mux, reg, neg, sel[0], sel[1], sel[2], sel[3]); break;
            case 'C': (i.Cmx, i.Crr, i.Cne, i.Cxs, i.Cys, i.Czs, i.Cws) = (mux, reg, neg, sel[0], sel[1], sel[2], sel[3]); break;
        }
    }
}
