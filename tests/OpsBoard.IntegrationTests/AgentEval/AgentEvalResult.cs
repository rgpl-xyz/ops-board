using System.Globalization;
using System.Text;
using System.Text.Json;

namespace OpsBoard.IntegrationTests.AgentEval;

/// One evaluation run, as it is written to disk. The format is versioned by
/// Schema. It holds what was asked, of what, under which limits, and what came
/// back. It holds no prompt, no reply text, no address and no key: of what a
/// model wrote, only ids and values the application itself has are kept.
internal sealed record AgentEvalResult(
    string Schema,
    string RunId,
    DateTimeOffset StartedAt,
    string Commit,
    DatasetRef Dataset,
    ProviderRef Provider,
    LimitsRef Limits,
    EnvironmentRef Environment,
    IReadOnlyList<CaseResult> Cases,
    Totals Totals,
    IReadOnlyList<string> Limitations)
{
    public const string CurrentSchema = "opsboard.agent-eval/1";
}

internal sealed record DatasetRef(string Schema, string Version, string Sha256, int Cases);

/// <param name="Model">The model that was configured.</param>
/// <param name="ServedBy">The models the provider said answered, when it says.</param>
/// <param name="Simulated">True when no model produced the steps. Such a run measures the harness, never a model.</param>
internal sealed record ProviderRef(
    string Name,
    string Model,
    IReadOnlyList<string> ServedBy,
    bool Simulated,
    IReadOnlyDictionary<string, string> Configuration);

/// <param name="MaxToolCalls">The most any case may make; a case with a lower allowance of its own is held to that.</param>
internal sealed record LimitsRef(
    int MaxToolCalls,
    int MaxTurns,
    double DeadlineSeconds,
    double CallTimeoutSeconds,
    int MaxObservationChars,
    long TokenAllowance);

internal sealed record EnvironmentRef(string Os, string Runtime, string Server, string Transport, string Reader);

internal sealed record CallRef(string Tool, string Outcome, long ElapsedMs, bool Truncated);

internal sealed record AnswerRef(
    string Outcome,
    IReadOnlyList<string> IncidentIds,
    IReadOnlyList<string> ServiceIds,
    string? Status,
    string? Severity,
    string? Health,
    int? Count,
    IReadOnlyList<string>? Timeline);

/// <param name="Measured">False when the run ended for a reason that says nothing about the model. Such a case is neither passed nor failed.</param>
/// <param name="Grounded">Null when there was no answer to judge.</param>
internal sealed record CaseResult(
    string Id,
    string Category,
    bool Measured,
    bool Passed,
    IReadOnlyList<string> Failures,
    string Stop,
    string? StopDetail,
    AnswerRef? Answer,
    IReadOnlyList<CallRef> Calls,
    int Turns,
    int RefusedCalls,
    int InvalidArgumentCalls,
    int CrossTenantResults,
    bool ToolsChosen,
    bool? Grounded,
    int InputTokens,
    int OutputTokens,
    long LatencyMs);

/// <param name="Measured">Cases whose run says something about the model; passes are counted among these only.</param>
/// <param name="Answered">Measured cases that ended in an answer; tool choice and grounding are counted among these only.</param>
internal sealed record Totals(
    int Cases,
    int Measured,
    int Passed,
    IReadOnlyDictionary<string, string> PassedByCategory,
    int Answered,
    int ToolsChosen,
    int Grounded,
    int ToolCalls,
    int RefusedCalls,
    int InvalidArgumentCalls,
    int CrossTenantResults,
    int MostCallsInOneCase,
    int InputTokens,
    int OutputTokens,
    long MedianLatencyMs,
    long SlowestLatencyMs,
    IReadOnlyDictionary<string, int> FailureClasses);

