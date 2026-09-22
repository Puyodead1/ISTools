namespace ISTools.Core.IO;

/// <summary>
/// The byte-rotation cipher InstallShield uses for obfuscated cab data (key 0xD5)
/// and scrambled .inx scripts (key 0xF1). The seed is a running byte position.
/// </summary>
public static class IsCrypto
{
    public const byte CabKey = 0xD5;
    public const byte ScriptKey = 0xF1;

    public static void Decrypt(Span<byte> buffer, byte key, ref uint seed)
    {
        uint s = seed;
        for (int i = 0; i < buffer.Length; i++, s++)
        {
            int x = buffer[i] ^ key;
            x = ((x >> 2) | (x << 6)) & 0xFF;
            buffer[i] = (byte)(x - (int)(s % 0x47));
        }
        seed = s;
    }

    public static void Encrypt(Span<byte> buffer, byte key, ref uint seed)
    {
        uint s = seed;
        for (int i = 0; i < buffer.Length; i++, s++)
        {
            int x = (buffer[i] + (int)(s % 0x47)) & 0xFF;
            x = ((x << 2) | (x >> 6)) & 0xFF;
            buffer[i] = (byte)(x ^ key);
        }
        seed = s;
    }
}
