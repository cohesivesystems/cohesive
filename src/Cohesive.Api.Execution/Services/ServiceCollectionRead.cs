using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;

namespace Cohesive.Api.Execution.Services;

/// <summary>A bodyless collection GET backed by an exact typed query and a trusted scope parameter.</summary>
public abstract class ServiceCollectionRead
{
    private protected ServiceCollectionRead(ExecutionDefinitionDocument declaration, string id, string route, Type response)
    {
        Declaration = declaration;
        Operation = (ServiceQueryOperation)declaration.GetDefinition<ServiceDefinition>().Operations.Single(o => o.Id == id);
        Endpoint = new(new ApiOperation(id, ApiOperationKind.Query, typeof(void), response,
            id: new(ServiceApiProjection.OperationIdentity(declaration.Reference, id)),
            authorizationRequirements: Operation.AuthorizationRequirements,
            results: [new(ApiResultKind.Success, response, isPrimary: true),
                new(ApiResultKind.Forbidden, typeof(void)),
                new(ApiResultKind.DomainError, typeof(ApiProblem))]).WithHttp(new("GET", route, [], null)));
    }

    /// <summary>Common service revision.</summary>
    public ExecutionDefinitionDocument Declaration { get; }
    /// <summary>Canonical query and grant.</summary>
    public ServiceQueryOperation Operation { get; }
    /// <summary>Route and array response type.</summary>
    public ApiEndpoint Endpoint { get; }

    internal abstract ExecutionDefinitionReference Register(ServiceImplementationPlan plan);
    internal abstract CollectionBinding Prepare(IServicePersistence storage, string tenant);
    internal abstract void RequireScope(FieldName owner);

    /// <summary>Fail closed unless the policy can be enforced before projection by this query.</summary>
    public void ValidateAuthorization(IServiceInvocationAuthorization authorization)
    {
        if (authorization is not IdentityServiceInvocationAuthorization identity)
            throw ServiceBindingValidationException.Error("services.binding.collectionPolicyUnsupported",
                "A collection requires a scope-wide identity grant. Per-row authorization cannot be skipped.", "/bindings/collection");
        RequireScope(identity.OwnershipField);
    }

    internal ServiceBinding Bind(IServicePersistence storage, InteractionAuthorityScope scope, IServiceInvocationAuthorization authorization)
    {
        ValidateAuthorization(authorization);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Tenant);
        return Prepare(storage, scope.Tenant);
    }
}

sealed class ServiceCollectionRead<TRow>(ExecutionDefinitionDocument declaration, string id, string route,
    RelationQuery<string, TRow[]> query, ServiceQueryLimits limits)
    : ServiceCollectionRead(declaration, id, route, typeof(TRow[]))
{
    const RelationQueryConsistency Consistency = RelationQueryConsistency.SingleSnapshot;

    internal override ExecutionDefinitionReference Register(ServiceImplementationPlan plan) =>
        plan.Query(query, Operation.Query.RevisionId, limits.MaximumRows, limits.MaximumBytes, Consistency);

    internal override CollectionBinding Prepare(IServicePersistence storage, string tenant)
    {
        var reader = ServiceQueryConsistencyValidation.Require(storage.Query(query, limits.MaximumRows, limits.MaximumBytes, Consistency), Consistency);
        return new(Operation, tenant, async (scope, ct) => await reader.ReadAsync(scope, ct).ConfigureAwait(false));
    }

    // Follow the actual result back to its source. An unused filter or an equality under OR is insufficient.
    internal override void RequireScope(FieldName owner)
    {
        var request = query.CompilationRequest;
        var definition = (QueryDefinition)request.DefinitionDocument.Definition;
        var nodes = definition.Body.Nodes.ToDictionary(n => n.Id);
        if (definition.Results is not [var result] || definition.Body.Parameters is not [var parameter]
            || parameter.Id != query.Parameter || parameter.Presence != FieldPresence.Required
            || parameter.Type != new ScalarTypeRef(ScalarTypeKind.String))
            throw Unsafe();
        var cursor = nodes[result.Input];
        if (cursor is ProjectQueryNode projection) cursor = nodes[projection.Input];
        var filters = new List<Expr>();
        while (cursor is FilterQueryNode filter)
        {
            filters.Add(filter.Predicate);
            cursor = nodes[filter.Input];
        }
        if (cursor is not SourceQueryNode source) throw Unsafe();
        var shape = request.ShapeDocuments.Single(d => d.Graph.Id == source.Shape.GraphId).Graph.GetShape(source.Shape);
        var field = shape.Fields.FirstOrDefault(f => f.Name == owner);
        if (field is not { Cardinality: FieldCardinality.Single, Type: ScalarTypeRef { Kind: ScalarTypeKind.String } })
            throw Unsafe();
        var key = new FieldExpr(FieldPath.FromField(owner.Value), source.Binding);
        var scope = new ParameterExpr(query.Parameter.Value);
        if (!filters.Any(Scoped)) throw Unsafe();

        bool Scoped(Expr expr) => expr switch
        {
            BinaryExpr { Operator: BinaryOperator.And } andExpr => Scoped(andExpr.Left) || Scoped(andExpr.Right),
            BinaryExpr { Operator: BinaryOperator.Eq } eq =>
                eq.Left == key && eq.Right == scope || eq.Left == scope && eq.Right == key,
            _ => false
        };

        ServiceBindingValidationException Unsafe() => ServiceBindingValidationException.Error(
            "services.binding.unscopedCollection", $"Collection requires a single source filtered by '{owner.Value}' equal to the scope parameter.",
            "/bindings/collection");
    }
}

