using System.Net.Http.Headers;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.AiurProtocol.Server;
using Aiursoft.AiurProtocol.Server.Attributes;
using Aiursoft.AlertCenter.Filters;
using Aiursoft.AlertCenter.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AlertCenter.Controllers;

[IncidentReportExceptionHandler]
// Run before MVC's unsupported-content-type filter to keep input errors in AiurProtocol.
[ApiModelStateChecker(Order = -3001)]
[AllowAnonymous]
[Route("api/v1/incidents")]
public class IncidentReportsController(TemplateDbContext db, IIncidentDispatcher dispatcher) : ControllerBase
{
    [HttpPost]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> Create([FromBody] CreateIncidentRequest request, CancellationToken cancellationToken)
    {
        var key = await AuthenticateKeyAsync(cancellationToken);
        if (key == null)
            return this.Protocol(Code.WrongKey, "The application API key is invalid or disabled.");
        if (!key.CanCreateIncidents)
            return this.Protocol(Code.Unauthorized, "The API key does not permit this operation.");
        var applicationId = key.ApplicationId;

        var existing = await FindExisting(applicationId, request.ReportId, cancellationToken);
        if (existing != null) return this.Protocol(Receipt(existing, true));

        // MySQL stores microseconds. Keep initial and duplicate receipts identical across providers.
        var receivedAtUtc = DateTime.UtcNow;
        receivedAtUtc = receivedAtUtc.AddTicks(-(receivedAtUtc.Ticks % 10));
        var incident = new Incident
        {
            ApplicationId = applicationId, ReportId = request.ReportId, Title = request.Title,
            ReceivedAtUtc = receivedAtUtc,
            Content = request.Content, Level = request.Level,
            OccurredAtUtc = request.OccurredAtUtc.UtcDateTime, ContextJson = request.Context?.ToString(Formatting.None),
            MetadataJson = request.Metadata?.ToString(Formatting.None),
            InvestigateUrl = string.IsNullOrWhiteSpace(request.InvestigateUrl) ? null : request.InvestigateUrl.Trim(),
            ReferenceUrl = string.IsNullOrWhiteSpace(request.ReferenceUrl) ? null : request.ReferenceUrl.Trim()
        };

        db.Incidents.Add(incident);
        db.IncidentTimelineEntries.Add(new IncidentTimelineEntry
        {
            Incident = incident, Type = IncidentTimelineEntry.Created,
            NewStatus = Incident.New, NewLevel = incident.Level, CreatedAtUtc = receivedAtUtc
        });
        await dispatcher.DispatchAsync(incident, cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            existing = await FindExisting(applicationId, request.ReportId, cancellationToken);
            if (existing != null) return this.Protocol(Receipt(existing, true));
            throw;
        }
        return this.Protocol(Receipt(incident, false));
    }

