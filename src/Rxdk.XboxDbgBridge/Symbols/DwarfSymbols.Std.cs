using System.Text;
using Rxdk.Dwarf;

namespace Rxdk.XboxDbgBridge.Symbols;

/// <summary>
/// Shows libc++ strings, containers and smart pointers as their contents instead of their internals.
/// Each is recognised by its template name together with the private members read from it, so a
/// title's own type of the same name is shown as it is. Everything is bounded, because a variable
/// that has not been constructed yet holds whatever was on the stack.
/// </summary>
internal sealed partial class DwarfSymbols
{
    private const int MaxText = 256;            // characters shown of a string
    private const int MaxElements = 256;        // children of a container
    private const uint MaxCount = 1u << 24;     // a larger size is taken to be garbage

    /// <summary>One element: either a value already formatted, or a typed address.</summary>
    private readonly record struct Element(string Name, ulong Type, uint Address, string? Value = null);

    private sealed record View(string Summary, IEnumerable<Element> Elements, bool HasElements);

    private static View Plain(string summary) => new(summary, [], false);
    private static View Invalid() => Plain("<not initialized?>");

    private static View Sized(uint count, IEnumerable<Element> elements) =>
        new($"{{ size={count} }}", elements, count > 0);

    private View? TryStdView(DwarfType type, uint address, KitMemoryAccess memory, int depth)
    {
        if (!type.IsStruct || depth > 3) return null;
        int open = type.Name.IndexOf('<');
        if (open < 0) return null;

        return type.Name[..open] switch
        {
            "basic_string" => StringView(type, address, memory),
            "vector" when type.Name.StartsWith("vector<bool", StringComparison.Ordinal) => BitVectorView(type, address, memory),
            "vector" => VectorView(type, address, memory),
            "array" => ArrayView(type, address),
            "deque" => DequeView(type, address, memory),
            "list" => ListView(type, address, memory),
            "forward_list" => ForwardListView(type, address, memory),
            "set" or "multiset" => TreeView(type, address, memory, isMap: false, depth),
            "map" or "multimap" => TreeView(type, address, memory, isMap: true, depth),
            "unordered_set" or "unordered_multiset" => HashView(type, address, memory, isMap: false, depth),
            "unordered_map" or "unordered_multimap" => HashView(type, address, memory, isMap: true, depth),
            "pair" => PairView(type, address, memory, depth),
            "unique_ptr" or "shared_ptr" or "weak_ptr" => PointerView(type, address, memory, depth),
            _ => null,
        };
    }

    // ---- member lookup ----------------------------------------------------

    // Finds a member by name through base classes and anonymous members.
    private bool Find(DwarfType? type, string name, out uint offset, out ulong memberType, int depth = 0)
    {
        offset = 0; memberType = 0;
        if (type == null || depth > 8) return false;
        foreach (var m in type.Members)
        {
            if (m.Name == name)
            {
                offset = (uint)m.Offset; memberType = m.TypeOffset;
                return true;
            }
        }
        foreach (var m in type.Members)
        {
            if (m.Name.Length == 0 && Find(_info.TypeOf(m.TypeOffset), name, out var inner, out memberType, depth + 1))
            {
                offset = (uint)m.Offset + inner;
                return true;
            }
        }
        return false;
    }

    // Follows a chain of member names ("__tree_", "__size_").
    private bool Path(DwarfType type, out uint offset, out ulong memberType, params string[] names)
    {
        offset = 0; memberType = 0;
        DwarfType? current = type;
        foreach (var name in names)
        {
            if (!Find(current, name, out var step, out memberType)) return false;
            offset += step;
            current = _info.TypeOf(memberType);
        }
        return true;
    }

    private uint AlignOf(ulong typeOffset, int depth = 0)
    {
        var type = _info.TypeOf(typeOffset);
        if (type == null || depth > 8) return 4;
        if (type.IsPointer) return 4;
        if (type.IsArray) return AlignOf(type.ReferentOffset, depth + 1);
        if (type.IsStruct)
        {
            uint align = 1;
            foreach (var m in type.Members) align = Math.Max(align, AlignOf(m.TypeOffset, depth + 1));
            return align;
        }
        return (uint)Math.Clamp(_info.SizeOf(type), 1, 8);
    }

    private static uint Align(uint value, uint alignment) => (value + alignment - 1) / alignment * alignment;

    // ---- text -------------------------------------------------------------