sealed class CollectionBinding(ServiceQueryOperation operation, string tenant, Func<string, CancellationToken, Task<object>> read)
    : ServiceBinding(operation.Id)
{
    internal string Tenant => tenant;
    internal Task<object> ReadAsync(string scope, CancellationToken ct) => read(scope, ct);
    internal override void Validate(ServiceOperation declared)
    {
        if (declared != operation)
            throw ServiceBindingValidationException.Error("services.binding.inexact", "Collection operation mismatch.", "/bindings/collection");
    }
}

public sealed partial class ServiceRuntime
{
    // A non-reusable revision brackets the data read, including absence and overflow.
    // Rechecking only the capability would miss removal followed by re-grant.
    sealed record ReadAdmission(ScopeRef Scope, long? Revision);

    async ValueTask<ReadAdmission?> AdmitReadAsync(OperationContext context, ServiceOperation operation, string? tenant)
    {
        var (scope, revision) = authorization is IdentityServiceInvocationAuthorization { Directory: { } directory } policy
            ? await policy.ResolveAsync(context, operation, directory).ConfigureAwait(false)
            : (await authorization.AdmitAsync(context, operation).ConfigureAwait(false), (long?)null);
        return scope is not null && scope.Id == tenant && scope.ResolvePartitionKey() == tenant
            ? new(scope, revision) : null;
    }

    async ValueTask<bool> StillAdmittedAsync(OperationContext context, ServiceOperation operation, ReadAdmission admission) =>
        admission.Revision is null ||
        (await AdmitReadAsync(context, operation, admission.Scope.Id).ConfigureAwait(false))?.Revision == admission.Revision;

    /// <summary>Read the complete typed array for the admitted tenant. No request parameters can supply the scope.</summary>
    /// <remarks>Denied access returns Forbidden. Complete-result overflow returns DomainError with an
    /// <see cref="ApiProblem"/> and no rows. Other provider failures and cancellation propagate.</remarks>
    public async Task<(ApiResultKind Kind, object? Value)> ReadCollectionAsync(OperationContext context, string operationId)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfCancellationRequested();
        if (!operations.TryGetValue(operationId, out var linked) || linked.Binding is not CollectionBinding binding)
            throw new ArgumentException("Expected a collection operation.", nameof(operationId));
        var scope = await AdmitReadAsync(context, linked.Operation, binding.Tenant).ConfigureAwait(false);
        if (scope is null) return (ApiResultKind.Forbidden, null);
        (ApiResultKind, object?) result;
        try
        {
            result = (ApiResultKind.Success, await binding.ReadAsync(scope.Scope.Id, context.CancellationToken).ConfigureAwait(false));
        }
        catch (RelationQueryResultLimitExceededException)
        {
            result = (ApiResultKind.DomainError, new ApiProblem(ApiProblemCodes.QueryResultLimitExceeded,
                "The complete collection exceeds the configured result limit."));
        }
        return await StillAdmittedAsync(context, linked.Operation, scope).ConfigureAwait(false)
            ? result : (ApiResultKind.Forbidden, null);
    }
}
