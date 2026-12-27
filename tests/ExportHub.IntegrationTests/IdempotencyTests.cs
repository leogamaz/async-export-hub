using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace ExportHub.IntegrationTests;

[Collection(ExportHubCollection.Name)]
public sealed class IdempotencyTests(ExportHubFixture hub)
{
    [Fact]
    public async Task ConcurrentRequests_WithSameKey_CreateOneJobAndReturnItToEveryCaller()
    {
        // Several rounds, because a single one can miss the race by chance.
        for (var round = 0; round < 5; round++)
        {
            var key = Guid.NewGuid().ToString();

            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PostAsync(key)));

            Assert.Single(results, r => r.Status == HttpStatusCode.Accepted);
            Assert.Equal(7, results.Count(r => r.Status == HttpStatusCode.OK));
            Assert.Single(results.Select(r => r.JobId).Distinct());
        }
    }

    private async Task<(HttpStatusCode Status, Guid? JobId)> PostAsync(string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/exports")
        {
            Content = JsonContent.Create(new { format = "Csv", region = "North" })
        };
        request.Headers.Add("Idempotency-Key", key);

        using var response = await hub.Client.SendAsync(request);
        if (!response.IsSuccessStatusCode) return (response.StatusCode, null);

        var job = await response.Content.ReadFromJsonAsync<JsonNode>();
        return (response.StatusCode, job!["id"]!.GetValue<Guid>());
    }
}
