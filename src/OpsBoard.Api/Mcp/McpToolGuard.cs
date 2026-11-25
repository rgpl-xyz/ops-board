using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentValidation;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpsBoard.Api.Errors;
using OpsBoard.Application.Errors;
using OpsBoard.Application.Identity;
using ApplicationException = OpsBoard.Application.Errors.ApplicationException;

namespace OpsBoard.Api.Mcp;

/// Wraps every tool call: it confirms who is calling, gives the call a time
/// limit, turns a failure into an error the client can act on, and writes one
/// log line saying which client called which tool and how it ended.
internal static class McpToolGuard
{
    public const string LogCategory = "OpsBoard.Mcp";

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Wrap(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            var services = context.Services
                ?? throw new InvalidOperationException("A tool call arrived without request services.");
            var settings = services.GetRequiredService<McpSettings>();
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory);
            var tool = LoggableName(context.Params?.Name);
            var client = context.User?.Identity?.Name ?? "(none)";
            // The same id the web API puts in a problem response, so one search finds both.
            var traceId = Activity.Current?.Id ?? string.Empty;
            var started = Stopwatch.GetTimestamp();
            // Only a call that returns a result is `ok`; every other way out names itself.
            var outcome = "failed";
            var telemetry = services.GetRequiredService<McpTelemetry>();
            // Started after the trace id above is read, so that id stays the request's own.
            using var span = telemetry.StartTool(tool, client);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(settings.ToolTimeout);
            try
            {
                await RequireCallerAsync(context.User, services, limit.Token);
                var result = await next(context, limit.Token);
                outcome = result.IsError is true ? "error" : "ok";
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                outcome = "cancelled";
                throw;
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested)
            {
                outcome = "timeout";
                return Error(outcome, "The tool did not finish in time. Try a narrower request.", null, traceId);
            }
            catch (McpProtocolException)
            {
                // Not a tool's failure: an unknown tool, for one. The SDK answers it.
                outcome = "protocol_error";
                throw;
            }
            catch (Exception exception) when (exception is ApplicationException or ValidationException)
            {
                var (_, code, _, detail, errors) = ExceptionMapping.Map(exception);
                outcome = code;
                return Error(code, detail, errors, traceId);
            }
            catch (Exception exception) when (exception is ArgumentException or JsonException)
            {
                // The SDK could not fit the arguments to the tool: one is missing or of
                // the wrong type. That is the caller's to correct, not a server fault.
                outcome = "validation_failed";
                return Error(
                    outcome,
                    "An argument is missing or is not of the type the tool declares.",
                    null,
                    traceId);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                outcome = "internal_error";
                logger.LogError(exception, "MCP tool {Tool} failed for client {Client}, trace {TraceId}", tool, client, traceId);
                return Error(outcome, "The tool could not be completed.", null, traceId);
            }
            finally
            {
                logger.LogInformation(
                    "MCP tool {Tool} for client {Client} answered {Outcome} in {ElapsedMs} ms, trace {TraceId}",
                    tool,
                    client,
                    outcome,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    traceId);
                telemetry.RecordTool(span, tool, client, outcome, Stopwatch.GetElapsedTime(started));
            }
        };

    /// The application services decide what the caller may read from the current
    /// user. This holds the two together: the user they will see must be the one
    /// the client's token names, or the call stops before any tool runs.
    private static async Task RequireCallerAsync(
        ClaimsPrincipal? principal,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (principal?.Identity is not { IsAuthenticated: true, AuthenticationType: McpAccess.Scheme }
            || !Guid.TryParse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var expected))
        {
            throw new IdentityUnavailableException();
        }

        var current = await services.GetRequiredService<ICurrentUser>().GetAsync(cancellationToken);
        if (current.UserId != expected)
        {
            throw new IdentityUnavailableException();
        }
    }

    private static CallToolResult Error(
        string code,
        string message,
        IDictionary<string, string[]>? errors,
        string traceId)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (errors is not null)
        {
            error["errors"] = JsonSerializer.SerializeToNode(errors);
        }

        error["traceId"] = traceId;
        return new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = new JsonObject { ["error"] = error }.ToJsonString() }],
        };
    }

    /// The name comes from the client, so only a name shaped like a tool's is logged.
    private static string LoggableName(string? name) =>
        name is { Length: > 0 and <= 64 } && name.All(c => c is (>= 'a' and <= 'z') or '_')
            ? name
            : "(unrecognized)";
}
