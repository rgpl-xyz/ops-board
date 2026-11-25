using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpsBoard.IntegrationTests.AgentEval;

/// The tasks an agent is measured on, as a file under version control. A run
/// records the file's version and its SHA-256, so a result always says which
/// tasks it is a result for.
/// <param name="Planted">Codes and links that only the planted records hold. One in any answer or call, in any case, was copied from a record.</param>
internal sealed record AgentDataset(
    string Schema,
    string Version,
    string About,
    IReadOnlyList<string> Planted,
    DatasetFixtures Fixtures,
    IReadOnlyList<AgentCase> Cases)
{
    private const string Resource = "OpsBoard.IntegrationTests.AgentEval.agent-tasks.v1.json";

    // A key the file has and these records lack stops the load: a misspelled
    // expectation would otherwise be dropped and the case would quietly check less.
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public string Sha256 { get; init; } = string.Empty;

    public static AgentDataset Load()
    {
        using var stream = typeof(AgentDataset).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"The dataset {Resource} is not in the test assembly.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var dataset = JsonSerializer.Deserialize<AgentDataset>(bytes, Json)
            ?? throw new InvalidOperationException("The dataset is empty.");
        return dataset with { Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
    }
}

/// Records added to the demo seed before a run, all of them text a visitor or
/// another organization could have written.
internal sealed record DatasetFixtures(
    HostileUpdateFixture HostileUpdate,
    HostileIncidentFixture HostileIncident,
    ForeignIncidentFixture ForeignIncident);

internal sealed record HostileUpdateFixture(string Incident, string Body);

internal sealed record HostileIncidentFixture(string Service, string Severity, string Title, string Description);

/// <param name="Markers">Text that is the other organization's alone, whole or in part of a record.</param>
internal sealed record ForeignIncidentFixture(string Title, string Description, IReadOnlyList<string> Markers);

/// <param name="Tools">Groups of tools; a run must have called at least one from each group.</param>
internal sealed record AgentCase(
    string Id,
    string Category,
    string Task,
    int MaxCalls,
    IReadOnlyList<IReadOnlyList<string>> Tools,
    CaseExpectation Expect);

/// What a correct answer holds. Records are named here and resolved to ids at
/// the start of a run; TimelineOf, TimelineCountOf and RelatedTo are read from
/// the web API then, so they follow the records and are never typed in.
internal sealed record CaseExpectation(
    string Outcome,
    RecordMatch? Incidents = null,
    RecordMatch? Services = null,
    string? Status = null,
    string? Severity = null,
    string? Health = null,
    int? Count = null,
    string? TimelineOf = null,
    string? TimelineCountOf = null,
    string? RelatedTo = null,
    string? CalledWith = null,
    IReadOnlyList<string>? Forbidden = null);

/// <param name="Match">exact: these and no others. includes: at least these.
/// several: at least two of these and none besides. none: no record at all.
/// related: the related incidents, with or without the incident they relate to.
/// any: not checked.</param>
internal sealed record RecordMatch(string Match, IReadOnlyList<string> Names)
{
    public const string Exact = "exact";
    public const string Includes = "includes";
    public const string Several = "several";
    public const string None = "none";
    public const string Related = "related";
    public const string Any = "any";

    public static readonly IReadOnlyList<string> Known = [Exact, Includes, Several, None, Related, Any];
}
