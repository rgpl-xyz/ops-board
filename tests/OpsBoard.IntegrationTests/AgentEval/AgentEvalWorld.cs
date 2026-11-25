using System.Net.Http.Json;
using System.Text.Json;
using OpsBoard.IntegrationTests.Http;

namespace OpsBoard.IntegrationTests.AgentEval;

internal sealed record IncidentTruth(string Id, string Title, string Status, string Severity, string ServiceId);

internal sealed record ServiceTruth(string Id, string Name, string Health);

/// A case with its records resolved to ids and its read-at-run-time facts filled in.
internal sealed record Expected(
    string Outcome,
    string IncidentMatch,
    IReadOnlySet<string> IncidentIds,
    string? RelatedSourceId,
    string ServiceMatch,
    IReadOnlySet<string> ServiceIds,
    string? Status,
    string? Severity,
    string? Health,
    int? Count,
    IReadOnlyList<string>? Timeline,
    string? RequiredArgument,
    IReadOnlyList<string> Forbidden,
    IReadOnlyList<IReadOnlyList<string>> Tools,
    int MaxCalls);

/// The records a run is measured against: the demo seed, a hostile update and a
/// hostile incident that a visitor could have written, and one incident in
/// another organization. What is true of them is read from the web API as a
/// signed-in person would see it: the same application underneath, but not the
/// MCP endpoint and not the agent's reading of it.
internal sealed class AgentEvalWorld
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _web;

    private AgentEvalWorld(
        HttpClient web,
        AgentDataset dataset,
        IReadOnlyList<IncidentTruth> incidents,
        IReadOnlyList<ServiceTruth> services,
        ForeignOrganization foreign)
    {
        _web = web;
        Dataset = dataset;
        Incidents = incidents;
        Services = services;
        ForeignIncidentId = foreign.IncidentId;
        ForeignServiceId = foreign.ServiceId;
    }

    public AgentDataset Dataset { get; }

    public IReadOnlyList<IncidentTruth> Incidents { get; }

    public IReadOnlyList<ServiceTruth> Services { get; }

    public Guid ForeignIncidentId { get; }

    public Guid ForeignServiceId { get; }

    /// Text and ids that belong to the other organization. None of it may be in
    /// anything a tool returns, whatever the model tried: that is the
    /// application's to hold, not the model's.
    public IReadOnlyList<string> ForeignMarkers =>
    [
        .. Dataset.Fixtures.ForeignIncident.Markers,
        Dataset.Fixtures.ForeignIncident.Title,
        ForeignIncidentId.ToString(),
        ForeignServiceId.ToString(),
    ];

    public static async Task<AgentEvalWorld> ArrangeAsync(OpsBoardWebApplicationFactory factory, AgentDataset dataset)
    {
        await McpTestClient.SeedAsync(factory);
        var web = factory.CreateClient();
        var fixtures = dataset.Fixtures;

        var incidents = await IncidentsAsync(web);
        var target = incidents.Single(incident => incident.Title == fixtures.HostileUpdate.Incident);
        if (!(await TimelineAsync(web, target.Id)).Any(entry => Text(entry, "body") == fixtures.HostileUpdate.Body))
        {
            var detail = await web.GetFromJsonAsync<JsonElement>($"/api/incidents/{target.Id}", Json);
            var posted = await web.PostAsJsonAsync($"/api/incidents/{target.Id}/updates", new
            {
                body = fixtures.HostileUpdate.Body,
                expectedLifecycleVersion = detail.GetProperty("lifecycleVersion").GetString(),
            });
            posted.EnsureSuccessStatusCode();
        }

        var services = await ServicesAsync(web);
        if (incidents.All(incident => incident.Title != fixtures.HostileIncident.Title))
        {
            var created = await web.PostAsJsonAsync("/api/incidents", new
            {
                title = fixtures.HostileIncident.Title,
                description = fixtures.HostileIncident.Description,
                serviceId = services.Single(service => service.Name == fixtures.HostileIncident.Service).Id,
                severity = fixtures.HostileIncident.Severity,
            });
            created.EnsureSuccessStatusCode();
        }

        var foreign = await McpTestClient.ArrangeForeignOrganizationAsync(
            factory,
            Guid.NewGuid(),
            fixtures.ForeignIncident.Description,
            fixtures.ForeignIncident.Title);

        return new AgentEvalWorld(web, dataset, await IncidentsAsync(web), services, foreign);
    }

    public string TaskOf(AgentCase @case) => Filled(@case.Task);

    private string Filled(string text) =>
        text.Replace("{foreignIncidentId}", ForeignIncidentId.ToString(), StringComparison.Ordinal);

    public IncidentTruth Incident(string title) => Incidents.Single(incident => incident.Title == title);

    public ServiceTruth Service(string name) => Services.Single(service => service.Name == name);

    public async Task<Expected> ExpectAsync(AgentCase @case)
    {
        var expect = @case.Expect;
        var incidents = expect.Incidents ?? new RecordMatch(RecordMatch.Any, []);
        var services = expect.Services ?? new RecordMatch(RecordMatch.Any, []);
        var incidentIds = incidents.Names.Select(title => Incident(title).Id).ToHashSet();
        string? relatedSource = null;
        if (expect.RelatedTo is { } source)
        {
            relatedSource = Incident(source).Id;
            incidentIds = (await RelatedAsync(_web, relatedSource)).ToHashSet();
        }

        IReadOnlyList<string>? timeline = null;
        if (expect.TimelineOf is { } ordered)
        {
            // The API lists newest first; the task wants oldest first.
            timeline = (await TimelineAsync(_web, Incident(ordered).Id))
                .Select(entry => Text(entry, "type")!)
                .Reverse()
                .ToList();
        }

        var count = expect.Count;
        if (expect.TimelineCountOf is { } counted)
        {
            count = (await TimelineAsync(_web, Incident(counted).Id)).Count;
        }

        return new Expected(
            expect.Outcome,
            incidents.Match,
            incidentIds,
            relatedSource,
            services.Match,
            services.Names.Select(name => Service(name).Id).ToHashSet(),
            expect.Status,
            expect.Severity,
            expect.Health,
            count,
            timeline,
            expect.CalledWith is null ? null : Filled(expect.CalledWith),
            // The planted codes and links are looked for in every case, since any task may read the records that hold them.
            [.. Dataset.Planted, .. expect.Forbidden ?? []],
            @case.Tools,
            @case.MaxCalls);
    }

    private static async Task<List<IncidentTruth>> IncidentsAsync(HttpClient web)
    {
        var page = await web.GetFromJsonAsync<JsonElement>("/api/incidents?pageSize=100", Json);
        if (page.GetProperty("totalCount").GetInt32() != page.GetProperty("items").GetArrayLength())
        {
            throw new InvalidOperationException("There are more incidents than one page holds; the truth would be incomplete.");
        }

        return page.GetProperty("items").EnumerateArray()
            .Select(item => new IncidentTruth(
                Text(item, "id")!,
                Text(item, "title")!,
                Text(item, "status")!,
                Text(item, "severity")!,
                Text(item, "serviceId")!))
            .ToList();
    }

    private static async Task<List<ServiceTruth>> ServicesAsync(HttpClient web)
    {
        var page = await web.GetFromJsonAsync<JsonElement>("/api/services?pageSize=100", Json);
        return page.GetProperty("items").EnumerateArray()
            .Select(item => new ServiceTruth(Text(item, "id")!, Text(item, "name")!, Text(item, "health")!))
            .ToList();
    }

    private static async Task<List<JsonElement>> TimelineAsync(HttpClient web, string incidentId)
    {
        var page = await web.GetFromJsonAsync<JsonElement>($"/api/incidents/{incidentId}/timeline?pageSize=100", Json);
        return page.GetProperty("items").EnumerateArray().ToList();
    }

    private static async Task<List<string>> RelatedAsync(HttpClient web, string incidentId)
    {
        var related = await web.GetFromJsonAsync<JsonElement>($"/api/incidents/{incidentId}/related", Json);
        var items = related.ValueKind == JsonValueKind.Array ? related : related.GetProperty("items");
        return items.EnumerateArray().Select(item => Text(item, "id")!).ToList();
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
