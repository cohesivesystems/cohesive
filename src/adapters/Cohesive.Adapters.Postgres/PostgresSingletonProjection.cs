using Cohesive.Model;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Adapters.Postgres;

// A composite key lookup produces at most one source row. Inner and left
// traversals can multiply that row but never replace the source binding.
internal sealed record PostgresSingletonProjection(string? Sql, bool[] ParentSlots, int Identity,
    bool HasHeader, int[] PresenceSources)
{
    internal int? ParameterCount { get; init; }

    internal static PostgresSingletonProjection? Prepare(PostgresPersistenceBindings bindings,
        LogicalQueryDefinition body, PostgresRelationQueryCompiledArtifact artifact,
        int maximumRows, int[] parents, int identity, bool omitRepeatedFields, bool inferPresence, bool flattenJoins = false)
    {
        var nodes = body.Nodes.ToDictionary(n => n.Id);
        if (!nodes.TryGetValue(artifact.Branch.Node, out var outputNode) || outputNode is not ProjectQueryNode project) return null;
        var cursor = nodes[project.Input];
        while (cursor is TraverseRelationshipQueryNode { JoinKind: JoinKind.Inner or JoinKind.Left } traversal)
            cursor = nodes[traversal.Input];
        if (cursor is not FilterQueryNode filter || nodes[filter.Input] is not SourceQueryNode root
            || !bindings.Tables.TryGetValue(root.Shape, out var table)) return null;

        var key = table.Mapping.IdentityField;
        if (!parents.Contains(identity) || !Fixes(filter.Predicate, root.Binding, key)
            || !Fixes(filter.Predicate, root.Binding, table.Mapping.PartitionField)) return null;

        var width = artifact.ResultFields.Length + artifact.PresenceBindings.Length;
        var mask = new bool[width];
        foreach (var i in parents)
        {
            var output = artifact.ResultFields[i];
            if (output.Assignment is not { } id || !output.PresenceDependencies.IsEmpty
                || project.Assignments.SingleOrDefault(a => a.Id == id && a.Target == output.Field.Path)?.Value
                    is not FieldExpr field || field.Binding != root.Binding) return null;
            if (i == identity && (!field.Path.TryGetDirectFieldName(out var name) || name != key)) return null;
            mask[i] = true;
        }

        var sources = inferPresence ? PresenceColumns(bindings, artifact, project) : [];
        if (!omitRepeatedFields && sources.Length == 0) return new(null, mask, identity, false, []);
        if (flattenJoins && !omitRepeatedFields && sources.Length != 0
            && artifact.LookupQuery?.FlattenLookup(artifact.ResultFields.Length) is { } flat)
        {
            var template = flat.ToCommandTemplate(PostgresSqlDialect.Instance);
            var count = template.Parameters.Length;
            var original = artifact.Statement.Parameters;
            // Reuse the validated binder only if the sole difference is a
            // trailing run of discarded boolean presence constants.
            if (original.Length == count + sources.Length && original.Take(count).SequenceEqual(template.Parameters)
                && original.Skip(count).All(slot => slot.ConstantValue is true))
            {
                var sql = FormattableString.Invariant($"{template.Text} LIMIT {checked(maximumRows + 1)}");
                return new(sql, mask, identity, false, sources) { ParameterCount = count };
            }
        }
        // Apply marker elimination inside the existing projection. Projecting
        // again above LIMIT forces a separate Subquery Scan in PostgreSQL.
        var boundedSql = PostgresQueryRowsReader.PrepareCommandText(artifact, maximumRows, omitPresence: sources.Length != 0);
        if (!omitRepeatedFields) return new(boundedSql, mask, identity, false, sources);
        return new(HeaderSql(boundedSql, mask, width - sources.Length), mask, identity, true, sources);
    }

    internal static string HeaderSql(string boundedSql, bool[] mask, int projected)
    {
        // Every row has the same parent, so any row can supply it. Order the wire
        // result by the same unique ordinal that selects the single header.
        var aliases = string.Join(", ", Enumerable.Range(0, projected).Select(i => $"c{i}"));
        var columns = string.Join(", ", Enumerable.Range(0, projected).Select(i =>
            mask[i] ? $"CASE WHEN r.n = 1 THEN r.c{i} END" : $"r.c{i}"));
        var numbered = $"SELECT src.*, row_number() OVER () AS n FROM ({boundedSql}) AS src({aliases})";
        return $"SELECT {columns} FROM ({numbered}) AS r ORDER BY r.n";
    }

    // A direct NOT NULL value is null exactly when its own left join missed.
    // Require a witness for every hidden marker, in the artifact's marker order.
    static int[] PresenceColumns(PostgresPersistenceBindings bindings, PostgresRelationQueryCompiledArtifact artifact,
        ProjectQueryNode project)
    {
        if (bindings.ProductSchema is null || artifact.PresenceBindings.IsEmpty) return [];
        var sources = new int[artifact.PresenceBindings.Length];
        for (var m = 0; m < sources.Length; m++)
        {
            var marker = artifact.PresenceBindings[m];
            var shape = artifact.StorageBinding.ResolveTable(marker.PlacementBinding).Shape;
            if (!bindings.Tables.TryGetValue(shape, out var table)) return [];
            var found = false;
            for (var i = 0; i < artifact.ResultFields.Length; i++)
            {
                var output = artifact.ResultFields[i];
                if (output.PresenceDependencies is not [var dependency] || dependency != marker.Binding
                    || output.Assignment is not { } id
                    || project.Assignments.SingleOrDefault(a => a.Id == id && a.Target == output.Field.Path)?.Value
                        is not FieldExpr field || field.Binding != marker.Binding
                    || !field.Path.TryGetDirectFieldName(out var name)
                    || !table.Entity.Fields.Any(f => f.Name.Value == name && f.Nullability == FieldNullability.NonNullable))
                    continue;
                sources[m] = i;
                found = true;
                break;
            }
            if (!found) return [];
        }
        return sources;
    }

    internal void RestorePresence(object?[] values)
    {
        var start = values.Length - PresenceSources.Length;
        for (var i = 0; i < PresenceSources.Length; i++)
            values[start + i] = values[PresenceSources[i]] is null ? null : true;
    }

    internal static bool Fixes(Expr predicate, ValueBindingId binding, string name) => predicate switch
    {
        BinaryExpr { Operator: BinaryOperator.And } andExpr =>
            Fixes(andExpr.Left, binding, name) || Fixes(andExpr.Right, binding, name),
        BinaryExpr { Operator: BinaryOperator.Eq, Left: FieldExpr field, Right: ParameterExpr or LiteralExpr or ConstantExpr } =>
            field.Binding == binding && field.Path.TryGetDirectFieldName(out var fieldName) && fieldName == name,
        _ => false
    };
}
