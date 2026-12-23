namespace Rxdk.Xbdm.Managed;

/// <summary>An xbdm answer: the status line and its HRESULT, and the lines of a multi-line (202) answer.</summary>
public readonly record struct XbdmReply(int HResult, string Line, IReadOnlyList<string> Lines)
{
    /// <summary>The status line without its "200- " style prefix.</summary>
    public string Text => Line.Length > 5 ? Line[5..] : "";

    public bool Success => XbdmProtocol.IsCommandSuccess(HResult);
}
