namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// CRC32 checksum implementation for packet validation.
/// Implements Requirements 8.5-8.7
/// </summary>
public static class Crc32
{
    private static readonly uint[] _table;

    static Crc32()
    {
        // Initialize CRC32 lookup table (IEEE 802.3 polynomial)
        _table = new uint[256];
        const uint polynomial = 0xEDB88320;

        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int j = 8; j > 0; j--)
            {
                if ((crc & 1) == 1)
                {
                    crc = (crc >> 1) ^ polynomial;
                }
                else
                {
                    crc >>= 1;
                }
            }
            _table[i] = crc;
        }
    }

    /// <summary>
    /// Computes CRC32 checksum for the given data.
    /// </summary>
    /// <param name="data">Data to compute checksum for</param>
    /// <param name="offset">Starting offset in data</param>
    /// <param name="length">Length of data to process</param>
    /// <returns>CRC32 checksum</returns>
    public static uint Compute(byte[] data, int offset = 0, int length = -1)
    {
        if (data == null || data.Length == 0)
            return 0;

        if (length < 0)
            length = data.Length - offset;

        uint crc = 0xFFFFFFFF;
        int end = offset + length;

        for (int i = offset; i < end; i++)
        {
            crc = (crc >> 8) ^ _table[(crc ^ data[i]) & 0xFF];
        }

        return ~crc;
    }
}