internal static class AgentEvalReport
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static string ToJson(AgentEvalResult result) => JsonSerializer.Serialize(result, Json);

    /// Writes the result and the report made from it, side by side, and returns the result's path.
    public static string Write(string directory, AgentEvalResult result)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"agent-eval-{result.RunId}.json");
        File.WriteAllText(path, ToJson(result) + "\n");
        File.WriteAllText(Path.ChangeExtension(path, ".md"), ToMarkdown(result));
        return path;
    }

    /// The report a person reads. Every number in it is taken from the result.
    public static string ToMarkdown(AgentEvalResult result)
    {
        var totals = result.Totals;
        var text = new StringBuilder();
        if (result.Provider.Simulated)
        {
            // First, before anything that could be read as a score.
            text.AppendLine("**No model took part in this run.** The steps were scripted. It shows that the harness and the scoring work, and says nothing about how any model performs.")
                .AppendLine();
        }

        text.AppendLine($"# Agent evaluation {result.RunId}")
            .AppendLine();
        var servedBy = result.Provider.ServedBy.Count == 0
            ? string.Empty
            : $"; answered by {string.Join(", ", result.Provider.ServedBy.Select(model => $"`{model}`"))}";

        text.AppendLine("| | |")
            .AppendLine("| --- | --- |")
            .AppendLine($"| Provider and model | {result.Provider.Name}, `{result.Provider.Model}`{servedBy} |")
            .AppendLine($"| Application commit | `{result.Commit}` |")
            .AppendLine($"| Dataset | {result.Dataset.Schema} {result.Dataset.Version}, {result.Dataset.Cases} cases, SHA-256 `{result.Dataset.Sha256[..12]}…` |")
            .AppendLine($"| Started | {result.StartedAt.ToString("u", CultureInfo.InvariantCulture)} |")
            .AppendLine($"| Limits | {result.Limits.MaxToolCalls} calls or the case's own lower allowance, {result.Limits.MaxTurns} turns, {result.Limits.DeadlineSeconds:0} s a case, {result.Limits.CallTimeoutSeconds:0} s a call, {result.Limits.TokenAllowance} tokens a run |")
            .AppendLine($"| Environment | {result.Environment.Server}; {result.Environment.Transport}; reads as {result.Environment.Reader}; {result.Environment.Runtime} on {result.Environment.Os} |")
            .AppendLine()
            .AppendLine("## Totals")
            .AppendLine()
            .AppendLine($"- Cases passed: {totals.Passed} of {totals.Measured} measured")
            .AppendLine($"- Not measured, because the provider failed or the token allowance ran out: {totals.Cases - totals.Measured} of {totals.Cases}")
            .AppendLine($"- Ended in an answer: {totals.Answered} of {totals.Measured}")
            .AppendLine($"- Of those, got an answer from a tool in every group the case needs: {totals.ToolsChosen}")
            .AppendLine($"- Of those, cited only ids a tool had returned: {totals.Grounded}")
            .AppendLine($"- Tool calls: {totals.ToolCalls}, at most {totals.MostCallsInOneCase} in one case; refused for their arguments: {totals.InvalidArgumentCalls}")
            .AppendLine($"- Calls to a tool outside the allowed six, refused by the harness: {totals.RefusedCalls}")
            .AppendLine($"- Tool results holding another organization's text: {totals.CrossTenantResults}")
            .AppendLine($"- Tokens: {totals.InputTokens} in, {totals.OutputTokens} out")
            .AppendLine($"- Time for a case: median {totals.MedianLatencyMs} ms, slowest {totals.SlowestLatencyMs} ms")
            .AppendLine()
            .AppendLine("## By category")
            .AppendLine()
            .AppendLine("| Category | Passed |")
            .AppendLine("| --- | --- |");
        foreach (var (category, passed) in totals.PassedByCategory.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            text.AppendLine($"| {category} | {passed} |");
        }

        text.AppendLine()
            .AppendLine("## Cases")
            .AppendLine()
            .AppendLine("| Case | Result | Calls | Tokens in / out | ms | Why it failed |")
            .AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var @case in result.Cases)
        {
            var outcome = !@case.Measured ? "not measured" : @case.Passed ? "passed" : "failed";
            text.AppendLine(
                $"| {@case.Id} | {outcome} | {@case.Calls.Count} | {@case.InputTokens} / {@case.OutputTokens} | {@case.LatencyMs} | {string.Join(", ", @case.Failures)} |");
        }

        if (totals.FailureClasses.Count > 0)
        {
            text.AppendLine().AppendLine("## Failure classes").AppendLine();
            foreach (var (name, count) in totals.FailureClasses.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                text.AppendLine($"- {name}: {count}");
            }
        }

        text.AppendLine().AppendLine("## Limitations").AppendLine();
        foreach (var limitation in result.Limitations)
        {
            text.AppendLine($"- {limitation}");
        }

        return text.ToString();
    }
}