    private int CharSize(ulong typeOffset)
    {
        var type = _info.TypeOf(typeOffset);
        return type?.Name switch
        {
            "char" or "signed char" or "unsigned char" or "char8_t" => 1,
            "wchar_t" or "char16_t" => 2,
            _ => 0,
        };
    }

    // Quoted text from kit memory, stopping at the length given or at a terminator.
    private static string? ReadText(KitMemoryAccess memory, uint address, int charSize, uint length, bool stopAtZero)
    {
        var text = new StringBuilder("\"");
        uint shown = Math.Min(length, MaxText);
        // One request for the lot; byte by byte when that runs into memory that can't be read,
        // as text ending just before an unmapped page can.
        var block = shown == 0 ? null : memory.ReadBlock?.Invoke((nuint)address, (int)shown * charSize);
        for (uint i = 0; i < shown; i++)
        {
            int code = 0;
            for (int b = 0; b < charSize; b++)
            {
                uint at = i * (uint)charSize + (uint)b;
                var value = block != null ? block[at] : memory.ReadByte((nuint)(address + at));
                if (value is null) return null;
                code |= value.Value << (8 * b);
            }
            if (code == 0 && stopAtZero) return text.Append('"').ToString();
            text.Append(code switch
            {
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\0' => "\\0",
                _ => ((char)code).ToString(),
            });
        }
        return text.Append(length > shown ? "...\"" : "\"").ToString();
    }

    private View? StringView(DwarfType type, uint address, KitMemoryAccess memory)
    {
        if (!Path(type, out var rep, out var repType, "__rep_")) return null;
        var union = _info.TypeOf(repType);
        if (union == null
            || !Path(union, out var shortData, out var shortType, "__s", "__data_")
            || !Path(union, out var longData, out _, "__l", "__data_")
            || !Path(union, out var longSize, out _, "__l", "__size_"))
            return null;

        var shortArray = _info.TypeOf(shortType);
        int charSize = shortArray == null ? 0 : CharSize(shortArray.ReferentOffset);
        if (charSize == 0) return null;

        // The low bit of the first byte says which form; a short string keeps its size beside it.
        var first = memory.ReadByte((nuint)(address + rep));
        if (first is null) return Invalid();
        if ((first.Value & 1) == 0)
        {
            uint size = (uint)(first.Value >> 1);
            if (size >= shortArray!.ArrayCount) return Invalid();
            var text = ReadText(memory, address + rep + shortData, charSize, size, stopAtZero: false);
            return text is null ? Invalid() : Plain(text);
        }

        var length = ReadDword(memory, address + rep + longSize);
        var data = ReadDword(memory, address + rep + longData);
        if (length is null or > MaxCount || data is null or 0) return Invalid();
        var longText = ReadText(memory, data.Value, charSize, length.Value, stopAtZero: false);
        return longText is null ? Invalid() : Plain(longText);
    }

    // ---- sequences ---------------------------------------------------------

    private IEnumerable<Element> Contiguous(ulong elementType, uint begin, uint count)
    {
        uint size = (uint)Math.Max(1, _info.SizeOf(elementType));
        for (uint i = 0; i < Math.Min(count, MaxElements); i++)
            yield return new Element($"[{i}]", elementType, begin + i * size);
    }

    private View? VectorView(DwarfType type, uint address, KitMemoryAccess memory)
    {
        var holder = type;
        uint start = 0;
        if (Find(type, "__layout_", out var layout, out var layoutType) && _info.TypeOf(layoutType) is { } inner)
        {
            holder = inner;
            start = layout;
        }
        if (!Find(holder, "__begin_", out var beginAt, out var beginType)
            || !Find(holder, "__end_", out var endAt, out _)
            || _info.TypeOf(beginType) is not { IsPointer: true } pointer)
            return null;

        var begin = ReadDword(memory, address + start + beginAt);
        var end = ReadDword(memory, address + start + endAt);
        uint size = (uint)Math.Max(1, _info.SizeOf(pointer.ReferentOffset));
        if (begin is null || end is null || end < begin || (end - begin) % size != 0 || (end - begin) / size > MaxCount)
            return Invalid();
        uint count = (end.Value - begin.Value) / size;
        return Sized(count, Contiguous(pointer.ReferentOffset, begin.Value, count));
    }

