using PgInline.Interop;

namespace PgInline;

/// <summary>Provides information about the loaded native PgInline library.</summary>
public static class PgInlineRuntime
{
    /// <summary>Returns the native ABI version. This does not initialize PostgreSQL.</summary>
    public static uint AbiVersion => NativeMethods.AbiVersion();

    /// <summary>Returns the supported runtime identifier for the current process.
    /// Throws on unsupported OS, architecture or libc. Does not open an engine.</summary>
    public static string RuntimeIdentifier => RuntimePackage.CurrentRid;
}
