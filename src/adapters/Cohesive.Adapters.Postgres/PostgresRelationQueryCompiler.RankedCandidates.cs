using Cohesive.Adapters.Sql;
using Cohesive.Model;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresRelationQueryCompiler
{
    sealed partial class BranchCompiler
    {
        bool compilingRankedEligibility;

        // Partition the eligibility subquery by a declared unique candidate field. Each
        // aggregate must retain that field, and the final group can contain only candidate
        // fields. Thus each outer row has zero or one result and EXISTS preserves multiplicity.
        Scope? TryCompileRankedCandidates(RelationQueryExecutionNode order)
        {
            if (ExactContributors || nodes[branch.Node].CanonicalNode is not PageQueryNode page
                || page.Input != order.Id)
                return null;

            var chain = new Stack<LogicalQueryNode>();
            var rightSources = new HashSet<QueryNodeId>();
            var cursor = nodes[order.LogicalPlan.EffectiveInputs.Single()].CanonicalNode;
            while (cursor is ProjectQueryNode or FilterQueryNode or AggregateQueryNode or JoinQueryNode)
            {
                if (cursor is JoinQueryNode join &&
                    (join.Kind is not (JoinKind.Inner or JoinKind.Left)
                     || nodes[join.Right].CanonicalNode is not SourceQueryNode || !rightSources.Add(join.Right)))
                    return null;
                chain.Push(cursor);
                cursor = nodes[nodes[cursor.Id].LogicalPlan.EffectiveInputs[0]].CanonicalNode;
            }
            if (cursor is not SourceQueryNode root || rightSources.Count == 0 || rightSources.Contains(root.Id)
                || !chain.Any(n => n is AggregateQueryNode))
                return null;

            var candidateId = root.Id;
            while (chain.TryPeek(out var first) && first is FilterQueryNode)
                candidateId = chain.Pop().Id;
            var source = CompileNode(root.Id);
            var fields = source.Values.Keys.ToDictionary(key => key);
            var onePerCandidate = false;
            foreach (var node in chain)
            {
                if (node is JoinQueryNode)
                    onePerCandidate = false;
                else if (node is ProjectQueryNode project)
                    fields = DirectFields(project.ResultBinding, project.Assignments.Select(a => (a.Target, a.Value)), fields);
                else if (node is AggregateQueryNode aggregate)
                {
                    fields = DirectFields(aggregate.ResultBinding, aggregate.Groupings.Select(g => (g.Target, g.Key)), fields);
                    if (!fields.Values.Any(key => IsCandidateKey(source.Values[key])))
                        return null;
                    onePerCandidate = fields.Count == aggregate.Groupings.Length;
                }
            }

            if (!onePerCandidate
                || chain.Last() is not ProjectQueryNode output
                || output.Assignments.Any(a => !fields.ContainsKey(new(output.ResultBinding, a.Target))))
                return null;

            compilingRankedEligibility = true;
            var candidate = CompileNode(candidateId);
            var alias = RelationAlias("ranked_candidate");
            var outer = CreateEnvironment(candidate, alias);
            var singleton = new SqlSelectBuilder();
            PassThrough(singleton, candidate, outer);
            scopes[candidateId] = candidate.WithQuery(singleton.BuildQuery());
            Scope eligible;
            try { eligible = CompileUnaryInput(order); }
            finally
            {
                scopes[candidateId] = candidate;
                compilingRankedEligibility = false;
            }

            var builder = new SqlSelectBuilder(candidate.Query, alias);
            foreach (var (key, value) in eligible.Values)
                builder.Select(outer.Values[fields[key]].Expression, value.Alias);
            builder.Where(SqlExpression.Exists(eligible.Query));
            decisions.Add(Decision(PostgresRelationQueryLoweringDecisionKind.Filter,
                "postgres/ranked-candidate-exists/v1", order.Id));
            return eligible.WithQuery(builder.BuildQuery());
        }

        static bool IsCandidateKey(ScopedValue value) => IsRequiredNonNull(value.Contract)
            && value.Ordering.HasFlag(PostgresRelationQueryOrderingCapability.Exact | PostgresRelationQueryOrderingCapability.StableUnique);

        static Dictionary<FieldKey, FieldKey> DirectFields(ValueBindingId binding,
            IEnumerable<(FieldPath Target, Expr Value)> assignments, Dictionary<FieldKey, FieldKey> input)
        {
            var output = new Dictionary<FieldKey, FieldKey>();
            foreach (var (target, expression) in assignments)
                if (expression is FieldExpr { Binding: { } source } field
                    && input.TryGetValue(new(source, field.Path), out var original))
                    output.Add(new(binding, target), original);
            return output;
        }
    }
}
