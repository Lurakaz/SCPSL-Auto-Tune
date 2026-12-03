using System.Buffers.Binary;
using System.Text;
using SLAutoTune.Core.Model;

namespace SLAutoTune.Core.Util;

/// <summary>
/// Parses the raw SMBIOS table (GetSystemFirmwareTable('RSMB')) for Type 17 memory devices. This is the
/// data behind Win32_PhysicalMemory (Speed, ConfiguredClockSpeed, PartNumber...).
/// </summary>
public static class Smbios
{
    /// <summary>Parses an RSMB buffer (8-byte RawSMBIOSData header followed by the table).</summary>
    public static List<MemoryModule> ParseMemoryFromRsmb(byte[] rsmb)
    {
        if (rsmb.Length < 8) return new List<MemoryModule>();
        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(rsmb.AsSpan(4, 4));
        len = Math.Min(len, rsmb.Length - 8);
        return ParseMemory(rsmb.AsSpan(8, len));
    }

    public static List<MemoryModule> ParseMemory(ReadOnlySpan<byte> table)
    {
        var result = new List<MemoryModule>();
        int pos = 0;
        while (pos + 4 <= table.Length)
        {
            byte type = table[pos];
            byte flen = table[pos + 1];
            if (flen < 4 || pos + flen > table.Length) break;
            var formatted = table.Slice(pos, flen);

            // String set: NUL-terminated strings ending with a double NUL.
            int strStart = pos + flen;
            var strings = new List<string>();
            int p = strStart;
            if (p + 1 < table.Length && table[p] == 0 && table[p + 1] == 0)
            {
                p += 2;
            }
            else
            {
                while (p < table.Length)
                {
                    int e = p;
                    while (e < table.Length && table[e] != 0) e++;
                    strings.Add(Encoding.ASCII.GetString(table[p..e]).Trim());
                    p = e + 1;
                    if (p < table.Length && table[p] == 0) { p++; break; }
                }
            }

            if (type == 17)
            {
                var m = ParseType17(formatted, strings);
                if (m != null) result.Add(m);
            }
            if (type == 127) break; // end of table
            pos = p;
        }
        return result;
    }

    private static string Str(List<string> strings, byte idx) => idx >= 1 && idx <= strings.Count ? strings[idx - 1] : "";

    private static MemoryModule? ParseType17(ReadOnlySpan<byte> f, List<string> strings)
    {
        if (f.Length < 0x15) return null;
        ushort size = BinaryPrimitives.ReadUInt16LittleEndian(f.Slice(0x0C, 2));
        if (size == 0 || size == 0xFFFF) return null; // empty slot / unknown
        long sizeMB;
        if (size == 0x7FFF && f.Length >= 0x20)
            sizeMB = BinaryPrimitives.ReadUInt32LittleEndian(f.Slice(0x1C, 4)) & 0x7FFFFFFF;
        else if ((size & 0x8000) != 0)
            sizeMB = (size & 0x7FFF) / 1024; // KB units
        else
            sizeMB = size;

        string locator = Str(strings, f[0x10]);
        byte memType = f[0x12];
        int speed = f.Length >= 0x17 ? BinaryPrimitives.ReadUInt16LittleEndian(f.Slice(0x15, 2)) : 0;
        if (speed == 0xFFFF && f.Length >= 0x58) speed = (int)BinaryPrimitives.ReadUInt32LittleEndian(f.Slice(0x54, 4));
        string manufacturer = f.Length > 0x17 ? Str(strings, f[0x17]) : "";
        string part = f.Length > 0x1A ? Str(strings, f[0x1A]) : "";
        int configured = f.Length >= 0x22 ? BinaryPrimitives.ReadUInt16LittleEndian(f.Slice(0x20, 2)) : 0;
        if (configured == 0xFFFF && f.Length >= 0x5C) configured = (int)BinaryPrimitives.ReadUInt32LittleEndian(f.Slice(0x58, 4));

        return new MemoryModule
        {
            Locator = locator,
            Manufacturer = manufacturer,
            PartNumber = part,
            SizeMB = sizeMB,
            RatedSpeed = speed,
            ConfiguredSpeed = configured > 0 ? configured : speed,
            Type = MemoryTypeName(memType),
        };
    }

    public static string MemoryTypeName(byte t) => t switch
    {
        0x12 => "DDR",
        0x13 => "DDR2",
        0x18 => "DDR3",
        0x1A => "DDR4",
        0x1B => "LPDDR",
        0x1C => "LPDDR2",
        0x1D => "LPDDR3",
        0x1E => "LPDDR4",
        0x22 => "DDR5",
        0x23 => "LPDDR5",
        _ => "",
    };
}
