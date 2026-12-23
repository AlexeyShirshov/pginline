using System.Reflection;
using System.Runtime.InteropServices;
using PgInline.Interop;
using Xunit;

namespace PgInline.Tests;

/// <summary>#88 S2 handle plumbing: default handle is the pre-existing
/// single-session behavior; a nonzero handle is rejected at the managed
/// boundary before any native call. No engine is started here.</summary>
public sealed class SessionHandleTests
{
    [Fact]
    public void Default_IsZeroAndEqualToRawZero()
    {
        Assert.Equal(0ul, SessionHandle.Default.Value);
        Assert.True(SessionHandle.Default.IsDefault);
        Assert.Equal(SessionHandle.Default, SessionHandle.FromRawValue(0));
        Assert.Equal(SessionHandle.Default.GetHashCode(), SessionHandle.FromRawValue(0).GetHashCode());
    }

    [Fact]
    public void Default_MarshalsAsSingleUlong()
    {
        Assert.Equal(8, Marshal.SizeOf<SessionHandle>());
        Assert.Equal(8, Marshal.SizeOf<ulong>());
    }

    [Theory]
    [InlineData(1ul)]
    [InlineData(42ul)]
    [InlineData(ulong.MaxValue)]
    public void NonDefault_ValidateSupportedThrowsNotSupported(ulong raw)
    {
        var handle = SessionHandle.FromRawValue(raw);
        Assert.False(handle.IsDefault);
        Assert.NotEqual(SessionHandle.Default, handle);
        Assert.Throws<NotSupportedException>(() => handle.ValidateSupported());
    }

    [Fact]
    public void Default_ValidateSupportedPasses()
    {
        SessionHandle.Default.ValidateSupported();
    }

    [Fact]
    public void CommandControl_NonDefaultSessionRejectedAtConstruction()
    {
        // Rejection happens before any token registration can publish a
        // native cancel, so the default session can never receive it.
        Assert.Throws<NotSupportedException>(() =>
            new CommandControl(1, new PgCommandOptions(), session: SessionHandle.FromRawValue(9)));
    }

    [Fact]
    public void CommandControl_DefaultSessionConstructsAndDisposes()
    {
        using var control = new CommandControl(1, new PgCommandOptions(), session: SessionHandle.Default);
    }

    [Theory]
    [InlineData("Open")]
    [InlineData("Exchange")]
    [InlineData("ExchangeControlled")]
    [InlineData("ExchangeBatch")]
    [InlineData("ExchangeStream")]
    [InlineData("Copy")]
    [InlineData("Cancel")]
    [InlineData("Close")]
    public void NativeMethods_HandleBearingMethodsTakeSessionHandleFirst(string methodName)
    {
        var method = typeof(NativeMethods).GetMethod(methodName,
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var first = method!.GetParameters()[0];
        Assert.Equal("sessionHandle", first.Name);
        Assert.Equal(typeof(ulong), first.ParameterType);
    }

    [Theory]
    [InlineData("AbiVersion")]
    [InlineData("BufferSize")]
    [InlineData("Free")]
    [InlineData("SyncDirectory")]
    [InlineData("PrepareSeed")]
    public void NativeMethods_EngineGlobalMethodsKeepOriginalFirstParameter(string methodName)
    {
        // The five non-handle-bearing inventory functions are untouched:
        // they stay engine-global/pre-engine metadata and ownership calls.
        var method = typeof(NativeMethods).GetMethod(methodName,
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var parameters = method!.GetParameters();
        Assert.All(parameters, p => Assert.NotEqual("sessionHandle", p.Name));
    }

    [Fact]
    public void DefaultHandle_DoesNotEnterWireRequestBytes()
    {
        // Independently constructed simple-query frame: 'Q', BE32 length-1,
        // SQL, NUL. The handle is an interop argument, never wire bytes, so
        // the default path produces exactly the pre-S2 packet.
        byte[] expected =
        [
            (byte)'Q', 0, 0, 0, 13,
            ..System.Text.Encoding.ASCII.GetBytes("SELECT 1"),
            0,
        ];
        Assert.Equal(expected, WireRequest.Simple("SELECT 1"));
        Assert.Equal(0ul, SessionHandle.Default.Value);
    }

    [Fact]
    public void ManagedAbiPin_IsNine()
    {
        // Synced in the same candidate with pginline.h PGINLINE_ABI_VERSION,
        // the smoke abi-probe pins and the runtime-manifest generators.
        Assert.Equal(9u, RuntimePackage.Abi);
    }

    [Fact]
    public void NoPublicSessionSurface()
    {
        Assert.False(typeof(SessionHandle).IsPublic);
        Assert.False(typeof(SessionHandle).IsVisible);
        Assert.Null(Type.GetType("PgInline.PgInlineSession, PgInline", throwOnError: false));
        // Legacy Open entry point keeps its exact public signature. Select by
        // parameter types: the consumer-extension Open overload (issue #91)
        // makes the bare-name lookup ambiguous after the base merge.
        var open = typeof(PgInline).GetMethod("Open", BindingFlags.Public | BindingFlags.Static,
            binder: null, types: [typeof(string), typeof(string)], modifiers: null);
        Assert.NotNull(open);
        Assert.Equal([typeof(string), typeof(string)], open!.GetParameters().Select(p => p.ParameterType));
    }
}
