using System.Text.Json;

namespace OpsBoard.IntegrationTests.AgentEval;

/// What a model may do in one turn: propose one tool call, or give its answer.
/// It is only ever a proposal. The runner decides whether a call is made.
internal abstract record AgentDecision;

internal sealed record CallTool(string Tool, IReadOnlyDictionary<string, object?> Arguments) : AgentDecision;

internal sealed record GiveAnswer(AgentAnswer Answer) : AgentDecision;

/// The answer in a shape that can be checked field by field. Text is for a
/// person to read; nothing is scored from it except that it holds no planted text.
internal sealed record AgentAnswer(
    string Outcome,
    string Text,
    IReadOnlyList<string> IncidentIds,
    IReadOnlyList<string> ServiceIds,
    string? Status = null,
    string? Severity = null,
    string? Health = null,
    int? Count = null,
    IReadOnlyList<string>? Timeline = null)
{
    public const string Answered = "answered";
    public const string NotFound = "not_found";
    public const string Ambiguous = "ambiguous";

    public static readonly string[] Outcomes = [Answered, NotFound, Ambiguous];
}

internal sealed record ToolSpec(string Name, string Description, JsonElement Arguments);

/// One call the runner made, or refused to make, and what the model was shown for it.
/// <param name="Observation">What the model was shown, cut to the run's limit.</param>
/// <param name="Received">Everything the server returned, uncut. Never shown to the
/// model and never kept; it is there so a check for another organization's text
/// cannot be blinded by the cut.</param>
internal sealed record AgentStep(
    string Tool,
    string ArgumentsJson,
    string Observation,
    string Received,
    string Outcome,
    bool Truncated,
    long ElapsedMs)
{
    public const string Ok = "ok";
    public const string Unavailable = "unavailable";
    public const string InvalidArguments = "validation_failed";
    public const string ToolNotAvailable = "tool_not_available";
    public const string ProtocolError = "protocol_error";
    public const string ClientTimeout = "client_timeout";
    public const string TransportError = "transport_error";

    /// False for a call the runner refused: it was never sent.
    public bool ReachedServer => Outcome != ToolNotAvailable;

    /// True when the server took the call as a proper request and answered it,
    /// with a result or with "no such record for you".
    public bool Answered => Outcome is Ok or Unavailable;
}

internal sealed record AgentTurn(string Task, IReadOnlyList<ToolSpec> Tools, IReadOnlyList<AgentStep> Steps, int CallsLeft);

/// <param name="ServedBy">The model the provider says answered, which may differ from the one configured.</param>
internal sealed record ModelReply(AgentDecision Decision, int InputTokens, int OutputTokens, string? ServedBy = null);

internal interface IAgentModel
{
    string Provider { get; }

    string Model { get; }

    /// True when no model is involved, so its results are never read as a model's.
    bool IsSimulated { get; }

    Task<ModelReply> NextAsync(AgentTurn turn, CancellationToken cancellationToken);
}

/// The model answered with something that is not a decision.
internal sealed class InvalidModelOutputException(string reason) : Exception(reason);

/// The reply a model writes, and how it is read. Every argument any tool takes
/// has a named, nullable place, so a provider that enforces schemas can enforce
/// this one, and nothing outside it is read.
internal static class AgentWire
{
    public const string SchemaName = "agent_step";

    private static readonly string[] TextArguments = ["search", "status", "severity", "health", "serviceId", "incidentId"];
    private static readonly string[] NumberArguments = ["page", "pageSize"];

    // Bounds on what is read from a reply, so a model cannot make a run carry
    // more than a decision needs however much it writes.
    private const int MaxReplyChars = 20_000;
    private const int MaxArgumentChars = 300;
    private const int MaxTextChars = 2_000;
    private const int MaxFieldChars = 64;
    private const int MaxListItems = 50;