    [HttpGet]
    public async Task<IActionResult> Query([FromQuery] QueryIncidentsRequest request, CancellationToken cancellationToken)
    {
        var key = await AuthenticateKeyAsync(cancellationToken);
        if (key == null)
            return this.Protocol(Code.WrongKey, "The application API key is invalid or disabled.");
        if (!key.CanQueryIncidents)
            return this.Protocol(Code.Unauthorized, "The API key does not permit this operation.");
        var applicationId = key.ApplicationId;

        // Compare JSON strings in the database before counting and paginating. Parameters are
        // never SQL fragments. JSON paths use a quoted and escaped literal property name.
        var source = db.Incidents.AsQueryable();
        if (request.MetadataKey != null)
        {
            if (db.Database.IsSqlite())
                source = db.Incidents.FromSqlInterpolated($"SELECT i.* FROM Incidents AS i WHERE EXISTS (SELECT 1 FROM json_each(COALESCE(i.MetadataJson, '{{}}')) AS m WHERE m.key COLLATE BINARY = {request.MetadataKey} AND m.type = 'text' AND m.value COLLATE BINARY = {request.MetadataValue})");
            else if (db.Database.IsMySql())
            {
                var path = "$." + JsonConvert.SerializeObject(request.MetadataKey);
                source = db.Incidents.FromSqlInterpolated($"SELECT * FROM Incidents WHERE JSON_TYPE(JSON_EXTRACT(MetadataJson, {path})) = 'STRING' AND BINARY JSON_UNQUOTE(JSON_EXTRACT(MetadataJson, {path})) = BINARY {request.MetadataValue}");
            }
            else
                throw new NotSupportedException("Metadata queries require SQLite or MySQL.");
        }
        var query = source.AsNoTracking().Include(incident => incident.Application).Where(incident => incident.ApplicationId == applicationId);
        if (request.ActiveOnly)
            query = query.Where(incident => incident.Status != Incident.Resolved);
        if (request.RecoveredSinceUtc is { } recoveredSince)
        {
            var cutoff = recoveredSince.UtcDateTime;
            query = query.Where(incident => incident.Status != Incident.Mitigated && incident.Status != Incident.Resolved ||
                incident.MitigatedAtUtc >= cutoff || incident.ResolvedAtUtc >= cutoff);
        }
        var total = await query.CountAsync(cancellationToken);
        var incidents = await query.OrderByDescending(incident => incident.ReceivedAtUtc)
            .ThenBy(incident => incident.Id)
            .Skip((request.Page - 1) * request.PageSize).Take(request.PageSize)
            .ToListAsync(cancellationToken);
        return this.Protocol(new QueryIncidentsResponse
        {
            Code = Code.JobDone, Message = "Incidents retrieved.",
            Page = request.Page, PageSize = request.PageSize, TotalCount = total,
            Items = incidents.Select(Details).ToList()
        });
    }

    [HttpGet("{incidentId:guid}")]
    public async Task<IActionResult> Get(Guid incidentId, CancellationToken cancellationToken)
    {
        var key = await AuthenticateKeyAsync(cancellationToken);
        if (key == null)
            return this.Protocol(Code.WrongKey, "The application API key is invalid or disabled.");
        if (!key.CanQueryIncidents)
            return this.Protocol(Code.Unauthorized, "The API key does not permit this operation.");
        var incident = await db.Incidents.AsNoTracking().Include(item => item.Application).SingleOrDefaultAsync(
            item => item.ApplicationId == key.ApplicationId && item.Id == incidentId, cancellationToken);
        if (incident == null)
            return this.Protocol(Code.NotFound, "The incident was not found.");
        return this.Protocol(new GetIncidentResponse
        {
            Code = Code.JobDone, Message = "Incident retrieved.", Incident = Details(incident)
        });
    }

