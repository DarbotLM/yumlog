using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wingen.Image;

internal static class CloudPaths
{
    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public uint Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out AttributeTagInfo information, uint size);

    internal static bool IsResidentCloudDirectory(string path, FileAttributes attributes)
    {
        const uint unavailable = 0x1000 | 0x40000 | 0x400000;
        if (((uint)attributes & unavailable) != 0 || !attributes.HasFlag(FileAttributes.Directory)) return false;
        // Inspect the reparse tag itself, without following a link or recalling cloud data.
        using var handle = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!GetFileInformationByHandleEx(handle, 9, out var information, 8))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return (information.ReparseTag & 0xFFFF0FFF) == 0x9000001A;
    }
}
