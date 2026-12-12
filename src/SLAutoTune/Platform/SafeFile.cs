using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SLAutoTune.Platform;

/// <summary>
/// Rewrites a file in place through one handle that is checked first: no link (symbolic link, junction or a second hard
/// link) and the file at exactly the expected path (no junction in a folder on the way). Game priority's task runs as
/// SYSTEM and writes the game's boot.config, in a folder the user can change: these checks keep it to that one file.
/// </summary>
public static unsafe class SafeFile
{
    private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, FILE_SHARE_READ = 1, OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000, FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_REPARSE_POINT = 0x400;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    // BY_HANDLE_FILE_INFORMATION; its FILETIMEs as pairs of DWORDs (4-byte aligned, 52 bytes).
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint size, uint flags);

    /// <summary>
    /// Reads <paramref name="path"/>, passes its bytes to <paramref name="transform"/> and writes back what it returns
    /// (null: nothing to write). Null when done, else why it was not (nothing written then).
    /// </summary>
    /// <param name="retry">The file could not be opened (in use, read-only...): worth another try later.</param>
    public static string? Rewrite(string path, Func<byte[], byte[]?> transform, out bool written, out bool retry)
    {
        written = false;
        retry = false;
        using var handle = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            retry = true;
            return "it cannot be opened: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
        }
        if (!GetFileInformationByHandle(handle, out var info)) return "its attributes cannot be read";
        if ((info.Attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0) return "it is a link to another file";
        if ((info.Attributes & FILE_ATTRIBUTE_DIRECTORY) != 0) return "it is a folder";
        if (info.Links != 1) return "it has other hard links";
        char* buf = stackalloc char[1024];
        uint n = GetFinalPathNameByHandleW(handle, buf, 1024, 0);
        if (n == 0 || n >= 1024) return "where it is cannot be read";
        string final = new(buf, 0, (int)n);
        if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) final = @"\\" + final[8..];
        else if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final[4..];
        if (!string.Equals(Path.GetFullPath(final), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            return $"it leads to {final}";
        using var stream = new FileStream(handle, FileAccess.ReadWrite);
        if (stream.Length > 1 << 20) return "it is too large for a boot.config";
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        var after = transform(bytes);
        if (after == null) return null;
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(after);
        stream.Flush(flushToDisk: true);
        written = true;
        return null;
    }
}
