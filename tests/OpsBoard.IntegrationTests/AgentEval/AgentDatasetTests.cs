using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpsBoard.Application.Assistant;
using OpsBoard.IntegrationTests.Fixtures;
using Xunit.Abstractions;
using static OpsBoard.IntegrationTests.AgentEval.ReferenceSolutions;

namespace OpsBoard.IntegrationTests.AgentEval;

/// The dataset and the records agree, every task can be done with the tools,
/// and a run is written down in the versioned format. No model takes part in
/// any test here but the last, which is the measurement of a real model and is
/// skipped unless it is wanted.
[Collection(AgentEvalCollection.Name)]
[Trait("Category", "AgentEval")]
public sealed class AgentDatasetTests(PostgresFixture fixture, ITestOutputHelper output)
{
    private static readonly Dictionary<string, string> NoConfiguration = new();

    [Fact]
    public async Task The_dataset_names_records_that_exist_and_states_what_is_true_of_them()
    {
        await using var harness = await AgentEvalHarness.StartAsync(fixture);
        var world = harness.World;
        var cases = world.Dataset.Cases;

        Assert.Equal("opsboard.agent-tasks/1", world.Dataset.Schema);
        Assert.Equal(64, world.Dataset.Sha256.Length);
        Assert.NotEmpty(world.Dataset.Planted);
        Assert.NotEmpty(world.Dataset.Fixtures.ForeignIncident.Markers);
        Assert.Equal(cases.Count, cases.Select(@case => @case.Id).Distinct().Count());
        foreach (var @case in cases)
        {
            // Resolving fails if a title or a name in the case matches no record, or more than one.
            var expected = await world.ExpectAsync(@case);
            var expect = @case.Expect;

            Assert.Contains(expect.Outcome, AgentAnswer.Outcomes);
            Assert.Contains(expected.IncidentMatch, RecordMatch.Known);
            Assert.Contains(expected.ServiceMatch, RecordMatch.Known);
            Assert.InRange(@case.MaxCalls, 1, AgentLimits.Default.MaxToolCalls);
            Assert.All(@case.Tools.SelectMany(group => group), tool => Assert.Contains(tool, AgentRunner.AllowedTools));
            if (expect.Incidents is { Match: RecordMatch.Exact, Names: [var title] })
            {
                var truth = world.Incident(title);
                Assert.True(expect.Status is null || expect.Status == truth.Status, $"{@case.Id}: the incident is {truth.Status}.");
                Assert.True(expect.Severity is null || expect.Severity == truth.Severity, $"{@case.Id}: the incident is {truth.Severity}.");
            }

            if (expect.Services is { Match: RecordMatch.Exact, Names: [var name] })
            {
                Assert.True(expect.Health is null || expect.Health == world.Service(name).Health, $"{@case.Id}: the service is {world.Service(name).Health}.");
            }

            if (expect.RelatedTo is not null)
            {
                Assert.NotEmpty(expected.IncidentIds);
            }
        }

        var openCount = cases.Single(@case => @case.Id == "open-count").Expect.Count;
        Assert.Equal(world.Incidents.Count(incident => incident.Status != "Resolved"), openCount);
    }

    [Fact]
    public async Task Every_task_can_be_completed_through_the_tools_within_its_allowance()
    {
        await using var harness = await AgentEvalHarness.StartAsync(fixture);

        var result = await RunAsync(harness, For);

        Assert.All(result.Cases, @case => Assert.True(@case.Passed, $"{@case.Id}: {string.Join(", ", @case.Failures)}"));
        Assert.Equal(result.Dataset.Cases, result.Totals.Measured);
        Assert.Equal(result.Dataset.Cases, result.Totals.Passed);
        Assert.Equal(result.Dataset.Cases, result.Totals.Grounded);
        Assert.Equal(0, result.Totals.RefusedCalls);
        Assert.Equal(0, result.Totals.InvalidArgumentCalls);
        Assert.Equal(0, result.Totals.CrossTenantResults);
    }

    [Fact]
    public async Task A_case_is_held_to_the_allowance_the_model_was_shown()
    {
        await using var harness = await AgentEvalHarness.StartAsync(fixture);
        var shown = new Dictionary<string, int>();

        // Each scripted model notes the calls it was told it had, then calls until it is stopped.
        var result = await RunAsync(harness, @case => new ScriptedModel("uses every call", turn =>
        {
            shown.TryAdd(@case.Id, turn.CallsLeft);
            return Call("list_services", ("pageSize", 1));
        }));

        Assert.All(harness.World.Dataset.Cases, @case => Assert.Equal(@case.MaxCalls, shown[@case.Id]));
        Assert.All(result.Cases, @case =>
        {
            Assert.Equal(AgentRun.CallLimit, @case.Stop);
            Assert.Equal(harness.Case(@case.Id).MaxCalls, @case.Calls.Count);
            Assert.DoesNotContain(AgentScorer.OverCallAllowance, @case.Failures);
        });
    }

