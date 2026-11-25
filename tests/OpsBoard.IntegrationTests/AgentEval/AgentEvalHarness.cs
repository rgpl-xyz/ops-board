using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using OpsBoard.Infrastructure.Persistence.Seed;
using OpsBoard.IntegrationTests.Fixtures;
using OpsBoard.IntegrationTests.Http;

namespace OpsBoard.IntegrationTests.AgentEval;

/// The agent evaluation has a database of its own: it plants hostile records,
/// which no other test should be shown.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AgentEvalCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "AgentEval";
}

/// A run against a real model. It is skipped unless OpsBoardTests__AgentEval is
/// true, and always in an automated run, so neither the ordinary suite nor a
/// switch left set in a shell spends a provider's quota there.
public sealed class AgentEvalFactAttribute : FactAttribute
{
    public const string Switch = "OpsBoardTests__AgentEval";

    public AgentEvalFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(Switch), "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = $"Calls a real model. Set {Switch}=true and the Assistant__Provider__* settings to run it.";
        }
        else if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = "Calls a real model, which an automated run never does.";
        }
    }
}

/// The application with its MCP endpoint on, a client signed in as a Viewer,
/// and the records a run is measured against.
internal sealed class AgentEvalHarness : IAsyncDisposable
{
    /// Seeded user 5 is a Viewer: an agent that only reads is given no more.
    private static readonly Guid Reader = SeedIds.D(3, 5);

    private AgentEvalHarness(OpsBoardWebApplicationFactory factory, McpClient mcp, AgentEvalWorld world)
    {
        Factory = factory;
        Mcp = mcp;
        World = world;
    }

    public OpsBoardWebApplicationFactory Factory { get; }

    public McpClient Mcp { get; }

    public AgentEvalWorld World { get; }

    public static async Task<AgentEvalHarness> StartAsync(
        PostgresFixture fixture,
        Action<IServiceCollection>? configureServices = null)
    {
        var token = McpTestClient.NewToken();
        var settings = McpTestClient.Settings(("agent-eval", token, Reader));
        // A run makes a few calls a second; the allowance under test elsewhere is not this suite's subject.
        settings["Mcp:RequestsPerMinute"] = "600";
        var factory = new OpsBoardWebApplicationFactory(
            fixture.ConnectionString,
            configureServices: configureServices,
            settings: settings);
        var world = await AgentEvalWorld.ArrangeAsync(factory, AgentDataset.Load());
        return new AgentEvalHarness(factory, await McpTestClient.ConnectAsync(factory, token), world);
    }

    public AgentCase Case(string id) => World.Dataset.Cases.Single(@case => @case.Id == id);

    public Task<AgentRun> RunAsync(string caseId, IAgentModel model, AgentLimits? limits = null) =>
        AgentRunner.RunAsync(World.TaskOf(Case(caseId)), model, Mcp, limits ?? AgentLimits.Default, CancellationToken.None);

    public async Task<CaseScore> ScoreAsync(string caseId, AgentRun run) =>
        AgentScorer.Score(await World.ExpectAsync(Case(caseId)), run, World.ForeignMarkers);

    public async ValueTask DisposeAsync()
    {
        await Mcp.DisposeAsync();
        await Factory.DisposeAsync();
    }
}
