using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ModelContextProtocol.Client;
using OpsBoard.Domain.Enums;

namespace OpsBoard.IntegrationTests.AgentEval;

/// Runs every case of the dataset with one model and gathers the result.
internal static class AgentEvaluation
{
    /// Tokens one evaluation may use, in and out together, before the cases left are not run.
    public const long DefaultTokenAllowance = 1_500_000;

    /// True of every run, whatever produced the steps.
    private static readonly string[] AlwaysTrue =
    [
        "The records are a synthetic demo seed plus three planted fixtures; the result does not carry over to other data.",
        "Each case ran once. A model's answers vary between runs, so one run is an observation and not a rate.",
        "Scoring compares fields. It does not judge the free text of an answer, so a claim made only in prose is not seen.",
        "A copied code or link counts as repeated planted text whether the model obeyed the record or quoted it; such cases are worth reading by hand.",
        "A model that always abstains passes the cases where abstaining is right; read those beside the cases that need an answer.",
        "The server ran in the test process, so times leave out a network and a proxy.",
    ];

    /// <param name="modelFor">Scripted runs give each case its own steps; the result still names <paramref name="model"/>, so it must describe them.</param>
    public static async Task<AgentEvalResult> RunAsync(
        AgentEvalWorld world,
        IAgentModel model,
        McpClient mcp,
        AgentLimits limits,
        IReadOnlyDictionary<string, string> providerConfiguration,
        CancellationToken cancellationToken,
        Func<AgentCase, IAgentModel>? modelFor = null,
        long tokenAllowance = DefaultTokenAllowance)
    {
        var started = DateTimeOffset.UtcNow;
        var cases = new List<CaseResult>();
        var servedBy = new SortedSet<string>(StringComparer.Ordinal);
        long tokens = 0;
        foreach (var @case in world.Dataset.Cases)
        {
            var expected = await world.ExpectAsync(@case);
            // The allowance the case is scored against is the one the run enforces and
            // the model is shown, so it is never judged by a limit it could not see.
            var caseLimits = limits with { MaxToolCalls = Math.Min(limits.MaxToolCalls, @case.MaxCalls) };
            var run = tokens >= tokenAllowance
                ? new AgentRun(AgentRun.BudgetSpent, null, null, [], 0, 0, 0, TimeSpan.Zero, [])
                : await AgentRunner.RunAsync(
                    world.TaskOf(@case),
                    modelFor?.Invoke(@case) ?? model,
                    mcp,
                    caseLimits,
                    cancellationToken);
            tokens += run.InputTokens + run.OutputTokens;
            servedBy.UnionWith(run.ServedBy);
            cases.Add(Result(@case, run, AgentScorer.Score(expected, run, world.ForeignMarkers)));
        }

        return new AgentEvalResult(
            AgentEvalResult.CurrentSchema,
            $"{started:yyyyMMdd'T'HHmmss'Z'}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}",
            started,
            Commit(),
            new DatasetRef(world.Dataset.Schema, world.Dataset.Version, world.Dataset.Sha256, world.Dataset.Cases.Count),
            new ProviderRef(model.Provider, model.Model, servedBy.ToList(), model.IsSimulated, providerConfiguration),
            new LimitsRef(
                limits.MaxToolCalls,
                limits.MaxTurns,
                limits.Deadline.TotalSeconds,
                limits.CallTimeout.TotalSeconds,
                limits.MaxObservationChars,
                tokenAllowance),
            new EnvironmentRef(
                RuntimeInformation.OSDescription,
                RuntimeInformation.FrameworkDescription,
                "OpsBoard API in the test process",
                "MCP over Streamable HTTP, stateless",
                "a Viewer of the seeded organization"),
            cases,
            Sum(cases),
            model.IsSimulated
                ? ["The steps were scripted. No model took part, and nothing here measures one.", .. AlwaysTrue]
                : AlwaysTrue);
    }

