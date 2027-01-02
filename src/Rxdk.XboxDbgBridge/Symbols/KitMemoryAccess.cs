namespace Rxdk.XboxDbgBridge.Symbols;

internal readonly struct KitMemoryAccess
{
    internal required Func<nuint, uint?> ReadDword { get; init; }
    internal required Func<nuint, byte?> ReadByte { get; init; }
    /// <summary>Several bytes in one request to the kit; null if any of them can't be read.</summary>
    internal Func<nuint, int, byte[]?>? ReadBlock { get; init; }
}
