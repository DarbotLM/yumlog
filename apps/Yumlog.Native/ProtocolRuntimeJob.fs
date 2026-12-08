namespace Yumlog.Native

open System
open System.ComponentModel
open System.Diagnostics
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles

module private ProtocolJobNative =
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern SafeFileHandle CreateJobObjectW(nativeint attributes, nativeint name)
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool SetInformationJobObject(SafeFileHandle job, uint32 informationClass, nativeint information, uint32 length)
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle childProcess)

type internal ProtocolRuntimeJob() =
    let handle = ProtocolJobNative.CreateJobObjectW(0n, 0n)
    do
        if handle.IsInvalid then
            let error = Win32Exception(Marshal.GetLastWin32Error())
            handle.Dispose()
            raise error
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION: kill all children when the owner closes.
        let size = if IntPtr.Size = 8 then 144 else 112
        let information = Marshal.AllocHGlobal size
        try
            try
                Marshal.Copy(Array.zeroCreate<byte> size, 0, information, size)
                Marshal.WriteInt32(information, 16, 0x2000)
                if not (ProtocolJobNative.SetInformationJobObject(handle, 9u, information, uint32 size)) then
                    raise (Win32Exception(Marshal.GetLastWin32Error()))
            with _ ->
                handle.Dispose()
                reraise()
        finally Marshal.FreeHGlobal information
    member _.Assign(childProcess: Process) =
        if not (ProtocolJobNative.AssignProcessToJobObject(handle, childProcess.SafeHandle)) then
            raise (Win32Exception(Marshal.GetLastWin32Error()))
    interface IDisposable with
        member _.Dispose() = handle.Dispose()
