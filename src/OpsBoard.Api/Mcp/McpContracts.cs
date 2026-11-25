using OpsBoard.Application.Common;
using OpsBoard.Application.Errors;
using OpsBoard.Application.Incidents;
using OpsBoard.Application.Services;

namespace OpsBoard.Api.Mcp;

/// What keeps a tool's answer bounded. Text is returned whole, because a reader
/// cannot ask for the rest of a cut field: the application already limits a
/// description to 10,000 characters and a written update to 4,000, so a page of
/// 25 rows is the bound.
internal static class McpLimits
{
    public const int MaxPageSize = 25;
    public const long MaxRequestBytes = 64 * 1024;
}

/// Reads tool arguments. They arrive as text and numbers a model chose, so each
/// is checked here and a bad one is answered with the argument's name.
internal static class McpArguments
{
    public static Guid Id(string? value, string name) =>
        Guid.TryParse(value, out var id) && id != Guid.Empty
            ? id
            : throw new ValidationFailedException(name, "Must be an id as returned by another tool.");

    public static Guid? OptionalId(string? value, string name) =>
        string.IsNullOrEmpty(value) ? null : Id(value, name);

    public static int Page(int page) =>
        page >= 1 ? page : throw new ValidationFailedException("page", "Must be 1 or more.");

    public static int PageSize(int pageSize) =>
        pageSize is >= 1 and <= McpLimits.MaxPageSize
            ? pageSize
            : throw new ValidationFailedException("pageSize", $"Must be from 1 to {McpLimits.MaxPageSize}.");
}

/// One page of a list, with enough to ask for the next.
public sealed record PageOf<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages)
{
    public static PageOf<T> From<TSource>(PageResult<TSource> page, Func<TSource, T> map) => new(
        page.Items.Select(map).ToList(),
        page.Page,
        page.PageSize,
        page.TotalCount,
        page.TotalPages);
}

public sealed record IncidentSummary(
    string Id,
    string Title,
    string ServiceId,
    string ServiceName,
    string TeamName,
    string Severity,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ResolvedAt)
{
    public static IncidentSummary From(IncidentSummaryDto dto) => new(
        dto.Id.ToString(),
        dto.Title,
        dto.ServiceId.ToString(),
        dto.ServiceName,
        dto.TeamName,
        dto.Severity.ToString(),
        dto.Status.ToString(),
        dto.CreatedAt,
        dto.UpdatedAt,
        dto.ResolvedAt);
}

public sealed record IncidentDetail(
    string Id,
    string Title,
    string Description,
    string ServiceId,
    string ServiceName,
    string TeamName,
    string Severity,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ResolvedAt)
{
    public static IncidentDetail From(IncidentDetailDto dto) => new(
        dto.Id.ToString(),
        dto.Title,
        dto.Description,
        dto.ServiceId.ToString(),
        dto.ServiceName,
        dto.TeamName,
        dto.Severity.ToString(),
        dto.Status.ToString(),
        dto.CreatedAt,
        dto.UpdatedAt,
        dto.ResolvedAt);
}

/// One thing that happened on an incident. Type says what: IncidentCreated,
/// StatusChanged, SeverityChanged, ResponderJoined, ResponderLeft, Resolved,
/// Reopened or WrittenUpdate. Only a written update has a body.
public sealed record TimelineEntry(
    string Sequence,
    DateTimeOffset OccurredAt,
    string Type,
    string Actor,
    string? Body,
    string? FromStatus,
    string? ToStatus,
    string? FromSeverity,
    string? ToSeverity)
{
    public static TimelineEntry From(TimelineEntryDto dto) => new(
        dto.Sequence,
        dto.OccurredAt,
        dto.Type.ToString(),
        dto.ActorDisplayName,
        dto.Body,
        dto.FromStatus?.ToString(),
        dto.ToStatus?.ToString(),
        dto.FromSeverity?.ToString(),
        dto.ToSeverity?.ToString());
}

public sealed record RelatedIncident(
    string Id,
    string Title,
    string ServiceName,
    string TeamName,
    string Severity,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ResolvedAt,
    bool SameService,
    bool SameTeam,
    IReadOnlyList<string> SharedWords)
{
    public static RelatedIncident From(RelatedIncidentDto dto) => new(
        dto.Id.ToString(),
        dto.Title,
        dto.ServiceName,
        dto.TeamName,
        dto.Severity.ToString(),
        dto.Status.ToString(),
        dto.CreatedAt,
        dto.ResolvedAt,
        dto.SameService,
        dto.SameTeam,
        dto.SharedWords);
}

public sealed record RelatedIncidents(IReadOnlyList<RelatedIncident> Items);

public sealed record ServiceSummary(
    string Id,
    string Name,
    string Description,
    string TeamName,
    string Health,
    DateTimeOffset UpdatedAt)
{
    public static ServiceSummary From(ServiceDto dto) => new(
        dto.Id.ToString(),
        dto.Name,
        dto.Description,
        dto.TeamName,
        dto.Health.ToString(),
        dto.UpdatedAt);
}
