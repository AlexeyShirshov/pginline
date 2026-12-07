using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PgInline.Interop;

internal static partial class NativeMethods
{
    internal const string LibraryName = "pginline";

    static NativeMethods()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly,
            static (name, _, _) =>
            {
                if (name != LibraryName)
                    return IntPtr.Zero;

                var path = Environment.GetEnvironmentVariable("PGINLINE_NATIVE_PATH");
                return string.IsNullOrEmpty(path) ? IntPtr.Zero : NativeLibrary.Load(path);
            });
    }

    [LibraryImport(LibraryName, EntryPoint = "pginline_abi_version")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial uint AbiVersion();
}
