namespace Cohesive.Tests.Prelude;

public sealed class OperationContextTests
{
    [Fact]
    public void Anonymous_principal_is_created_only_when_observed()
    {
        var snapshot = new OperationContext.AnonymousPrincipal();
        var context = new OperationContext(TimeProvider.System, snapshot, null,
            System.Collections.Immutable.ImmutableDictionary<string, object?>.Empty, default);
        var copy = context.WithCancellationToken();
        Assert.False(snapshot.IsCreated);
        Assert.Same(copy.Principal, context.Principal);
        Assert.True(snapshot.IsCreated);
    }

    [Fact]
    public async Task Disposing_an_old_scope_twice_does_not_reset_a_later_operation()
    {
        using var services = new ServiceCollection().AddCohesiveOperationContext().BuildServiceProvider();
        var accessor = services.GetRequiredService<AmbientOperationContextAccessor>();
        var old = accessor.Push(accessor.Create());
        old.Dispose();
        var next = accessor.Create();
        using (accessor.Enter(next))
        {
            await Task.Yield();
            old.Dispose();
            Assert.Same(next, accessor.Current);
        }
        Assert.Null(accessor.Current);
    }

    [Fact]
    public void AmbientAccessor_Push_RestoresPriorContext()
    {
        using var services = new ServiceCollection()
            .AddCohesiveOperationContext()
            .BuildServiceProvider();

        var accessor = services.GetRequiredService<IOperationContextAccessor>();
        var factory = services.GetRequiredService<IOperationContextFactory>();
        var scopeFactory = services.GetRequiredService<IOperationContextScopeFactory>();

        var outer = factory.Create().WithItem("Scope", "outer");
        var inner = factory.Create().WithItem("Scope", "inner");

        Assert.Null(accessor.Current);

        using (scopeFactory.Push(outer))
        {
            Assert.Same(outer, accessor.Current);

            using (scopeFactory.Push(inner))
                Assert.Same(inner, accessor.Current);

            Assert.Same(outer, accessor.Current);
        }

        Assert.Null(accessor.Current);
    }
}
