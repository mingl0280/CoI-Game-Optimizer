using System;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CoISimProfiler;

internal static class ResidentLibrary
{
    // Static delegates in FluxResident are process scoped. Keep one loader
    // reference for their entire lifetime. Worlds own and dispose their own
    // native handles and callbacks separately.
    private static IntPtr module;
    private static string? source;
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr LoadLibraryExW(string name,IntPtr file,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr GetProcAddress(IntPtr handle,string name);

    internal static void Open(string root)
    {
        string path=Path.GetFullPath(Path.Combine(root,"native","FluxLive.dll"));
        if(IntPtr.Size!=8 || !File.Exists(path)) throw new InvalidOperationException(path);
        if(module!=IntPtr.Zero)
        {
            if(!StringComparer.OrdinalIgnoreCase.Equals(source,path))
                throw new InvalidOperationException("Network binary changed");
            return;
        }
        module=LoadLibraryExW(path,IntPtr.Zero,0x800);
        if(module==IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        source=path;
        foreach(string export in new[]{"fr_create","fr_free","fr_begin","fr_advance","fr_receive","fr_gate","fr_error"})
            Require(export);
    }
    internal static IntPtr Require(string export)
    {
        var ptr=GetProcAddress(module,export);
        if(ptr==IntPtr.Zero) throw new EntryPointNotFoundException(export);
        return ptr;
    }
    internal static T Bind<T>(string name) where T:Delegate
    {
        Open(UnifiedDispatch.ModPath);
        return Marshal.GetDelegateForFunctionPointer<T>(Require(name));
    }
}