    private static IncidentDetails Details(Incident incident) => new()
    {
        IncidentId = incident.Id, ReportId = incident.ReportId, Version = incident.Version,
        Title = incident.Title, Content = incident.Content, Level = incident.Level, Status = incident.Status,
        InvestigateUrl = incident.InvestigateUrl,
        ReferenceUrl = incident.EffectiveReferenceUrl,
        OccurredAtUtc = new DateTimeOffset(DateTime.SpecifyKind(incident.OccurredAtUtc, DateTimeKind.Utc)),
        ReceivedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(incident.ReceivedAtUtc, DateTimeKind.Utc)),
        AcknowledgedAtUtc = incident.AcknowledgedAtUtc is { } acknowledgedAt
            ? new DateTimeOffset(DateTime.SpecifyKind(acknowledgedAt, DateTimeKind.Utc)) : null,
        MitigatedAtUtc = incident.MitigatedAtUtc is { } mitigatedAt
            ? new DateTimeOffset(DateTime.SpecifyKind(mitigatedAt, DateTimeKind.Utc)) : null,
        ResolvedAtUtc = incident.ResolvedAtUtc is { } resolvedAt
            ? new DateTimeOffset(DateTime.SpecifyKind(resolvedAt, DateTimeKind.Utc)) : null,
        OwnerId = incident.OwnerId, OwnerDisplayName = incident.OwnerDisplayName,
        Context = incident.ContextJson == null ? null : JObject.Parse(incident.ContextJson),
        Metadata = IncidentMetadata.Read(incident.MetadataJson)
    };

    [HttpPost("{incidentId:guid}/comments")]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> Comment(Guid incidentId, [FromBody] CreateIncidentCommentRequest request,
        CancellationToken cancellationToken)
    {
        var key = await AuthenticateKeyAsync(cancellationToken);
        if (key == null)
            return this.Protocol(Code.WrongKey, "The application API key is invalid or disabled.");
        if (!key.CanCommentIncidents)
            return this.Protocol(Code.Unauthorized, "The API key does not permit this operation.");
        if (!await db.Incidents.AnyAsync(item => item.Id == incidentId && item.ApplicationId == key.ApplicationId, cancellationToken))
            return this.Protocol(Code.NotFound, "The incident was not found.");
        var now = DateTime.UtcNow;
        var comment = new IncidentComment
        {
            IncidentId = incidentId, AuthorName = "Application", Markdown = request.Markdown,
            CreatedAtUtc = now.AddTicks(-(now.Ticks % 10))
        };
        db.IncidentComments.Add(comment);
        await db.SaveChangesAsync(cancellationToken);
        return this.Protocol(new CreateIncidentCommentResponse
        {
            Code = Code.JobDone, Message = "The comment was added by its application.",
            IncidentId = incidentId, CommentId = comment.Id,
            CreatedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(comment.CreatedAtUtc, DateTimeKind.Utc))
        });
    }

    [HttpPatch("{incidentId:guid}/metadata")]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> PatchMetadata(Guid incidentId, [FromBody] PatchIncidentMetadataRequest request,
        CancellationToken cancellationToken)
    {
        var key = await AuthenticateKeyAsync(cancellationToken);
        if (key == null)
            return this.Protocol(Code.WrongKey, "The application API key is invalid or disabled.");
        if (!key.CanPatchIncidentMetadata)
            return this.Protocol(Code.Unauthorized, "The API key does not permit this operation.");
        var incident = await db.Incidents.Include(item => item.Owner).SingleOrDefaultAsync(
            item => item.ApplicationId == key.ApplicationId && item.Id == incidentId, cancellationToken);
        if (incident == null) return this.Protocol(Code.NotFound, "The incident was not found.");
        if (incident.Version != request.Version)
            return this.Protocol(Code.Conflict, "The incident changed. Query it again before deciding whether to patch its metadata.");
        var metadata = IncidentMetadata.Read(incident.MetadataJson);
        var value = request.Value?.DeepClone() ?? JValue.CreateNull();
        var unchanged = metadata.TryGetValue(request.Property, StringComparison.Ordinal, out var previous) && JToken.DeepEquals(previous, value);
        metadata[request.Property] = value;
        if (IncidentMetadata.Validate(metadata) is { } error)
            return this.Protocol(new AiurCollection<string>([error]) { Code = Code.InvalidInput, Message = error });
        if (!unchanged)
        {
            incident.MetadataJson = metadata.ToString(Formatting.None);
            incident.Version = Guid.NewGuid();
            var ownerName = incident.Owner?.DisplayName ?? incident.OwnerDisplayName;
            db.IncidentTimelineEntries.Add(new IncidentTimelineEntry
            {
                Incident = incident, Type = IncidentTimelineEntry.Updated,
                ActorName = "Application", ActorIdSnapshot = $"application:{key.ApplicationId}",
                Note = $"Metadata property '{request.Property}' updated.",
                PreviousStatus = incident.Status, NewStatus = incident.Status,
                PreviousLevel = incident.Level, NewLevel = incident.Level,
                PreviousOwnerId = incident.OwnerId, NewOwnerId = incident.OwnerId,
                PreviousOwnerName = ownerName, NewOwnerName = ownerName
            });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                return this.Protocol(Code.Conflict, "The incident changed. Query it again before deciding whether to patch its metadata.");
            }
        }
        return this.Protocol(new PatchIncidentMetadataResponse
        {
            Code = unchanged ? Code.NoActionTaken : Code.JobDone,
            Message = unchanged ? "The metadata property already has this value." : "The incident metadata was patched by its application.",
            IncidentId = incident.Id, Version = incident.Version, Metadata = metadata
        });
    }

    [HttpPost("{incidentId:guid}/reopen")]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> Reopen(Guid incidentId, [FromBody] ReopenIncidentRequest request,
        CancellationToken cancellationToken)
    {
        var key = await AuthenticateKeyAsync(cancellationToken);
        if (key == null)
            return this.Protocol(Code.WrongKey, "The application API key is invalid or disabled.");
        if (!key.CanReopenIncidents)
            return this.Protocol(Code.Unauthorized, "The API key does not permit this operation.");
        var result = await IncidentWorkflowService.ReopenForApplicationAsync(
            db, key.ApplicationId, incidentId, request.Version, request.Reason, cancellationToken);
        if (result.StatusCode == 404) return this.Protocol(Code.NotFound, "The incident was not found.");
        if (result.StatusCode == 409)
            return this.Protocol(Code.Conflict, "The incident changed. Query it again before deciding whether to reopen it.");
        var incident = result.Incident!;
        return this.Protocol(new ReopenIncidentResponse
        {
            Code = result.StatusCode == 202 ? Code.NoActionTaken : Code.JobDone,
            Message = result.StatusCode == 202 ? "The incident is already open." : "The incident was reopened by its application.",
            IncidentId = incident.Id, Version = incident.Version
        });
    }

    [HttpPost("{incidentId:guid}/mitigate")]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> Mitigate(Guid incidentId, [FromBody] MitigateIncidentRequest request,
        CancellationToken cancellationToken)
    {
        var key = await AuthenticateKeyAsync(cancellationToken);
        if (key == null)
            return this.Protocol(Code.WrongKey, "The application API key is invalid or disabled.");
        if (!key.CanMitigateIncidents)
            return this.Protocol(Code.Unauthorized, "The API key does not permit this operation.");
        var applicationId = key.ApplicationId;

        var result = await IncidentWorkflowService.MitigateForApplicationAsync(
            db, applicationId, incidentId, request.Version, request.Reason, cancellationToken);
        if (result.StatusCode == 404) return this.Protocol(Code.NotFound, "The incident was not found.");
        if (result.StatusCode == 409)
            return this.Protocol(Code.Conflict, "The incident changed or is resolved. Query it again before deciding whether to mitigate it.");
        var incident = result.Incident!;
        return this.Protocol(new MitigateIncidentResponse
        {
            Code = result.StatusCode == 202 ? Code.NoActionTaken : Code.JobDone,
            Message = result.StatusCode == 202 ? "The incident is already mitigated." : "The incident was mitigated by its application.",
            IncidentId = incident.Id, Version = incident.Version,
            MitigatedAtUtc = incident.MitigatedAtUtc.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(incident.MitigatedAtUtc.Value, DateTimeKind.Utc)) : null
        });
    }

    [HttpPost("{incidentId:guid}/resolve")]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> Resolve(Guid incidentId, [FromBody] ResolveIncidentRequest request,
        CancellationToken cancellationToken)
    {
        var key = await AuthenticateKeyAsync(cancellationToken);
        if (key == null)
            return this.Protocol(Code.WrongKey, "The application API key is invalid or disabled.");
        if (!key.CanResolveIncidents)
            return this.Protocol(Code.Unauthorized, "The API key does not permit this operation.");
        var applicationId = key.ApplicationId;

        var result = await IncidentWorkflowService.ResolveForApplicationAsync(
            db, applicationId, incidentId, request.Version, request.Reason, cancellationToken);
        if (result.StatusCode == 404) return this.Protocol(Code.NotFound, "The incident was not found.");
        if (result.StatusCode == 409)
            return this.Protocol(Code.Conflict, "The incident changed. Query it again before deciding whether to resolve it.");
        var incident = result.Incident!;
        return this.Protocol(new ResolveIncidentResponse
        {
            Code = result.StatusCode == 202 ? Code.NoActionTaken : Code.JobDone,
            Message = result.StatusCode == 202 ? "The incident is already resolved." : "The incident was resolved by its application.",
            IncidentId = incident.Id, Version = incident.Version,
            ResolvedAtUtc = incident.ResolvedAtUtc.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(incident.ResolvedAtUtc.Value, DateTimeKind.Utc)) : null
        });
    }

    [HttpPost("{incidentId:guid}/severity")]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> ChangeSeverity(Guid incidentId, [FromBody] ChangeIncidentSeverityRequest request,
        CancellationToken cancellationToken)
    {
        var key = await AuthenticateKeyAsync(cancellationToken);
        if (key == null)
            return this.Protocol(Code.WrongKey, "The application API key is invalid or disabled.");
        if (!key.CanChangeIncidentSeverity)
            return this.Protocol(Code.Unauthorized, "The API key does not permit this operation.");
        var applicationId = key.ApplicationId;

        var result = await IncidentWorkflowService.ChangeSeverityForApplicationAsync(
            db, applicationId, incidentId, request.Version, request.Reason, request.Level, cancellationToken);
        if (result.StatusCode == 404) return this.Protocol(Code.NotFound, "The incident was not found.");
        if (result.StatusCode == 409)
            return this.Protocol(Code.Conflict, "The incident changed. Query it again before deciding whether to change its severity. Resolved incidents cannot change severity.");
        var incident = result.Incident!;
        return this.Protocol(new ChangeIncidentSeverityResponse
        {
            Code = result.StatusCode == 202 ? Code.NoActionTaken : Code.JobDone,
            Message = result.StatusCode == 202 ? "The incident already has this severity." : "The incident severity was changed by its application.",
            IncidentId = incident.Id, Version = incident.Version,
            Level = incident.Level
        });
    }

    private async Task<ApplicationApiKey?> AuthenticateKeyAsync(CancellationToken cancellationToken)
    {
        if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = header.Parameter?.Split('.', 3);
        if (parts is not { Length: 3 } || !Guid.TryParse(parts[0], out var applicationId) ||
            !Guid.TryParse(parts[1], out var keyId)) return null;
        var now = DateTime.UtcNow;
        var key = await db.ApplicationApiKeys.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == keyId && item.ApplicationId == applicationId && item.IsEnabled && item.Application.IsEnabled &&
            (item.ExpiresAtUtc == null || item.ExpiresAtUtc > now),
            cancellationToken);
        if (key == null || new PasswordHasher<ApplicationApiKey>().VerifyHashedPassword(key, key.SecretHash, parts[2]) == PasswordVerificationResult.Failed)
            return null;
        // Count authenticated, valid requests, including permission denials and business failures.
        // Atomic SQL updates avoid lost increments and do not overwrite concurrent key edits.
        var updated = await db.ApplicationApiKeys.Where(item => item.Id == key.Id && item.IsEnabled && item.Application.IsEnabled &&
                (item.ExpiresAtUtc == null || item.ExpiresAtUtc > now))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.TotalCalls, item => item.TotalCalls + 1)
                .SetProperty(item => item.LastUsedAtUtc, item => item.LastUsedAtUtc == null || item.LastUsedAtUtc < now ? now : item.LastUsedAtUtc), cancellationToken);
        return updated == 1 ? key : null;
    }

    private Task<Incident?> FindExisting(Guid applicationId, Guid reportId, CancellationToken cancellationToken) =>
        db.Incidents.AsNoTracking().SingleOrDefaultAsync(
            m => m.ApplicationId == applicationId && m.ReportId == reportId, cancellationToken);

    private static CreateIncidentResponse Receipt(Incident incident, bool duplicate) => new()
    {
        Code = duplicate ? Code.NoActionTaken : Code.JobDone,
        Message = duplicate ? "This report has already been received." : "The report was received.",
        IncidentId = incident.Id,
        ReportId = incident.ReportId,
        ReceivedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(incident.ReceivedAtUtc, DateTimeKind.Utc)),
        Duplicate = duplicate
    };
}
