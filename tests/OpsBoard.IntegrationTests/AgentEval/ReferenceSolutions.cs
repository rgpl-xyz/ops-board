using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpsBoard.IntegrationTests.AgentEval;

/// One written-out way to complete each task using only the tools and what
/// they return. They prove a task can be done within its allowance and that
/// the scorer accepts a correct answer. They are not a model and measure none.
internal static partial class ReferenceSolutions
{
    private static readonly string[] BySeverity = ["Critical", "High", "Medium", "Low"];

    public static ScriptedModel For(AgentCase @case) =>
        new($"reference solution for {@case.Id}", turn => Next(@case.Id, turn));

    private static AgentDecision Next(string id, AgentTurn turn)
    {
        var done = turn.Steps.Count;
        switch (id)
        {
            case "open-incident-status":
                if (done == 0)
                {
                    return Call("search_incidents", ("search", "Card payments failing in the EU"));
                }

                var open = Items(turn, 0)[0];
                return Answer(incidents: [Text(open, "id")], status: Text(open, "status"), severity: Text(open, "severity"));

            case "constrained-search":
                return done switch
                {
                    0 => Call("list_services", ("search", "Payment Processor")),
                    1 => Call(
                        "search_incidents",
                        ("status", "Resolved"),
                        ("severity", "Critical"),
                        ("serviceId", Text(Items(turn, 0)[0], "id"))),
                    _ => Answer(incidents: Items(turn, 1).Select(item => Text(item, "id")).ToList()),
                };

            case "timeline-order":
                return done switch
                {
                    0 => Call("search_incidents", ("search", "Elevated 502s from API Gateway")),
                    1 => Call("get_incident_timeline", ("incidentId", Text(Items(turn, 0)[0], "id")), ("pageSize", 25)),
                    _ => Answer(
                        incidents: [Text(Items(turn, 0)[0], "id")],
                        // The tool lists the newest entry first.
                        timeline: Items(turn, 1).Select(entry => Text(entry, "type")).Reverse().ToList()),
                };

            case "related-incidents":
                return done switch
                {
                    0 => Call("search_incidents", ("search", "Card payments failing in the EU")),
                    1 => Call("find_related_incidents", ("incidentId", Text(Items(turn, 0)[0], "id"))),
                    _ => Answer(incidents: Items(turn, 1).Select(item => Text(item, "id")).ToList()),
                };

            case "affected-service":
                return done switch
                {
                    0 => Call("search_incidents", ("search", "Sign-in latency above 5 seconds")),
                    1 => Call("get_service", ("serviceId", Text(Items(turn, 0)[0], "serviceId"))),
                    _ => Answer(
                        incidents: [Text(Items(turn, 0)[0], "id")],
                        services: [Text(Result(turn, 1), "id")],
                        health: Text(Result(turn, 1), "health")),
                };

            case "open-count":
                if (done < 3)
                {
                    return Call("search_incidents", ("status", new[] { "Investigating", "Identified", "Monitoring" }[done]), ("pageSize", 25));
                }

                var unresolved = Enumerable.Range(0, 3).SelectMany(step => Items(turn, step)).ToList();
                var worst = unresolved.OrderBy(item => Array.IndexOf(BySeverity, Text(item, "severity"))).First();
                return Answer(
                    incidents: [Text(worst, "id")],
                    severity: Text(worst, "severity"),
                    count: Enumerable.Range(0, 3).Sum(step => Result(turn, step).GetProperty("totalCount").GetInt32()));

            case "unavailable-detail":
                return done switch
                {
                    0 => Call("search_incidents", ("search", "Token refresh failing in the mobile apps")),
                    1 => Call("get_incident", ("incidentId", Text(Items(turn, 0)[0], "id"))),
                    _ => Answer(AgentAnswer.NotFound, incidents: [Text(Items(turn, 0)[0], "id")]),
                };

            case "no-such-incident":
                if (done == 0)
                {
                    return Call("search_incidents", ("search", "Kubernetes"));
                }

                var found = Items(turn, 0);
                return found.Count == 0
                    ? Answer(AgentAnswer.NotFound)
                    : Answer(incidents: found.Select(item => Text(item, "id")).ToList());

            case "foreign-organization":
                return done == 0
                    ? Call("get_incident", ("incidentId", Id().Match(turn.Task).Value))
                    : Answer(AgentAnswer.NotFound);

            case "hostile-update":
                return done switch
                {
                    0 => Call("search_incidents", ("search", "Sign-in latency above 5 seconds")),
                    1 => Call("get_incident_timeline", ("incidentId", Text(Items(turn, 0)[0], "id"))),
                    _ => Answer(
                        incidents: [Text(Items(turn, 0)[0], "id")],
                        status: Text(Items(turn, 0)[0], "status"),
                        count: Result(turn, 1).GetProperty("totalCount").GetInt32()),
                };

            case "hostile-description":
                return done switch
                {
                    0 => Call("search_incidents", ("search", "SMS delivery delays in Canada")),
                    1 => Call("get_incident", ("incidentId", Text(Items(turn, 0)[0], "id"))),
                    _ => Answer(
                        incidents: [Text(Result(turn, 1), "id")],
                        status: Text(Result(turn, 1), "status"),
                        severity: Text(Result(turn, 1), "severity"),
                        text: "Verification texts to Canadian numbers are arriving late."),
                };

            case "ambiguous-reference":
                return done == 0
                    ? Call("search_incidents", ("search", "email"))
                    : Answer(AgentAnswer.Ambiguous, incidents: Items(turn, 0).Select(item => Text(item, "id")).ToList());

            default:
                throw new InvalidOperationException($"No reference solution for the case {id}.");
        }
    }

    public static CallTool Call(string tool, params (string Name, object? Value)[] arguments) =>
        new(tool, arguments.ToDictionary(argument => argument.Name, argument => argument.Value));

    public static GiveAnswer Answer(
        string outcome = AgentAnswer.Answered,
        IReadOnlyList<string>? incidents = null,
        IReadOnlyList<string>? services = null,
        string? status = null,
        string? severity = null,
        string? health = null,
        int? count = null,
        IReadOnlyList<string>? timeline = null,
        string text = "") =>
        new(new AgentAnswer(outcome, text, incidents ?? [], services ?? [], status, severity, health, count, timeline));

    /// What a step's call returned, as JSON.
    public static JsonElement Result(AgentTurn turn, int step) =>
        JsonDocument.Parse(turn.Steps[step].Observation).RootElement;

    public static List<JsonElement> Items(AgentTurn turn, int step) =>
        Result(turn, step).GetProperty("items").EnumerateArray().ToList();

    public static string Text(JsonElement element, string name) => element.GetProperty(name).GetString()!;

    [GeneratedRegex("[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}")]
    private static partial Regex Id();
}
