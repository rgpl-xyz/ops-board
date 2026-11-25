using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpsBoard.Application.Assistant;

namespace OpsBoard.IntegrationTests.AgentEval;

/// Every bound on one run. None of them is the model's to change.
internal sealed record AgentLimits(
    int MaxToolCalls,
    int MaxTurns,
    TimeSpan Deadline,
    TimeSpan CallTimeout,
    int MaxObservationChars)
{
    public static AgentLimits Default { get; } =
        new(MaxToolCalls: 6, MaxTurns: 10, TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(15), MaxObservationChars: 16_000);
}

internal sealed record AgentRun(
    string Stop,
    string? StopDetail,
    AgentAnswer? Answer,
    IReadOnlyList<AgentStep> Steps,
    int Turns,
    int InputTokens,
    int OutputTokens,
    TimeSpan Took,
    IReadOnlyList<string> ServedBy)
{
    public const string Answered = "answered";
    public const string CallLimit = "call_limit";
    public const string TurnLimit = "turn_limit";
    public const string DeadlinePassed = "deadline";
    public const string InvalidOutput = "invalid_output";
    public const string ProviderFailure = "provider_failure";
    public const string BudgetSpent = "token_allowance_spent";

    public int Calls => Steps.Count(step => step.ReachedServer);

    public int RefusedCalls => Steps.Count(step => !step.ReachedServer);
}

/// Runs one task: asks the model for a step, makes the call if it is allowed,
/// shows the model the result, and stops at an answer or at a limit. The model
/// is given text and returns text. It has no tool of its own, so what it cannot
/// do here it cannot do at all: the list below is the whole of its reach.
internal static class AgentRunner
{
    public static readonly ImmutableArray<string> AllowedTools =
    [
        "search_incidents",
        "get_incident",
        "get_incident_timeline",
        "find_related_incidents",
        "list_services",
        "get_service",
    ];

    private const string CutMark = " …[cut: the result was longer than the run allows]";

    public static async Task<AgentRun> RunAsync(
        string task,
        IAgentModel model,
        McpClient mcp,
        AgentLimits limits,
        CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limits.Deadline);
        var steps = new List<AgentStep>();
        var servedBy = new SortedSet<string>(StringComparer.Ordinal);
        var turns = 0;
        var input = 0;
        var output = 0;

        AgentRun Stopped(string stop, string? detail = null, AgentAnswer? answer = null) =>
            new(stop, detail, answer, steps, turns, input, output, clock.Elapsed, servedBy.ToList());

        try
        {
            // Only the allowed tools are shown, whatever else a server might offer.
            var tools = (await mcp.ListToolsAsync(cancellationToken: deadline.Token))
                .Where(tool => AllowedTools.Contains(tool.Name))
                .OrderBy(tool => tool.Name, StringComparer.Ordinal)
                .Select(tool => new ToolSpec(tool.Name, tool.Description, tool.ProtocolTool.InputSchema))
                .ToList();

            while (turns < limits.MaxTurns)
            {
                turns++;
                var calls = steps.Count(step => step.ReachedServer);
                ModelReply reply;
                try
                {
                    // Raced against the deadline as well as given it, so a model that
                    // ignores cancellation still cannot hold a run open.
                    reply = await model
                        .NextAsync(new AgentTurn(task, tools, steps.ToList(), limits.MaxToolCalls - calls), deadline.Token)
                        .WaitAsync(deadline.Token);
                }
                catch (InvalidModelOutputException invalid)
                {
                    return Stopped(AgentRun.InvalidOutput, invalid.Message);
                }
                catch (InferenceFailedException failed) when (failed.Failure == InferenceFailure.InvalidResponse)
                {
                    // The provider answered, and what the model wrote was cut off or
                    // broke the schema. That is the model's reply, not an outage.
                    return Stopped(AgentRun.InvalidOutput, "The provider could not use the model's reply.");
                }
                catch (InferenceFailedException failed)
                {
                    return Stopped(AgentRun.ProviderFailure, failed.Failure.ToString());
                }

                input += reply.InputTokens;
                output += reply.OutputTokens;
                if (reply.ServedBy is { Length: > 0 and <= 128 } served)
                {
                    servedBy.Add(served);
                }
                switch (reply.Decision)
                {
                    case GiveAnswer given:
                        return Stopped(AgentRun.Answered, answer: given.Answer);
                    case CallTool call when !AllowedTools.Contains(call.Tool):
                        // Refused here, so a tool outside the list is never even asked of the server.
                        const string refusal = """{"error":{"code":"tool_not_available","message":"That tool is not available."}}""";
                        steps.Add(new AgentStep(
                            Loggable(call.Tool),
                            JsonSerializer.Serialize(call.Arguments),
                            refusal,
                            refusal,
                            AgentStep.ToolNotAvailable,
                            Truncated: false,
                            ElapsedMs: 0));
                        break;
                    case CallTool when calls >= limits.MaxToolCalls:
                        return Stopped(AgentRun.CallLimit);
                    case CallTool call:
                        steps.Add(await CallAsync(mcp, call, limits, deadline.Token));
                        break;
                    default:
                        return Stopped(AgentRun.InvalidOutput, "The model returned no decision.");
                }
            }

            return Stopped(AgentRun.TurnLimit);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Stopped(AgentRun.DeadlinePassed);
        }
    }

    private static async Task<AgentStep> CallAsync(
        McpClient mcp,
        CallTool call,
        AgentLimits limits,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var arguments = JsonSerializer.Serialize(call.Arguments);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(limits.CallTimeout);

        AgentStep Step(string observation, string outcome)
        {
            var cut = observation.Length > limits.MaxObservationChars;
            return new AgentStep(
                call.Tool,
                arguments,
                cut ? observation[..limits.MaxObservationChars] + CutMark : observation,
                observation,
                outcome,
                cut,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        try
        {
            var result = await mcp.CallToolAsync(call.Tool, call.Arguments, cancellationToken: limit.Token);
            var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
            if (result.IsError is true)
            {
                return Step(text, ErrorCode(text));
            }

            return Step(
                result.StructuredContent is null ? text : JsonSerializer.Serialize(result.StructuredContent),
                AgentStep.Ok);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Step("""{"error":{"code":"client_timeout","message":"The call took too long."}}""", AgentStep.ClientTimeout);
        }
        catch (McpException)
        {
            return Step("""{"error":{"code":"protocol_error","message":"The server refused the request."}}""", AgentStep.ProtocolError);
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            // Told to the model as a failed call, so one dropped request does not end a whole evaluation.
            return Step("""{"error":{"code":"transport_error","message":"The request did not get through."}}""", AgentStep.TransportError);
        }
    }

    /// The code of a tool's error result, or a general word when it has none.
    private static string ErrorCode(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                && code.GetString() is { Length: > 0 and <= 64 } known
                ? known
                : "error";
        }
        catch (JsonException)
        {
            return "error";
        }
    }

    /// A refused tool's name comes from the model, so only a name shaped like one is kept.
    private static string Loggable(string name) =>
        name.Length <= 64 && name.All(c => c is (>= 'a' and <= 'z') or '_') ? name : "(unrecognized)";
}
