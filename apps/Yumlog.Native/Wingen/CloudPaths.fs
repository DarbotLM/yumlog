namespace Wingen.Image

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles

module internal CloudPaths =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private AttributeTagInfo =
        val mutable Attributes: uint32
        val mutable ReparseTag: uint32

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)>]
    extern SafeFileHandle private CreateFileW(
        string path,
        uint32 access,
        uint32 share,
        nativeint security,
        uint32 disposition,
        uint32 flags,
        nativeint template)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private GetFileInformationByHandleEx(
        SafeFileHandle handle,
        int informationClass,
        AttributeTagInfo& information,
        uint32 size)

    let IsResidentCloudDirectory(path: string, attributes: FileAttributes) =
        let unavailable = 0x1000u ||| 0x40000u ||| 0x400000u
        if (uint32 attributes &&& unavailable) <> 0u || not (attributes.HasFlag(FileAttributes.Directory)) then
            false
        else
            use handle = CreateFileW(path, 0x80u, 7u, IntPtr.Zero, 3u, 0x02200000u, IntPtr.Zero)
            if handle.IsInvalid then
                raise (Win32Exception(Marshal.GetLastWin32Error()))
            let mutable information = Unchecked.defaultof<AttributeTagInfo>
            if not (GetFileInformationByHandleEx(handle, 9, &information, 8u)) then
                raise (Win32Exception(Marshal.GetLastWin32Error()))
            (information.ReparseTag &&& 0xFFFF0FFFu) = 0x9000001Au
