using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Cpp2Cs.Assets;

static class ScriptFileId
{
    // Unity uses the first little-endian word of MD4, not a security digest.
    public static int For(string space, string name)
    {
        byte[] input = Encoding.UTF8.GetBytes("s\0\0\0" + space + name);
        byte[] blocks = new byte[checked((input.Length + 72) / 64 * 64)];
        input.CopyTo(blocks, 0);
        blocks[input.Length] = 0x80;
        BinaryPrimitives.WriteUInt64LittleEndian(blocks.AsSpan(blocks.Length - 8), (ulong)input.Length * 8);
        uint a = 0x67452301, b = 0xefcdab89, c = 0x98badcfe, d = 0x10325476;
        ReadOnlySpan<int> shifts = [3,7,11,19, 3,5,9,13, 3,9,11,15];
        ReadOnlySpan<int> last = [0,8,4,12,2,10,6,14,1,9,5,13,3,11,7,15];
        for (int offset = 0; offset < blocks.Length; offset += 64)
        {
            uint x = a, y = b, z = c, w = d;
            for (int i = 0; i < 48; i++)
            {
                int j = i % 16;
                int k = i < 16 ? j : i < 32 ? j / 4 + j % 4 * 4 : last[j];
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(blocks.AsSpan(offset + k * 4));
                uint f = i < 16 ? (y & z) | (~y & w) : i < 32 ? ((y & z) | (y & w) | (z & w)) + 0x5a827999u : (y ^ z ^ w) + 0x6ed9eba1u;
                (x, y, z, w) = (w, BitOperations.RotateLeft(x + f + word, shifts[i / 16 * 4 + i % 4]), y, z);
            }
            a += x; b += y; c += z; d += w;
        }
        return (int)a;
    }
}
