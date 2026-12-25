using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Sql;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresEntitySchemaTests
{
    public sealed record Parent(string Id, string Partition, string Note);
    public sealed record Child(string Id, string Partition, string ParentId, int Quantity);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Delivery_columns_survive_reopen_and_reject_drift()
    {
        await using var db = Npgsql.NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = $"requests_{Guid.NewGuid():N}";
        var parent = new DomainModelBuilder().Entity<Parent>("schema/parent");
        var mapping = PostgresEntityRepositoryMapping.For(parent).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Partition, "tenant").Column(x => x.Note, "note").Build();
        var bindings = PostgresPersistenceBindings.Define(new("db"), b => b.Entity(parent, mapping)
            .Schema(PostgresSchemaInitialization.CreateIfMissing, schema =>
                schema.Delivery(parent, new() { DueColumn = "retry_at", PersistParkReason = true })));
        try
        {
            await bindings.PrepareSchemaAsync(db);
            await using (var insert = db.CreateCommand($"""
                INSERT INTO {table}(id, tenant, note, observation_version) VALUES ('x','a','data',1)
                RETURNING retry_at <= now() AND delivery_attempts = 0 AND delivery_key IS NULL AND delivery_park_reason IS NULL
                """))
                Assert.True((bool)(await insert.ExecuteScalarAsync())!);
            await bindings.PrepareSchemaAsync(db);
            await using (var alter = db.CreateCommand($"ALTER TABLE {table} ALTER COLUMN retry_at DROP DEFAULT"))
                await alter.ExecuteNonQueryAsync();
            var drift = await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => bindings.PrepareSchemaAsync(db));
            Assert.Equal(PostgresSchemaDiagnosticCodes.DefaultMismatch, drift.Code);
            Assert.Equal("retry_at", drift.Column);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {table}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Declared_index_requires_the_exact_live_access_path()
    {
        await using var db = Npgsql.NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = $"indexed_{Guid.NewGuid():N}";
        var name = $"ix_{table}";
        var parent = new DomainModelBuilder().Entity<Parent>("schema/parent");
        var mapping = PostgresEntityRepositoryMapping.For(parent).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Partition, "tenant").Column(x => x.Note, "note").Build();
        var bindings = PostgresPersistenceBindings.Define(new("db"), b => b.Entity(parent, mapping)
            .Schema(PostgresSchemaInitialization.CreateIfMissing, schema => schema.Index(parent, x => x.Note, name, x => x.Id)));
        try
        {
            await bindings.PrepareSchemaAsync(db);
            await bindings.PrepareSchemaAsync(db);
            foreach (var replacement in new[]
            {
                "", "(id) INCLUDE (note)", "(note)", "(note) INCLUDE (tenant)", "(note DESC) INCLUDE (id)",
                "(note) INCLUDE (id) WHERE note <> ''", "(note text_pattern_ops) INCLUDE (id)"
            })
            {
                await using var drift = db.CreateCommand($"DROP INDEX IF EXISTS public.{name}; " +
                    (replacement == "" ? "" : $"CREATE INDEX {name} ON public.{table} {replacement}"));
                await drift.ExecuteNonQueryAsync();
                var error = await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => bindings.PrepareSchemaAsync(db));
                Assert.Equal(PostgresSchemaDiagnosticCodes.IndexMismatch, error.Code);
                Assert.Contains(name, error.Message);
            }
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS public.{table}");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void Index_uses_mapped_column_and_rejects_duplicate_names_and_unmapped_entities()
    {
        var domain = new DomainModelBuilder();
        var child = domain.Entity<Child>("schema/child");
        var parent = domain.Entity<Parent>("schema/parent");
        var children = PostgresEntityRepositoryMapping.For(child).Table("public", "child")
            .Identity(x => x.Id, "id").Partition(x => x.Partition, "tenant").Column(x => x.ParentId, "parent")
            .Column(x => x.Quantity, "quantity").Build();
        string Define(Action<PostgresEntitySchemaBuilder> configure) => PostgresPersistenceBindings.Define(new("db"),
            b => b.Entity(child, children).Schema(configure: configure)).ProductSchema!.CreateSql;

        Assert.DoesNotContain("CREATE INDEX", Define(_ => { }));
        Assert.Contains("""CREATE INDEX IF NOT EXISTS "by""parent" ON "public"."child" ("parent");""",
            Define(b => b.Index(child, x => x.ParentId, "by\"parent")));
        Assert.Throws<ArgumentException>(() => Define(b => b.Index(child, x => x.ParentId, "ix")
            .Index(child, x => x.Quantity, "ix")));
        Assert.Throws<ArgumentException>(() => Define(b => b.Index(parent, x => x.Note, "ix")));
    }

    [Fact]
    public void Covering_index_maps_payload_in_order_and_rejects_repeated_or_computed_fields()
    {
        var domain = new DomainModelBuilder();
        var child = domain.Entity<Child>("schema/child");
        var children = PostgresEntityRepositoryMapping.For(child).Table("public", "child")
            .Identity(x => x.Id, "child_id").Partition(x => x.Partition, "tenant").Column(x => x.ParentId, "parent")
            .Column(x => x.Quantity, "units").Build();
        string Define(params System.Linq.Expressions.Expression<Func<Child, object?>>[] include) =>
            PostgresPersistenceBindings.Define(new("db"), b => b.Entity(child, children)
                .Schema(configure: schema => schema.Index(child, x => x.ParentId, "by_parent", include)))
                .ProductSchema!.CreateSql;

        Assert.Contains("""CREATE INDEX IF NOT EXISTS "by_parent" ON "public"."child" ("parent") INCLUDE ("child_id", "units");""",
            Define(x => x.Id, x => x.Quantity));
        Assert.Throws<ArgumentException>(() => Define(x => x.ParentId));
        Assert.Throws<ArgumentException>(() => Define(x => x.Quantity, x => x.Quantity));
        Assert.Throws<ArgumentException>(() => Define(x => x.Quantity + 1));
    }

    [Fact]
    public void Text_partition_preserves_the_schema_default_and_explicit_overrides()
    {
        var domain = new DomainModelBuilder();
        var parent = domain.Entity<Parent>("schema/parent");
        var mapping = PostgresEntityRepositoryMapping.For(parent).Table("public", "parent")
            .Identity(x => x.Id, "id").Partition(x => x.Partition, "tenant").Column(x => x.Note, "note").Build();
        string Sql(Action<PostgresEntitySchemaBuilder> configure) => PostgresPersistenceBindings.Define(new("db"),
            b => b.Entity(parent, mapping).Schema(configure: configure)).ProductSchema!.CreateSql;

        var inferred = Sql(_ => { });
        Assert.Contains("\"tenant\" text NOT NULL", inferred);
        Assert.Contains("\"note\" text NOT NULL", inferred);
        Assert.Contains("\"tenant\" text COLLATE pg_catalog.\"C\" NOT NULL",
            Sql(schema => schema.Collation(parent, x => x.Partition, "C")));
        Assert.Contains("\"tenant\" text COLLATE pg_catalog.\"default\" NOT NULL",
            Sql(schema => schema.Collation(parent, x => x.Partition, "default")));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Preparation_accepts_deterministic_columns_and_rejects_case_insensitive_equality()
    {
        await using var db = Npgsql.NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = $"partition_{Guid.NewGuid():N}";
        var parent = new DomainModelBuilder().Entity<Parent>("schema/parent");
        var mapping = PostgresEntityRepositoryMapping.For(parent).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Partition, "tenant").Column(x => x.Note, "note").Build();
        PostgresPersistenceBindings Define(Action<PostgresEntitySchemaBuilder> configure) =>
            PostgresPersistenceBindings.Define(new("db"), b => b.Entity(parent, mapping)
                .Schema(PostgresSchemaInitialization.CreateIfMissing, configure));

        var bindings = Define(_ => { });
        try
        {
            await bindings.PrepareSchemaAsync(db);
            await Define(s => s.Collation(parent, p => p.Partition, "default")).PrepareSchemaAsync(db);
            await using var change = db.CreateCommand($"""
                ALTER TABLE public.{table} ALTER COLUMN tenant TYPE text COLLATE "C";
                CREATE COLLATION public.{table}_ci (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
                """);
            await change.ExecuteNonQueryAsync();
            await bindings.PrepareSchemaAsync(db);
            await Define(s => s.Collation(parent, p => p.Partition, "C")).PrepareSchemaAsync(db);
            var mismatch = await Assert.ThrowsAsync<PostgresSchemaValidationException>(() =>
                Define(s => s.Collation(parent, p => p.Partition, "default")).PrepareSchemaAsync(db));
            Assert.Equal("tenant", mismatch.Column);

            // A non-key text field can also be used in an equality predicate.
            await using var drift = db.CreateCommand($"ALTER TABLE public.{table} ALTER COLUMN note TYPE text COLLATE public.{table}_ci");
            await drift.ExecuteNonQueryAsync();
            var error = await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => bindings.PrepareSchemaAsync(db));
            Assert.Equal(PostgresSchemaDiagnosticCodes.ColumnMismatch, error.Code);
            Assert.Equal("note", error.Column);
            Assert.Contains("deterministic collation", error.Message);
            Assert.Contains($"{table}_ci", error.Message);
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS public.{table}; DROP COLLATION IF EXISTS public.{table}_ci");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Foreign_key_rejects_mismatched_identity_or_partition_collation(bool partition)
    {
        var domain = new DomainModelBuilder();
        var parent = domain.Entity<Parent>("schema/parent");
        var child = domain.Entity<Child>("schema/child");
        var parents = PostgresEntityRepositoryMapping.For(parent).Table("public", "parent")
            .Identity(x => x.Id, "id").Partition(x => x.Partition, "tenant").Column(x => x.Note, "note").Build();
        var children = PostgresEntityRepositoryMapping.For(child).Table("public", "child")
            .Identity(x => x.Id, "id").Partition(x => x.Partition, "tenant").Column(x => x.ParentId, "parent")
            .Column(x => x.Quantity, "quantity").Build();
        PostgresPersistenceBindings Define(bool align) => PostgresPersistenceBindings.Define(new("db"), b => b
            .Entity(parent, parents).Entity(child, children).Schema(configure: schema =>
            {
                schema.ForeignKey(child.References(x => x.ParentId, parent));
                if (partition)
                {
                    schema.Collation(child, x => x.Partition, "C");
                    if (align) schema.Collation(parent, x => x.Partition, "C");
                }
                else
                {
                    schema.Collation(child, x => x.ParentId, "C");
                    if (align) schema.Collation(parent, x => x.Id, "C");
                }
            }));
        var failure = Assert.Throws<ArgumentException>(() => Define(false));
        Assert.Contains("matching types and collations", failure.Message);
        Assert.Contains(partition ? "tenant" : "parent", failure.Message);
        Assert.NotNull(Define(true).ProductSchema);
    }

    [Fact]
    public void Historical_migration_uses_the_shared_schema_lock_protocol()
    {
        using var stream = new StreamReader(typeof(PostgresEntitySchemaTests).Assembly.GetManifestResourceStream("PostgresMigration001.sql")!);
        var sql = stream.ReadToEnd();
        Assert.Contains(FormattableString.Invariant($"cohesive_schema_preparation_lock CONSTANT bigint := {PostgresSchemaPreparation.AdvisoryLockKey};"), sql);
        Assert.Contains("pg_advisory_xact_lock(cohesive_schema_preparation_lock)", sql);
    }

    [Fact]
    public void Checks_use_mapped_fields_and_capture_values_once()
    {
        var domain = new DomainModelBuilder();
        var entity = domain.Entity<Child>("schema/child");
        var mapping = PostgresEntityRepositoryMapping.For(entity).Table("public", "child")
            .Identity(x => x.Id, "id").Partition(x => x.Partition, "tenant").Column(x => x.ParentId, "parent")
            .Column(x => x.Quantity, "quantity").Build();
        var partition = "tenant'\\x";
        var bindings = PostgresPersistenceBindings.Define(new("db"), b => b.Entity(entity, mapping).Schema(configure: schema => schema
            .Check(entity, x => x.Partition, SqlBinaryOperator.Equal, partition)
            .Check(entity, x => x.Quantity, SqlBinaryOperator.GreaterThan, 0)));
        partition = "changed";
        Assert.Contains("CHECK (\"tenant\" = E'tenant''\\\\x'::text)", bindings.ProductSchema!.CreateSql);
        Assert.Contains("CHECK (\"quantity\" > 0)", bindings.ProductSchema.CreateSql);
        Assert.DoesNotContain(partition, bindings.ProductSchema.CreateSql);
        Assert.Throws<ArgumentException>(() => PostgresPersistenceBindings.Define(new("db"), b => b.Entity(entity, mapping)
            .Schema(configure: schema => schema.Check(entity, x => x.Quantity + 1, SqlBinaryOperator.Equal, 0))));
        Assert.Throws<ArgumentException>(() => PostgresPersistenceBindings.Define(new("db"), b => b.Entity(entity, mapping)
            .Schema(configure: schema => schema.Check(entity, x => x.Quantity, SqlBinaryOperator.Add, 0))));
    }

    [Fact]
    public void Default_must_identify_one_direct_mapped_field()
    {
        var domain = new DomainModelBuilder();
        var child = domain.Entity<Child>("schema/child");
        var other = domain.Entity<Child>("schema/other");
        var mapping = PostgresEntityRepositoryMapping.For(child).Table("public", "child")
            .Identity(x => x.Id, "id").Partition(x => x.Partition, "tenant")
            .Column(x => x.ParentId, "owner").Column(x => x.Quantity, "count").Build();
        PostgresPersistenceBindings Define(Action<PostgresEntitySchemaBuilder> configure) =>
            PostgresPersistenceBindings.Define(new("db"), b => b.Entity(child, mapping).Schema(configure: configure));

        Assert.Contains("\"count\" integer NOT NULL DEFAULT 7", Define(s => s.Default(child, x => x.Quantity, 7)).ProductSchema!.CreateSql);
        Assert.Throws<ArgumentException>(() => Define(s => s.Default(child, x => x.Quantity + 1, 7)));
        Assert.Throws<ArgumentException>(() => Define(s => s.Default(other, x => x.Quantity, 7)));
        Assert.Throws<ArgumentException>(() => Define(s => s.Default(child, x => x.Quantity, 7).Default(child, x => x.Quantity, 0)));
    }

    [Fact]
    public void Scalar_metadata_covers_every_type_and_preserves_text_aliases()
    {
        var types = Enum.GetValues<PostgresRelationQueryScalarType>();
        Assert.Equal(Enumerable.Range(0, types.Length), types.Select(type => (int)type));
        // SchemaTypeName uses the checked slot lookup, so every enum member must match its array slot.
        foreach (var type in types)
        {
            Assert.NotEmpty(PostgresRelationQueryScalarCatalog.SchemaTypeName(type));
            Assert.True(Enum.IsDefined(PostgresRelationQueryScalarCatalog.ToValueEncoding(type)));
            var native = PostgresRelationQueryScalarCatalog.ToNpgsqlDbType(type, false);
            Assert.Equal(native | NpgsqlTypes.NpgsqlDbType.Array, PostgresRelationQueryScalarCatalog.ToNpgsqlDbType(type, true));
        }
        foreach (uint oid in new uint[] { 25, 1042, 1043 })
            Assert.True(PostgresRelationQueryScalarCatalog.AcceptsPostgresType(PostgresRelationQueryScalarType.Text, oid));
        Assert.False(PostgresRelationQueryScalarCatalog.AcceptsPostgresType(PostgresRelationQueryScalarType.Int32, 25));
        Assert.False(PostgresRelationQueryScalarCatalog.TryFromSemanticType(null, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => PostgresRelationQueryScalarCatalog.SchemaTypeName((PostgresRelationQueryScalarType)999));
    }

    [Fact]
    public void Cyclic_foreign_keys_are_rejected_before_io()
    {
        var domain = new DomainModelBuilder();
        var a = domain.Entity<Child>("schema/a");
        var b = domain.Entity<Child>("schema/b");
        PostgresEntityRepositoryMapping Map(DomainEntity<Child> entity, string table) => PostgresEntityRepositoryMapping.For(entity)
            .Table("public", table).Identity(x => x.Id, "id").Partition(x => x.Partition, "partition")
            .Column(x => x.ParentId, "parent").Column(x => x.Quantity, "quantity").Build();
        Assert.Throws<ArgumentException>(() => PostgresPersistenceBindings.Define(new("db"), storage => storage
            .Entity(a, Map(a, "a")).Entity(b, Map(b, "b"))
            .Schema(configure: s => s.ForeignKey(a.References(x => x.ParentId, b)).ForeignKey(b.References(x => x.ParentId, a)))));
    }

    [Fact]
    public void Projection_is_deterministic_and_uses_mapped_names_nullability_and_explicit_references()
    {
        var domain = new DomainModelBuilder();
        var parent = domain.Entity<Parent>("schema/parent");
        var child = domain.Entity<Child>("schema/child");
        var reference = child.References(x => x.ParentId, parent);
        var parents = PostgresEntityRepositoryMapping.For(parent).Table("public", "z_parent")
            .Identity(x => x.Id, "parent_key").Partition(x => x.Partition, "tenant").Column(x => x.Note, "note").Build();
        var children = PostgresEntityRepositoryMapping.For(child).Table("public", "a_child")
            .Identity(x => x.Id, "child_key").Partition(x => x.Partition, "tenant").Column(x => x.ParentId, "owner")
            .Column(x => x.Quantity, "quantity").Build();
        PostgresEntitySchemaBuilder? retained = null;
        var first = PostgresPersistenceBindings.Define(new("db"), b => b.Schema(configure: s => { retained = s; s.ForeignKey(reference); })
            .Entity(child, children).Entity(parent, parents));
        var second = PostgresPersistenceBindings.Define(new("db"), b => b.Entity(parent, parents).Entity(child, children)
            .Schema(configure: s => s.ForeignKey(reference)));
        var sql = first.ProductSchema!.CreateSql;
        Assert.Equal(sql, second.ProductSchema!.CreateSql);
        Assert.Same(first.ProductSchema, first.ProductSchema);
        Assert.Contains("\"note\" text NOT NULL,", sql);
        Assert.Contains("\"quantity\" integer NOT NULL", sql);
        Assert.Contains("FOREIGN KEY (\"tenant\", \"owner\") REFERENCES \"public\".\"z_parent\" (\"tenant\", \"parent_key\")", sql);
        Assert.True(sql.IndexOf("CREATE TABLE IF NOT EXISTS \"public\".\"z_parent\"", StringComparison.Ordinal)
            < sql.IndexOf("CREATE TABLE IF NOT EXISTS \"public\".\"a_child\"", StringComparison.Ordinal));
        Assert.DoesNotContain("ALTER", sql);
        Assert.Throws<InvalidOperationException>(() => retained!.ForeignKey(reference));
    }

    [Fact]
    public void Foreign_key_to_unmapped_resource_is_rejected_offline()
    {
        var domain = new DomainModelBuilder();
        var parent = domain.Entity<Parent>("schema/parent");
        var child = domain.Entity<Child>("schema/child");
        var map = PostgresEntityRepositoryMapping.For(child).Table("public", "child")
            .Identity(x => x.Id, "id").Partition(x => x.Partition, "partition").Column(x => x.ParentId, "parent")
            .Column(x => x.Quantity, "quantity").Build();
        Assert.Throws<ArgumentException>(() => PostgresPersistenceBindings.Define(new("db"), b => b.Entity(child, map)
            .Schema(configure: s => s.ForeignKey(child.References(x => x.ParentId, parent)))));
        Assert.Throws<ArgumentException>(() => PostgresPersistenceBindings.Define(new("db"), b => b.Entity(child, map)
            .Schema(configure: s => s.Collation(child, x => x.Quantity, "C"))));
    }
}