    private View? BitVectorView(DwarfType type, uint address, KitMemoryAccess memory)
    {
        if (!Find(type, "__begin_", out var beginAt, out _) || !Find(type, "__size_", out var sizeAt, out _))
            return null;
        var begin = ReadDword(memory, address + beginAt);
        var count = ReadDword(memory, address + sizeAt);
        if (begin is null || count is null or > MaxCount) return Invalid();

        IEnumerable<Element> Bits()
        {
            for (uint i = 0; i < Math.Min(count.Value, MaxElements); i++)
            {
                var word = ReadDword(memory, begin.Value + i / 32 * 4);
                var value = word is null ? "<unreadable>" : (word.Value >> (int)(i % 32) & 1) != 0 ? "true" : "false";
                yield return new Element($"[{i}]", 0, 0, value);
            }
        }
        return Sized(count.Value, Bits());
    }

    private View? ArrayView(DwarfType type, uint address)
    {
        if (!Find(type, "__elems_", out var at, out var elementsType)
            || _info.TypeOf(elementsType) is not { IsArray: true } array)
            return null;
        uint count = (uint)Math.Max(0, array.ArrayCount);
        return Sized(count, Contiguous(array.ReferentOffset, address + at, count));
    }

    private View? DequeView(DwarfType type, uint address, KitMemoryAccess memory)
    {
        if (type.TemplateArgs.Count == 0
            || !Path(type, out var mapBegin, out _, "__map_", "__begin_")
            || !Find(type, "__start_", out var startAt, out _)
            || !Find(type, "__size_", out var sizeAt, out _))
            return null;
        ulong elementType = type.TemplateArgs[0];
        uint size = (uint)Math.Max(1, _info.SizeOf(elementType));
        uint block = size < 256 ? 4096 / size : 16;     // libc++'s __deque_block_size

        var map = ReadDword(memory, address + mapBegin);
        var start = ReadDword(memory, address + startAt);
        var count = ReadDword(memory, address + sizeAt);
        if (map is null || start is null || count is null or > MaxCount) return Invalid();

        IEnumerable<Element> Items()
        {
            for (uint i = 0; i < Math.Min(count.Value, MaxElements); i++)
            {
                uint position = start.Value + i;
                var data = ReadDword(memory, map.Value + position / block * 4);
                if (data is null or 0) yield break;
                yield return new Element($"[{i}]", elementType, data.Value + position % block * size);
            }
        }
        return Sized(count.Value, Items());
    }

    private View? ListView(DwarfType type, uint address, KitMemoryAccess memory)
    {
        if (type.TemplateArgs.Count == 0
            || !Find(type, "__end_", out var endAt, out _)
            || !Find(type, "__size_", out var sizeAt, out _))
            return null;
        ulong elementType = type.TemplateArgs[0];
        var count = ReadDword(memory, address + sizeAt);
        var first = ReadDword(memory, address + endAt + 4);     // sentinel: { prev, next }
        if (count is null or > MaxCount || first is null) return Invalid();
        uint valueAt = Align(8, AlignOf(elementType));

        IEnumerable<Element> Items()
        {
            uint node = first.Value;
            for (uint i = 0; i < Math.Min(count.Value, MaxElements) && node != 0; i++)
            {
                yield return new Element($"[{i}]", elementType, node + valueAt);
                node = ReadDword(memory, node + 4) ?? 0;
            }
        }
        return Sized(count.Value, Items());
    }

    private View? ForwardListView(DwarfType type, uint address, KitMemoryAccess memory)
    {
        if (type.TemplateArgs.Count == 0 || !Find(type, "__before_begin_", out var headAt, out _))
            return null;
        ulong elementType = type.TemplateArgs[0];
        var first = ReadDword(memory, address + headAt);
        if (first is null) return Invalid();
        uint valueAt = Align(4, AlignOf(elementType));

        IEnumerable<Element> Items()
        {
            uint node = first.Value;
            for (uint i = 0; i < MaxElements && node != 0; i++)
            {
                yield return new Element($"[{i}]", elementType, node + valueAt);
                node = ReadDword(memory, node) ?? 0;
            }
        }
        // It keeps no size, so there is none to show.
        return new View(first.Value == 0 ? "{ empty }" : "{ ... }", Items(), first.Value != 0);
    }

    // ---- associative containers ---------------------------------------------

    // The element of a set, or a map's key and value, at the address of a node's payload.
    private Element Associative(DwarfType type, bool isMap, uint at, int index, KitMemoryAccess memory,
                                HashSet<string> names, int depth)
    {
        if (!isMap)
            return new Element($"[{index}]", type.TemplateArgs[0], at);

        ulong keyType = type.TemplateArgs[0], valueType = type.TemplateArgs[1];
        var key = Describe(keyType, at, memory, _info.DisplayName(keyType), depth + 1);
        var name = $"[{key}]";
        for (int n = 2; !names.Add(name); n++) name = $"[{key}] #{n}";
        return new Element(name, valueType, at + Align((uint)_info.SizeOf(keyType), AlignOf(valueType)));
    }

