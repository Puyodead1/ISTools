using System.Buffers.Binary;
using System.Text;

namespace ISTools.Core.IO;

/// <summary>Little-endian cursor over a byte array with bounds-checked reads.</summary>
public sealed class ByteReader
{
    public ByteReader(byte[] data, int position = 0)
    {
        Data = data;
        Position = position;
    }

    public byte[] Data { get; }
    public int Position { get; set; }

    void Need(int count)
    {
        if (Position < 0 || count < 0 || count > Data.Length - Position)
            throw new InvalidDataException(
                $"Read of {count} byte(s) at 0x{Position:X} runs past the end of the data (0x{Data.Length:X} bytes).");
    }

    public byte U8()
    {
        Need(1);
        return Data[Position++];
    }

    public ushort U16()
    {
        Need(2);
        var v = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(Position));
        Position += 2;
        return v;
    }

    public short I16() => unchecked((short)U16());

    public uint U32()
    {
        Need(4);
        var v = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Position));
        Position += 4;
        return v;
    }

    public int I32() => unchecked((int)U32());

    public ulong U64()
    {
        Need(8);
        var v = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(Position));
        Position += 8;
        return v;
    }

    public byte[] Bytes(int count)
    {
        Need(count);
        var v = Data.AsSpan(Position, count).ToArray();
        Position += count;
        return v;
    }

    public void Skip(int count)
    {
        Need(count);
        Position += count;
    }

    /// <summary>Reads a u16 length-prefixed string. Latin-1 maps every byte to one char, so it round-trips exactly.</summary>
    public string InsString()
    {
        int length = U16();
        Need(length);
        var s = Encoding.Latin1.GetString(Data, Position, length);
        Position += length;
        return s;
    }
}

/// <summary>Little-endian growable writer with back-patching.</summary>
public sealed class ByteWriter
{
    readonly MemoryStream _stream = new();

    public int Position => checked((int)_stream.Position);

    public void U8(byte v) => _stream.WriteByte(v);

    public void U16(ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        _stream.Write(b);
    }

    public void I16(short v) => U16(unchecked((ushort)v));

    public void U32(uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        _stream.Write(b);
    }

    public void I32(int v) => U32(unchecked((uint)v));

    public void Bytes(ReadOnlySpan<byte> v) => _stream.Write(v);

    /// <summary>Writes a u16 length-prefixed single-byte string (the inverse of <see cref="ByteReader.InsString"/>).</summary>
    public void InsString(string s)
    {
        if (s.Length > ushort.MaxValue)
            throw new InvalidDataException($"String of {s.Length} characters exceeds the 65535 limit.");
        foreach (var c in s)
        {
            if (c > 0xFF)
                throw new InvalidDataException(
                    $"Character U+{(int)c:X4} in \"{s}\" cannot be stored in a single-byte script string.");
        }
        U16((ushort)s.Length);
        Bytes(Encoding.Latin1.GetBytes(s));
    }

    public void PatchU32(int offset, uint v) =>
        BinaryPrimitives.WriteUInt32LittleEndian(_stream.GetBuffer().AsSpan(offset, 4), v);

    public void PatchI32(int offset, int v) => PatchU32(offset, unchecked((uint)v));

    public byte[] ToArray() => _stream.ToArray();
}
