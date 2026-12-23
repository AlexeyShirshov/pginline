using PgInline.Interop;
using Xunit;

namespace PgInline.Tests;

/// <summary>#88 S4 pool state-map: allocation, bound, exhaustion and
/// unknown/released rejection without any live socket or engine. The
/// native bridge map mirrors these semantics for the gated prototype;
/// no public session surface exists yet (S5).</summary>
public sealed class SessionPoolTests
{
    [Fact]
    public void Bound_DerivesUsableFiveFromMaxMinusReserved()
    {
        Assert.Equal(8, SessionPool.MaxConnections);
        Assert.Equal(3, SessionPool.ReservedConnections);
        Assert.Equal(5, SessionPool.UsableBound);
    }

    [Fact]
    public void Allocate_ReturnsDistinctNonDefaultHandles()
    {
        var pool = new SessionPool();
        var handles = new[]
        {
            pool.Allocate(), pool.Allocate(), pool.Allocate(), pool.Allocate(),
        };

        Assert.All(handles, h => Assert.False(h.IsDefault));
        Assert.Equal(4, handles.Select(h => h.Value).Distinct().Count());
        Assert.All(handles, h => Assert.True(pool.IsAllocated(h)));
        Assert.Equal(4, pool.AllocatedCount);
    }

    [Fact]
    public void Allocate_BeyondUsableBoundThrowsExhausted()
    {
        var pool = new SessionPool();
        for (int i = 0; i < SessionPool.UsableBound - 1; i++)
            pool.Allocate();

        // Four nonzero handles plus the always-taken default slot reach
        // the usable bound of 5; the next allocation is an explicit
        // reject, never growth or reuse of a foreign connection.
        Assert.Throws<InvalidOperationException>(() => pool.Allocate());
        Assert.Equal(SessionPool.UsableBound - 1, pool.AllocatedCount);
    }

    [Fact]
    public void Release_FreesCapacityButHandleIsNeverReused()
    {
        var pool = new SessionPool();
        var freed = pool.Allocate();
        pool.Release(freed);

        Assert.False(pool.IsAllocated(freed));
        Assert.Equal(0, pool.AllocatedCount);

        var next = pool.Allocate();
        Assert.NotEqual(freed, next);
        Assert.True(pool.IsAllocated(next));
        Assert.False(pool.IsAllocated(freed));
    }

    [Fact]
    public void Release_UnknownOrDoubleReleaseThrows()
    {
        var pool = new SessionPool();
        var handle = pool.Allocate();
        pool.Release(handle);

        Assert.Throws<InvalidOperationException>(() => pool.Release(handle));
        Assert.Throws<InvalidOperationException>(() =>
            pool.Release(SessionHandle.FromRawValue(999)));
    }

    [Fact]
    public void Release_DefaultThrowsArgument()
    {
        var pool = new SessionPool();

        Assert.Throws<ArgumentException>(() => pool.Release(SessionHandle.Default));
    }

    [Fact]
    public void ValidateAllocated_UnknownAndFreedThrow()
    {
        var pool = new SessionPool();
        var handle = pool.Allocate();
        pool.ValidateAllocated(handle);

        pool.Release(handle);
        Assert.Throws<InvalidOperationException>(() => pool.ValidateAllocated(handle));
        Assert.Throws<InvalidOperationException>(() =>
            pool.ValidateAllocated(SessionHandle.FromRawValue(12345)));
    }

    [Fact]
    public void ValidateAllocated_DefaultThrowsArgument()
    {
        var pool = new SessionPool();

        Assert.Throws<ArgumentException>(() => pool.ValidateAllocated(SessionHandle.Default));
    }

    [Fact]
    public void AllocatedHandle_StillRejectedWhileNoPublicSurface()
    {
        // The S4 state-map allocates internal handles only: managed
        // boundary validation still rejects every nonzero handle until
        // the S5 construction step, exactly as in S2.
        var pool = new SessionPool();
        var handle = pool.Allocate();

        Assert.Throws<NotSupportedException>(() => handle.ValidateSupported());
    }

    [Fact]
    public void NoPublicSessionPoolSurface()
    {
        Assert.False(typeof(SessionPool).IsPublic);
        Assert.False(typeof(SessionPool).IsVisible);
    }
}