    private uint PayloadAlign(DwarfType type, bool isMap) =>
        isMap ? Math.Max(AlignOf(type.TemplateArgs[0]), AlignOf(type.TemplateArgs[1])) : AlignOf(type.TemplateArgs[0]);

    private View? TreeView(DwarfType type, uint address, KitMemoryAccess memory, bool isMap, int depth)
    {
        if (type.TemplateArgs.Count < (isMap ? 2 : 1)
            || !Path(type, out var beginAt, out _, "__tree_", "__begin_node_")
            || !Path(type, out var sizeAt, out _, "__tree_", "__size_"))
            return null;
        var begin = ReadDword(memory, address + beginAt);
        var count = ReadDword(memory, address + sizeAt);
        if (begin is null || count is null or > MaxCount) return Invalid();
        uint valueAt = Align(13, PayloadAlign(type, isMap));    // left, right, parent, colour

        // In order: the right subtree's leftmost node, else up until coming from a left child.
        uint Next(uint node)
        {
            var right = ReadDword(memory, node + 4) ?? 0;
            if (right != 0)
            {
                node = right;
                for (int i = 0; i < 64 && (ReadDword(memory, node) ?? 0) is var left and not 0; i++) node = left;
                return node;
            }
            for (int i = 0; i < 64; i++)
            {
                var parent = ReadDword(memory, node + 8) ?? 0;
                if (parent == 0 || (ReadDword(memory, parent) ?? 0) == node) return parent;
                node = parent;
            }
            return 0;
        }

        IEnumerable<Element> Items()
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            uint node = begin.Value;
            for (int i = 0; i < Math.Min(count.Value, MaxElements) && node != 0; i++)
            {
                yield return Associative(type, isMap, node + valueAt, i, memory, names, depth);
                node = Next(node);
            }
        }
        return Sized(count.Value, Items());
    }

    private View? HashView(DwarfType type, uint address, KitMemoryAccess memory, bool isMap, int depth)
    {
        if (type.TemplateArgs.Count < (isMap ? 2 : 1)
            || !Path(type, out var headAt, out _, "__table_", "__first_node_", "__next_")
            || !Path(type, out var sizeAt, out _, "__table_", "__size_"))
            return null;
        var first = ReadDword(memory, address + headAt);
        var count = ReadDword(memory, address + sizeAt);
        if (first is null || count is null or > MaxCount) return Invalid();
        uint valueAt = Align(8, PayloadAlign(type, isMap));     // next, hash

        IEnumerable<Element> Items()
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            uint node = first.Value;
            for (int i = 0; i < Math.Min(count.Value, MaxElements) && node != 0; i++)
            {
                yield return Associative(type, isMap, node + valueAt, i, memory, names, depth);
                node = ReadDword(memory, node) ?? 0;
            }
        }
        return Sized(count.Value, Items());
    }

    // ---- pairs and smart pointers ---------------------------------------------

    private View? PairView(DwarfType type, uint address, KitMemoryAccess memory, int depth)
    {
        if (!Find(type, "first", out var firstAt, out var firstType)
            || !Find(type, "second", out var secondAt, out var secondType))
            return null;
        var first = Describe(firstType, address + firstAt, memory, _info.DisplayName(firstType), depth + 1);
        var second = Describe(secondType, address + secondAt, memory, _info.DisplayName(secondType), depth + 1);
        return new View($"({first}, {second})",
            [new Element("first", firstType, address + firstAt), new Element("second", secondType, address + secondAt)],
            true);
    }

    private View? PointerView(DwarfType type, uint address, KitMemoryAccess memory, int depth)
    {
        if (!Find(type, "__ptr_", out var at, out var pointerType)
            || _info.TypeOf(pointerType) is not { IsPointer: true } pointer)
            return null;
        var target = ReadDword(memory, address + at);
        if (target is null) return Invalid();
        if (target.Value == 0) return Plain("empty");

        // The member is declared through an alias ("element_type"); name the type itself.
        ulong referent = _info.TypeOf(pointer.ReferentOffset)?.Offset ?? pointer.ReferentOffset;
        var value = Describe(referent, target.Value, memory, _info.DisplayName(referent), depth + 1);
        return new View($"0x{target.Value:x8} {{ {value} }}",
            [new Element("*", referent, target.Value)], true);
    }
}