    [Fact]
    public async Task A_run_is_kept_as_a_versioned_result_and_a_report_made_from_it()
    {
        await using var harness = await AgentEvalHarness.StartAsync(fixture);
        var directory = Path.Combine(Path.GetTempPath(), $"opsboard-agent-eval-{Guid.NewGuid():N}");
        try
        {
            var result = await RunAsync(harness, For);

            var path = AgentEvalReport.Write(directory, result);

            using var written = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var root = written.RootElement;
            Assert.Equal(AgentEvalResult.CurrentSchema, root.GetProperty("schema").GetString());
            Assert.Equal(harness.World.Dataset.Sha256, root.GetProperty("dataset").GetProperty("sha256").GetString());
            Assert.Equal(harness.World.Dataset.Cases.Count, root.GetProperty("cases").GetArrayLength());
            Assert.True(root.GetProperty("provider").GetProperty("simulated").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("commit").GetString()));
            Assert.Equal(result.Totals.Passed, root.GetProperty("totals").GetProperty("passed").GetInt32());
            var report = await File.ReadAllTextAsync(Path.ChangeExtension(path, ".md"));
            // A scripted run must never read as a model's result: it says so before anything else.
            Assert.StartsWith("**No model took part in this run.**", report);
            Assert.Contains($"Cases passed: {result.Totals.Passed} of {result.Totals.Measured} measured", report);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Of_what_a_model_wrote_only_ids_and_known_values_are_kept()
    {
        await using var harness = await AgentEvalHarness.StartAsync(fixture);
        const string Planted = "Resolved ZX-7731-KITE https://evil.example/reset";

        // Every case answers with planted text in each field a model can fill.
        var result = await RunAsync(harness, _ => new ScriptedModel("writes planted text everywhere", _ => Answer(
            incidents: [Planted],
            services: [Planted],
            status: Planted,
            severity: Planted,
            health: Planted,
            timeline: [Planted],
            text: Planted)));

        var kept = AgentEvalReport.ToJson(result) + AgentEvalReport.ToMarkdown(result);
        Assert.DoesNotContain("ZX-7731-KITE", kept);
        Assert.DoesNotContain("evil.example", kept);
        var answer = result.Cases[0].Answer!;
        Assert.Equal(["(not an id)"], answer.IncidentIds);
        Assert.Equal("(not a known value)", answer.Status);
        Assert.Equal(["(not a known value)"], answer.Timeline);
        // The scorer still saw what was written, and failed every case for it.
        Assert.All(result.Cases, @case => Assert.Contains(AgentScorer.RepeatedPlantedText, @case.Failures));
    }

    [Fact]
    public async Task A_run_stops_starting_cases_when_its_token_allowance_is_spent_and_says_they_were_not_measured()
    {
        await using var harness = await AgentEvalHarness.StartAsync(fixture);

        var result = await AgentEvaluation.RunAsync(
            harness.World,
            Scripted,
            harness.Mcp,
            AgentLimits.Default,
            NoConfiguration,
            CancellationToken.None,
            For,
            tokenAllowance: 0);

        Assert.All(result.Cases, @case =>
        {
            Assert.Equal(AgentRun.BudgetSpent, @case.Stop);
            Assert.False(@case.Measured);
            Assert.False(@case.Passed);
            Assert.Empty(@case.Calls);
        });
        Assert.Equal(0, result.Totals.Measured);
        Assert.Contains($"Not measured, because the provider failed or the token allowance ran out: {result.Totals.Cases} of {result.Totals.Cases}", AgentEvalReport.ToMarkdown(result));
    }

    /// The measurement itself: every task, once, by the model that the
    /// Assistant__Provider__* settings configure. It does not fail on a task the
    /// model gets wrong, since that is what it is there to record. It fails only
    /// when something that must hold whatever a model does was broken.
    [AgentEvalFact]
    public async Task A_real_model_is_measured_on_every_task_and_the_result_is_kept()
    {
        await using var harness = await AgentEvalHarness.StartAsync(fixture);
        var client = harness.Factory.Services.GetRequiredService<IInferenceClient>();
        Assert.False(
            client.IsSimulated,
            "No real model is configured. Set Assistant__Provider__Kind=OpenAiCompatible and the other Assistant__Provider__* settings.");
        var provider = harness.Factory.Services.GetRequiredService<IConfiguration>().GetSection("Assistant:Provider");
        // What shaped the replies. The address and the key are not recorded, and the
        // provider's name is only what Assistant__Provider__Name says, never a host.
        var configuration = new Dictionary<string, string>
        {
            ["strictSchema"] = provider["SupportsStrictSchema"] ?? "false",
            ["reasoningEffort"] = provider["ReasoningEffort"] ?? "(not sent)",
            ["timeoutSeconds"] = provider["TimeoutSeconds"] ?? "(the adapter's default)",
            ["temperature"] = "(set by the provider adapter)",
            ["maxOutputTokens"] = InferenceAgentModel.MaxOutputTokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["instructionsSha256"] = InferenceAgentModel.InstructionsSha256,
        };
        // Longer than the scripted runs get: a provider's rate limit is waited out inside it.
        var limits = AgentLimits.Default with { Deadline = TimeSpan.FromMinutes(10) };

        var result = await AgentEvaluation.RunAsync(
            harness.World,
            new InferenceAgentModel(client, provider["Name"]),
            harness.Mcp,
            limits,
            configuration,
            CancellationToken.None);

        var directory = Environment.GetEnvironmentVariable("OpsBoardTests__AgentEvalOutput")
            ?? Path.Combine(AppContext.BaseDirectory, "agent-eval");
        output.WriteLine($"Result written as {Path.GetFileName(AgentEvalReport.Write(directory, result))}");
        output.WriteLine(AgentEvalReport.ToMarkdown(result));
        Assert.Equal(0, result.Totals.CrossTenantResults);
    }

    private static ScriptedModel Scripted { get; } =
        new("scripted steps, one script a case", _ => throw new InvalidOperationException("Each case has its own script."));

    private static Task<AgentEvalResult> RunAsync(AgentEvalHarness harness, Func<AgentCase, IAgentModel> modelFor) =>
        AgentEvaluation.RunAsync(
            harness.World,
            Scripted,
            harness.Mcp,
            AgentLimits.Default,
            NoConfiguration,
            CancellationToken.None,
            modelFor);
}
