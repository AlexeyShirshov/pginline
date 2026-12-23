using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PgInline.Interop;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeBuffer
{
    internal byte* Data;
    internal nuint Length;
}

internal static unsafe partial class NativeMethods
{
    internal const string LibraryName = "pginline";
    private static readonly Lazy<nint> s_library = new(() =>
    {
        string path = RuntimePackage.ResolveNativeLibrary();
        if (OperatingSystem.IsWindows())
            return NativeLibrary.Load(ClusterBootstrapWindows.ExtendedPath(path));
        return NativeLibrary.Load(path);
    });

    static NativeMethods()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly,
            static (name, _, _) =>
            {
                if (name != LibraryName)
                    return IntPtr.Zero;

                return s_library.Value;
            });
    }

    [LibraryImport(LibraryName, EntryPoint = "pginline_abi_version")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial uint AbiVersion();
    [LibraryImport(LibraryName, EntryPoint = "pginline_buffer_size")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial uint BufferSize();

    [LibraryImport(LibraryName, EntryPoint = "pginline_free")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial void Free(byte* data);

    [LibraryImport(LibraryName, EntryPoint = "pginline_sync_directory", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial int SyncDirectory(string path);

    [LibraryImport(LibraryName, EntryPoint = "pginline_prepare_seed", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial int PrepareSeed(string stagingDirectory, out NativeBuffer output);

    [LibraryImport(LibraryName, EntryPoint = "pginline_open", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial int Open(ulong sessionHandle, string dataDirectory, string runtimeDirectory, out NativeBuffer output);

    [LibraryImport(LibraryName, EntryPoint = "pginline_exchange")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial int Exchange(ulong sessionHandle, byte* input, nuint inputLength, out NativeBuffer output);

    [LibraryImport(LibraryName, EntryPoint = "pginline_exchange_controlled")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial int ExchangeControlled(ulong sessionHandle, byte* input, nuint inputLength, ulong requestId, out NativeBuffer output);

    [LibraryImport(LibraryName, EntryPoint = "pginline_exchange_batch")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial int ExchangeBatch(ulong sessionHandle, byte* input, nuint inputLength, ulong requestId, out NativeBuffer output);

    [LibraryImport(LibraryName, EntryPoint = "pginline_exchange_stream")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial int ExchangeStream(ulong sessionHandle, byte* input, nuint inputLength, ulong requestId,
        delegate* unmanaged[Cdecl]<nint, byte*, nuint, int> writer, nint context, out byte ready, out NativeBuffer output);

    [LibraryImport(LibraryName, EntryPoint = "pginline_copy")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial int Copy(ulong sessionHandle, byte* input, nuint inputLength, ulong requestId, int direction,
        uint* types, int typeCount, delegate* unmanaged[Cdecl]<nint, byte*, nuint, int> reader,
        delegate* unmanaged[Cdecl]<nint, byte*, nuint, int> writer, nint context, out byte ready, out NativeBuffer output);

    [LibraryImport(LibraryName, EntryPoint = "pginline_cancel")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial void Cancel(ulong sessionHandle, ulong requestId);

    [LibraryImport(LibraryName, EntryPoint = "pginline_close")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    internal static partial int Close(ulong sessionHandle, out NativeBuffer output);
}
