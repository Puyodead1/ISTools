using System.Text;

namespace ISTools.Core.Inx;

/// <summary>Little-endian cursor reader over an in-memory buffer.</summary>
public sealed class BinReader(byte[] data, int offset = 0)
{
    private readonly byte[] _d = data;
    public int Offset { get; set; } = offset;
    public int Length => _d.Length;
    public byte[] Buffer => _d;

    public byte U8() => _d[Offset++];
    public byte PeekU8() => _d[Offset];
    public ushort U16() { var v = (ushort)(_d[Offset] | _d[Offset + 1] << 8); Offset += 2; return v; }
    public short I16() => (short)U16();
    public uint U32() { var v = (uint)(_d[Offset] | _d[Offset + 1] << 8 | _d[Offset + 2] << 16 | _d[Offset + 3] << 24); Offset += 4; return v; }
    public int I32() => (int)U32();

    public byte[] Bytes(int n) { var b = new byte[n]; Array.Copy(_d, Offset, b, 0, n); Offset += n; return b; }

    /// <summary>InstallShield string: u16 length then that many raw bytes (Latin1).</summary>
    public string InsString()
    {
        int n = U16();
        var s = Encoding.Latin1.GetString(_d, Offset, n);
        Offset += n;
        return s;
    }
}

/// <summary>Little-endian growable writer.</summary>
public sealed class BinWriter
{
    private readonly List<byte> _b = new(1 << 16);
    public int Offset => _b.Count;

    public void U8(int v) => _b.Add((byte)v);
    public void U16(int v) { _b.Add((byte)v); _b.Add((byte)(v >> 8)); }
    public void I16(short v) => U16((ushort)v);
    public void U32(uint v) { _b.Add((byte)v); _b.Add((byte)(v >> 8)); _b.Add((byte)(v >> 16)); _b.Add((byte)(v >> 24)); }
    public void I32(int v) => U32((uint)v);
    public void Raw(byte[] b) => _b.AddRange(b);

    public void InsString(string s)
    {
        var raw = Encoding.Latin1.GetBytes(s);
        U16(raw.Length);
        _b.AddRange(raw);
    }

    /// <summary>Overwrite 4 little-endian bytes at an already-written position (for backpatching offsets).</summary>
    public void PatchU32(int at, uint v)
    {
        _b[at] = (byte)v; _b[at + 1] = (byte)(v >> 8); _b[at + 2] = (byte)(v >> 16); _b[at + 3] = (byte)(v >> 24);
    }

    public byte[] ToArray() => _b.ToArray();
}
