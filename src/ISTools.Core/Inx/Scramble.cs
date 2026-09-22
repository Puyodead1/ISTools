namespace ISTools.Core.Inx;

/// <summary>
/// Some compiled InstallScript files (.inx) are scrambled. The transform is a
/// per-byte XOR with 0xF1, a double right-rotation, and a position-dependent
/// subtraction. Plaintext files begin with a recognizable magic ("aLuZ"/"kUtZ").
/// </summary>
public static class Scramble
{
    public const byte Key = 0xF1;

    private static byte Ror2(byte v) => (byte)((v >> 2) | (v << 6));
    private static byte Rol2(byte v) => (byte)((v << 2) | (v >> 6));

    /// <summary>Decode a scrambled buffer in place, returning it for convenience.</summary>
    public static byte[] Descramble(byte[] data)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)(Ror2((byte)(Key ^ data[i])) - (i % 0x47));
        return data;
    }

    /// <summary>Inverse of <see cref="Descramble"/>.</summary>
    public static byte[] Enscramble(byte[] data)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)(Key ^ Rol2((byte)(data[i] + (i % 0x47))));
        return data;
    }

    private static bool HasMagic(byte[] d) =>
        d.Length >= 4 && (
            (d[0] == 'a' && d[1] == 'L' && d[2] == 'u' && d[3] == 'Z') ||
            (d[0] == 'k' && d[1] == 'U' && d[2] == 't' && d[3] == 'Z'));

    /// <summary>
    /// Returns a plaintext buffer. If the input is already plaintext it is returned
    /// unchanged; if it is scrambled it is descrambled into a fresh buffer.
    /// <paramref name="wasScrambled"/> reports which path was taken.
    /// </summary>
    public static byte[] EnsurePlain(byte[] data, out bool wasScrambled)
    {
        if (HasMagic(data)) { wasScrambled = false; return data; }
        var copy = Descramble((byte[])data.Clone());
        if (HasMagic(copy)) { wasScrambled = true; return copy; }
        throw new InvalidDataException("Not an InstallShield .inx script (no aLuZ/kUtZ magic, scrambled or not).");
    }
}