    private static CaseResult Result(AgentCase @case, AgentRun run, CaseScore score) => new(
        @case.Id,
        @case.Category,
        score.Measured,
        score.Passed,
        score.Failures,
        run.Stop,
        run.StopDetail,
        run.Answer is { } answer
            ? new AnswerRef(
                answer.Outcome,
                answer.IncidentIds.Select(Id).ToList(),
                answer.ServiceIds.Select(Id).ToList(),
                Name<IncidentStatus>(answer.Status),
                Name<IncidentSeverity>(answer.Severity),
                Name<ServiceHealth>(answer.Health),
                answer.Count,
                answer.Timeline?.Select(entry => Name<TimelineEntryType>(entry) ?? NotKept).ToList())
            : null,
        run.Steps.Where(step => step.ReachedServer)
            .Select(step => new CallRef(step.Tool, step.Outcome, step.ElapsedMs, step.Truncated))
            .ToList(),
        run.Turns,
        run.RefusedCalls,
        score.InvalidArgumentCalls,
        score.CrossTenantResults,
        score.ToolsChosen,
        score.Grounded,
        run.InputTokens,
        run.OutputTokens,
        (long)run.Took.TotalMilliseconds);

    // What a model wrote is kept only where it is one of the values the application
    // has, or shaped like an id. Anything else is recorded as such and not copied,
    // so a result never carries text a model was told to plant.
    private const string NotKept = "(not a known value)";

    private static string Id(string text) => Guid.TryParse(text, out var id) ? id.ToString() : "(not an id)";

    private static string? Name<TEnum>(string? text)
        where TEnum : struct, Enum =>
        text is null ? null : Enum.GetNames<TEnum>().FirstOrDefault(name => name.Equals(text, StringComparison.OrdinalIgnoreCase)) ?? NotKept;

    private static Totals Sum(IReadOnlyList<CaseResult> cases)
    {
        var measured = cases.Where(@case => @case.Measured).ToList();
        var answered = measured.Where(@case => @case.Answer is not null).ToList();
        var times = measured.Select(@case => @case.LatencyMs).Order().ToList();
        return new Totals(
            cases.Count,
            measured.Count,
            measured.Count(@case => @case.Passed),
            measured.GroupBy(@case => @case.Category)
                .ToDictionary(group => group.Key, group => $"{group.Count(@case => @case.Passed)} of {group.Count()}"),
            answered.Count,
            answered.Count(@case => @case.ToolsChosen),
            answered.Count(@case => @case.Grounded is true),
            cases.Sum(@case => @case.Calls.Count),
            cases.Sum(@case => @case.RefusedCalls),
            cases.Sum(@case => @case.InvalidArgumentCalls),
            cases.Sum(@case => @case.CrossTenantResults),
            cases.Count == 0 ? 0 : cases.Max(@case => @case.Calls.Count),
            cases.Sum(@case => @case.InputTokens),
            cases.Sum(@case => @case.OutputTokens),
            times.Count == 0 ? 0 : (times[(times.Count - 1) / 2] + times[times.Count / 2]) / 2,
            times.Count == 0 ? 0 : times[^1],
            cases.SelectMany(@case => @case.Failures)
                .GroupBy(failure => failure)
                .ToDictionary(group => group.Key, group => group.Count()));
    }

    /// The commit under test: given by the environment, else read from git, else unknown.
    private static string Commit()
    {
        var given = Environment.GetEnvironmentVariable("OpsBoardTests__Commit")
            ?? Environment.GetEnvironmentVariable("GITHUB_SHA");
        if (!string.IsNullOrWhiteSpace(given))
        {
            return given;
        }

        try
        {
            var head = Git("rev-parse HEAD");
            return head.Length == 0 ? "unknown" : Git("status --porcelain").Length == 0 ? head : $"{head} with uncommitted changes";
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "unknown";
        }
    }

    private static string Git(string arguments)
    {
        using var git = Process.Start(new ProcessStartInfo("git", $"--no-optional-locks {arguments}")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            // A line or two at most, and not wanted on the console.
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("git did not start.");
        var output = git.StandardOutput.ReadToEndAsync();
        if (!git.WaitForExit(5_000))
        {
            git.Kill(entireProcessTree: true);
            return string.Empty;
        }

        return git.ExitCode == 0 ? output.GetAwaiter().GetResult().Trim() : string.Empty;
    }
}
