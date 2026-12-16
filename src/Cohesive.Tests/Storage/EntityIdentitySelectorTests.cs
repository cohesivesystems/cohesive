using System.Text.Json.Serialization;
using Cohesive.Storage;
using Cohesive.Transitions.Model;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Tests.Storage;

public sealed class EntityIdentitySelectorTests
{
    [Fact]
    public void Declared_json_field_selects_Sku_instead_of_Id() =>
        Assert.Equal("sku-1", EntityRepositoryMappingExtensions.PrepareIdentitySelector<Stock>("sku")(new("wrong", "sku-1")));

    [Fact]
    public void Guid_entity_id_and_formattable_values_preserve_encoding()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id.ToString(), EntityRepositoryMappingExtensions.PrepareIdentitySelector<GuidRow>("Key")(new(id)));
        Assert.Equal("entity-1", EntityRepositoryMappingExtensions.PrepareIdentitySelector<EntityRow>()(new(new("entity-1"))));
        Assert.Equal("42", EntityRepositoryMappingExtensions.PrepareIdentitySelector<NumberRow>()(new(42)));
    }

    [Fact]
    public void Missing_or_ambiguous_identity_fails_during_preparation()
    {
        Assert.Throws<InvalidOperationException>(() => EntityRepositoryMappingExtensions.PrepareIdentitySelector<Stock>("missing"));
        Assert.Throws<InvalidOperationException>(() => EntityRepositoryMappingExtensions.PrepareIdentitySelector<Ambiguous>("same"));
        Assert.Throws<InvalidOperationException>(() => EntityRepositoryMappingExtensions.PrepareIdentitySelector<NoIdentity>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sku")]
    public void Warm_selector_lookup_and_string_extraction_do_not_allocate_per_call(string? field)
    {
        var entity = new Stock("id", "sku");
        var prepared = EntityRepositoryMappingExtensions.PrepareIdentitySelector<Stock>(field);
        for (var i = 0; i < 20_000; i++)
            _ = EntityRepositoryMappingExtensions.PrepareIdentitySelector<Stock>(field)(entity);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100_000; i++)
            _ = EntityRepositoryMappingExtensions.PrepareIdentitySelector<Stock>(field)(entity);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Same(prepared, EntityRepositoryMappingExtensions.PrepareIdentitySelector<Stock>(field));
        // A small fixed allowance tolerates runtime bookkeeping, but rejects even one byte per call.
        Assert.InRange(allocated, 0, 1024);
    }

    [Fact]
    public async Task Untyped_writes_and_batches_preserve_declared_identity_through_a_wrapper()
    {
        var inner = new RecordingRepository();
        IEntityRepository wrapped = new ForwardingRepository(inner);
        var context = OperationContext.Create();
        await wrapped.Upsert(context, new Stock("wrong", "single"));
        Assert.Equal("single", Assert.Single(inner.Ids));
        inner.IdentityReads = 0;
        await wrapped.UpsertBatch(context, new[] { new Stock("wrong", "first"), new Stock("wrong", "second") });
        Assert.Equal(new[] { "single", "first", "second" }, inner.Ids);
        Assert.Equal(1, inner.IdentityReads);
    }

    [Fact]
    public async Task Batch_selectors_and_fences_remain_local_to_each_invocation()
    {
        var sink = new BatchSink();
        IEntityRepository repository = sink;
        var context = OperationContext.Create();
        var first = new Stock("one", "first");
        var second = new Stock("two", "second");
        EntityBatchWriteRequest<Stock> request = new(
            [new(first, new EntityConcurrencyToken("v1")), new(second)], EntityBatchAtomicity.AllOrNothing);

        await repository.UpsertBatch(context, request, row => row.Sku, row => row == first ? 11 : 22);
        var batch = Assert.IsType<EntityBatchWriteRequest>(sink.Last);
        Assert.Equal(EntityBatchAtomicity.AllOrNothing, batch.Atomicity);
        Assert.Equal(new[] { "first", "second" }, batch.Writes.Select(w => w.Entity.EntityId.Value));
        Assert.Equal(new long[] { 11, 22 }, batch.Writes.Select(w => w.Entity.Version));
        Assert.Equal("v1", batch.Writes[0].ExpectedConcurrencyToken?.Value);
        Assert.Null(batch.Writes[1].ExpectedConcurrencyToken);

        await repository.UpsertBatch(context, new[] { first, second });
        var next = Assert.IsType<EntityBatchWriteRequest>(sink.Last);
        Assert.Equal(new[] { "one", "two" }, next.Writes.Select(w => w.Entity.EntityId.Value));
        Assert.All(next.Writes, w => Assert.Null(w.ExpectedConcurrencyToken));
        Assert.Equal("first", batch.Writes[0].Entity.EntityId.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Warm_batch_mapping_allocates_only_the_canonical_requests(bool fenced)
    {
        var sink = new BatchSink();
        IEntityRepository repository = sink;
        var context = OperationContext.Create();
        Stock[] rows = [new("one", "first"), new("two", "second")];
        EntityConcurrencyToken? token = fenced ? new EntityConcurrencyToken("v1") : null;
        EntityBatchWriteRequest<Stock> request = new([new(rows[0], token), new(rows[1])]);
        const int iterations = 4096;

        long Measure(bool direct)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++)
            {
                if (direct)
                {
                    var writes = new EntityWriteRequest[]
                    {
                        new(sink.EntityDefinition.CreateSnapshot(rows[0].Id, rows[0]), token),
                        new(sink.EntityDefinition.CreateSnapshot(rows[1].Id, rows[1]))
                    };
                    _ = repository.UpsertBatch(context, new EntityBatchWriteRequest(writes));
                }
                else if (fenced)
                    _ = repository.UpsertBatch(context, request);
                else
                    _ = repository.UpsertBatch(context, rows);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        // Compare like-for-like object construction in this runtime. Amortize
        // bookkeeping across the loop, but reject a per-call closure or delegate.
        _ = Measure(true);
        _ = Measure(false);
        var direct = Measure(true);
        var mapped = Measure(false);
        Assert.InRange(mapped, 0, direct + 16L * iterations);
    }

    sealed class BatchSink : IEntityRepository
    {
        readonly Task<EntityBatchWriteResult> completed = Task.FromResult(new EntityBatchWriteResult([], EntityBatchAtomicity.None));
        public EntityDefinition EntityDefinition { get; } = ObjectEntityDefinition.For<Stock>(new("batch-test"));
        public string IdentityField => nameof(Stock.Id);
        public EntityBatchCapabilities BatchCapabilities { get; } = new(true, true, true);
        public EntityBatchWriteRequest? Last { get; private set; }

        public Task<EntityBatchWriteResult> UpsertBatch(OperationContext context, EntityBatchWriteRequest request)
        {
            Last = request;
            return completed;
        }

        public Task<EntitySnapshot?> TryGet(OperationContext context, string id, EntityReadOptions? options = null) => throw new NotSupportedException();
        public Task<EntitySnapshot> Upsert(OperationContext context, EntityWriteRequest write) => throw new NotSupportedException();
    }

    sealed class ForwardingRepository(IEntityRepository inner) : IEntityRepository
    {
        public EntityDefinition EntityDefinition => inner.EntityDefinition;
        public string? IdentityField => inner.IdentityField;
        public Task<EntitySnapshot?> TryGet(OperationContext context, string id, EntityReadOptions? options = null) => inner.TryGet(context, id, options);
        public Task<EntitySnapshot> Upsert(OperationContext context, EntityWriteRequest write) => inner.Upsert(context, write);
    }

    sealed class RecordingRepository : IEntityRepository
    {
        public EntityDefinition EntityDefinition { get; } = ObjectEntityDefinition.For<Stock>(new("identity-test"));
        public int IdentityReads;
        public string IdentityField { get { IdentityReads++; return "sku"; } }
        public List<string> Ids { get; } = [];
        public Task<EntitySnapshot?> TryGet(OperationContext context, string id, EntityReadOptions? options = null) => throw new NotSupportedException();
        public Task<EntitySnapshot> Upsert(OperationContext context, EntityWriteRequest write)
        {
            Ids.Add(write.Entity.EntityId.Value);
            return Task.FromResult(new EntitySnapshot(write.Entity, write.Entity.EntityId.Value, new("test")));
        }
    }

    public sealed record Stock(string Id, [property: JsonPropertyName("sku")] string Sku);
    public sealed record GuidRow(Guid Key);
    public sealed record EntityRow(EntityId Id);
    public sealed record NumberRow(int Key);
    public sealed record NoIdentity(string Name);
    public sealed record Ambiguous([property: JsonPropertyName("same")] string First, [property: JsonPropertyName("same")] string Second);
}