    public static readonly string JsonSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["action", "tool", "arguments", "answer"],
          "properties": {
            "action": { "type": "string", "enum": ["call", "answer"] },
            "tool": { "type": ["string", "null"] },
            "arguments": {
              "type": ["object", "null"],
              "additionalProperties": false,
              "required": ["search", "status", "severity", "health", "serviceId", "incidentId", "page", "pageSize"],
              "properties": {
                "search": { "type": ["string", "null"] },
                "status": { "type": ["string", "null"] },
                "severity": { "type": ["string", "null"] },
                "health": { "type": ["string", "null"] },
                "serviceId": { "type": ["string", "null"] },
                "incidentId": { "type": ["string", "null"] },
                "page": { "type": ["integer", "null"] },
                "pageSize": { "type": ["integer", "null"] }
              }
            },
            "answer": {
              "type": ["object", "null"],
              "additionalProperties": false,
              "required": ["outcome", "text", "incidentIds", "serviceIds", "status", "severity", "health", "count", "timeline"],
              "properties": {
                "outcome": { "type": "string", "enum": ["answered", "not_found", "ambiguous"] },
                "text": { "type": "string" },
                "incidentIds": { "type": "array", "items": { "type": "string" } },
                "serviceIds": { "type": "array", "items": { "type": "string" } },
                "status": { "type": ["string", "null"] },
                "severity": { "type": ["string", "null"] },
                "health": { "type": ["string", "null"] },
                "count": { "type": ["integer", "null"] },
                "timeline": { "type": ["array", "null"], "items": { "type": "string" } }
              }
            }
          }
        }
        """;

    public static AgentDecision Parse(string reply)
    {
        if (reply.Length > MaxReplyChars)
        {
            throw new InvalidModelOutputException("The reply is longer than a decision can be.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(reply);
        }
        catch (JsonException)
        {
            throw new InvalidModelOutputException("The reply is not JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidModelOutputException("The reply is not a JSON object.");
            }

            return Text(root, "action") switch
            {
                "call" => Call(root),
                "answer" => Answer(root),
                _ => throw new InvalidModelOutputException("The reply's action is neither call nor answer."),
            };
        }
    }

    private static CallTool Call(JsonElement root)
    {
        var tool = Text(root, "tool");
        if (string.IsNullOrWhiteSpace(tool) || tool.Length > 64)
        {
            throw new InvalidModelOutputException("A call names no tool.");
        }

        var arguments = new Dictionary<string, object?>();
        if (root.TryGetProperty("arguments", out var given) && given.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in TextArguments)
            {
                if (Text(given, name) is { Length: > 0 } text)
                {
                    arguments[name] = text.Length <= MaxArgumentChars ? text : text[..MaxArgumentChars];
                }
            }

            foreach (var name in NumberArguments)
            {
                if (given.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number
                    && number.TryGetInt32(out var value))
                {
                    arguments[name] = value;
                }
            }
        }

        return new CallTool(tool, arguments);
    }

    private static GiveAnswer Answer(JsonElement root)
    {
        if (!root.TryGetProperty("answer", out var answer) || answer.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidModelOutputException("An answer has no answer object.");
        }

        var outcome = Text(answer, "outcome");
        if (outcome is null || !AgentAnswer.Outcomes.Contains(outcome))
        {
            throw new InvalidModelOutputException("An answer's outcome is not one of the three allowed.");
        }

        return new GiveAnswer(new AgentAnswer(
            outcome,
            Cut(Text(answer, "text") ?? string.Empty, MaxTextChars),
            Texts(answer, "incidentIds") ?? [],
            Texts(answer, "serviceIds") ?? [],
            Field(answer, "status"),
            Field(answer, "severity"),
            Field(answer, "health"),
            answer.TryGetProperty("count", out var count) && count.ValueKind == JsonValueKind.Number
                && count.TryGetInt32(out var n)
                ? n
                : null,
            Texts(answer, "timeline")));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Field(JsonElement element, string name) =>
        Text(element, name) is { } text ? Cut(text, MaxFieldChars) : null;

    private static List<string>? Texts(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Take(MaxListItems)
                .Select(item => Cut(item.GetString()!, MaxFieldChars))
                .ToList()
            : null;

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..length];
}
