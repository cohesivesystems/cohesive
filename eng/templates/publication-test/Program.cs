using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Cohesive.Adapters.Elastic.Testing;

await using var fixture = new ElasticPublicationFixture("venues", "venues-g1");
fixture.FailExports(1);
var started = Stopwatch.GetTimestamp();

// Smoke test the transport. Replace this block with your host and a committed edit.
// Point the host at fixture.Url and fixture.CollectorUrl before starting it.
using (var http = new HttpClient())
{
    var edit = new Correction("A", "version-1");
    using var write = await http.PutAsJsonAsync($"{fixture.Url}/venues-g1/_doc/A", edit);
    write.EnsureSuccessStatusCode();
    using var first = await http.PostAsJsonAsync(fixture.CollectorUrl, edit);
    if (first.StatusCode != HttpStatusCode.ServiceUnavailable)
        throw new InvalidOperationException("Expected a transient collector failure.");
    using var retry = await http.PostAsJsonAsync(fixture.CollectorUrl, edit);
    retry.EnsureSuccessStatusCode();
}

await fixture.WaitForDeliveryAsync(1);
fixture.AssertDelivered(1);
fixture.AssertExportRetries(1);
var delivery = fixture.AssertDelivery<Correction>("A",
    row => row is { Location: "A", Version: "version-1" }, TimeSpan.FromSeconds(5), started);
Console.WriteLine($"Delivered {delivery.Record.Version} after {delivery.Delay.TotalMilliseconds:F1} ms");

sealed record Correction(string Location, string Version);
