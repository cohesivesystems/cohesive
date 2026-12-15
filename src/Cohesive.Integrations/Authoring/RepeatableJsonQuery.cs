using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>A declared external Request realized by a deterministic, side-effect-free provider calculation.</summary>
public sealed class RepeatableJsonQuery<TInput,TResult>
{
    readonly HttpClient client;
    readonly string path;
    readonly JsonSerializerOptions? json;

    internal RepeatableJsonQuery(RequestContractReference definition,HttpClient client,string path,JsonSerializerOptions? json)
    {
        Definition=definition;
        this.client=client;
        this.path=ProviderJsonPath.RequireRelative(path);
        this.json=json;
    }

    /// <summary>Exact semantic Request associated with the physical computation.</summary>
    public RequestContractReference Definition { get; }

    /// <summary>Make one invocation and return its typed result. An outage or unreadable result leaves the computation unresolved.</summary>
    public async Task<TResult> ExecuteAsync(TInput input,CancellationToken cancellationToken=default)
    {
        using var response=await client.PostAsJsonAsync(path,input,json,cancellationToken);
        if(response.StatusCode!=HttpStatusCode.OK)
            throw new HttpRequestException($"Unexpected provider query status {(int)response.StatusCode}.",null,response.StatusCode);
        return await response.Content.ReadFromJsonAsync<TResult>(json,cancellationToken)
            ?? throw new JsonException("Provider returned a null query result.");
    }
}
