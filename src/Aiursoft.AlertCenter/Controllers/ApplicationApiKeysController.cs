using System.Security.Cryptography;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.Models;
using Aiursoft.AlertCenter.Services;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.AlertCenter.Controllers;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ApplicationApiKeysController(
    TemplateDbContext db,
    IApplicationAccessService access,
    IStringLocalizer<ApplicationApiKeysController> localizer) : Controller
{
    public async Task<IActionResult> Index(Guid applicationId, CancellationToken cancellationToken)
    {
        if (!await CanManage(applicationId, cancellationToken)) return Forbid();
        var application = await db.SourceApplications.AsNoTracking().NotCacheable()
            .SingleAsync(item => item.Id == applicationId, cancellationToken);
        Guid? newKeyId = TempData[$"NewApiKeyId:{applicationId}"] is string idStr && Guid.TryParse(idStr, out var parsed)
            ? parsed
            : null;
        return this.StackView(new ApplicationApiKeysViewModel
        {
            Application = application,
            Keys = await db.ApplicationApiKeys.AsNoTracking().NotCacheable()
                .Where(key => key.ApplicationId == applicationId)
                .OrderByDescending(key => key.CreatedAtUtc)
                .ToListAsync(cancellationToken),
            NewKey = TempData[$"NewApiKey:{applicationId}"] as string,
            NewKeyId = newKeyId
        });
    }

    [HttpGet]
    public async Task<IActionResult> Usage(Guid applicationId, Guid id, CancellationToken cancellationToken)
    {
        if (!await CanManage(applicationId, cancellationToken)) return Forbid();
        var application = await db.SourceApplications.AsNoTracking().NotCacheable()
            .SingleOrDefaultAsync(item => item.Id == applicationId, cancellationToken);
        if (application == null) return NotFound();
        var key = await db.ApplicationApiKeys.AsNoTracking().NotCacheable()
            .SingleOrDefaultAsync(item => item.Id == id && item.ApplicationId == applicationId, cancellationToken);
        if (key == null) return NotFound();

        return this.StackView(new ApplicationApiKeyUsageViewModel
        {
            Application = application,
            Key = key,
            BaseUrl = $"{Request.Scheme}://{Request.Host}{Request.PathBase}"
        });
    }

    [HttpGet]
    public async Task<IActionResult> Create(Guid applicationId, CancellationToken cancellationToken)
    {
        if (!await CanManage(applicationId, cancellationToken)) return Forbid();
        var application = await db.SourceApplications.AsNoTracking().NotCacheable()
            .SingleOrDefaultAsync(item => item.Id == applicationId, cancellationToken);
        return this.StackView(new ApplicationApiKeyEditViewModel
        {
            PageTitle = "Create API Key",
            ApplicationId = applicationId,
            ApplicationName = application?.Name ?? string.Empty
        }, "Edit");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(ApplicationApiKeyEditViewModel model, CancellationToken cancellationToken)
    {
        if (!await CanManage(model.ApplicationId, cancellationToken)) return Forbid();
        if (model.Id.HasValue) return BadRequest();
        if (!await CanGrant(model, null, cancellationToken)) return Forbid();
        if (!ModelState.IsValid)
        {
            model.PageTitle = "Create API Key";
            model.ApplicationName = await db.SourceApplications.AsNoTracking()
                .Where(item => item.Id == model.ApplicationId)
                .Select(item => item.Name)
                .SingleOrDefaultAsync(cancellationToken) ?? string.Empty;
            return this.StackView(model, "Edit");
        }

        var now = DateTime.UtcNow;
        var key = new ApplicationApiKey
        {
            ApplicationId = model.ApplicationId,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddDays(model.ExpirationDays)
        };
        Apply(model, key);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        key.SecretHash = new PasswordHasher<ApplicationApiKey>().HashPassword(key, secret);
        db.ApplicationApiKeys.Add(key);
        await db.SaveChangesAsync(cancellationToken);
        TempData[$"NewApiKey:{model.ApplicationId}"] = $"{model.ApplicationId}.{key.Id}.{secret}";
        TempData[$"NewApiKeyId:{model.ApplicationId}"] = key.Id.ToString();
        return RedirectToAction(nameof(Index), new { applicationId = model.ApplicationId });
    }

    [HttpGet]
    public async Task<IActionResult> Edit(Guid applicationId, Guid id, CancellationToken cancellationToken)
    {
        if (!await CanManage(applicationId, cancellationToken)) return Forbid();
        var key = await db.ApplicationApiKeys.AsNoTracking().NotCacheable()
            .Include(item => item.Application)
            .SingleOrDefaultAsync(item => item.Id == id && item.ApplicationId == applicationId, cancellationToken);
        if (key == null) return NotFound();
        return this.StackView(new ApplicationApiKeyEditViewModel
        {
            PageTitle = "Edit API Key",
            ApplicationId = applicationId,
            ApplicationName = key.Application.Name,
            Id = key.Id,
            Name = key.Name,
            IsEnabled = key.IsEnabled,
            CreatedAtUtc = key.CreatedAtUtc,
            LastUsedAtUtc = key.LastUsedAtUtc,
            TotalCalls = key.TotalCalls,
            ExpiresAtUtc = key.ExpiresAtUtc ?? DateTime.UtcNow.AddDays(ApplicationApiKeyEditViewModel.MaxExpirationDays),
            CanQueryIncidents = key.CanQueryIncidents,
            CanCreateIncidents = key.CanCreateIncidents,
            CanCommentIncidents = key.CanCommentIncidents,
            CanReopenIncidents = key.CanReopenIncidents,
            CanPatchIncidentMetadata = key.CanPatchIncidentMetadata,
            CanMitigateIncidents = key.CanMitigateIncidents,
            CanResolveIncidents = key.CanResolveIncidents,
            CanChangeIncidentSeverity = key.CanChangeIncidentSeverity
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(ApplicationApiKeyEditViewModel model, CancellationToken cancellationToken)
    {
        if (!await CanManage(model.ApplicationId, cancellationToken)) return Forbid();
        var key = await db.ApplicationApiKeys.NotCacheable()
            .Include(item => item.Application)
            .SingleOrDefaultAsync(item => item.Id == model.Id && item.ApplicationId == model.ApplicationId, cancellationToken);
        if (key == null) return NotFound();
        if (!await CanGrant(model, key, cancellationToken)) return Forbid();

        DateTime? utcExpiresAt = null;
        if (model.ExpiresAtUtc.HasValue)
        {
            utcExpiresAt = model.ExpiresAtUtc.Value.Kind switch
            {
                DateTimeKind.Utc => model.ExpiresAtUtc.Value,
                DateTimeKind.Local => model.ExpiresAtUtc.Value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(model.ExpiresAtUtc.Value, DateTimeKind.Utc)
            };

            if (utcExpiresAt.Value > DateTime.UtcNow.AddDays(ApplicationApiKeyEditViewModel.MaxExpirationDays).AddMinutes(5))
            {
                ModelState.AddModelError(nameof(model.ExpiresAtUtc),
                    localizer["Expiration cannot be more than 100 years from now."]);
            }
        }

        if (!ModelState.IsValid)
        {
            model.PageTitle = "Edit API Key";
            model.ApplicationName = key.Application.Name;
            model.CreatedAtUtc = key.CreatedAtUtc;
            model.LastUsedAtUtc = key.LastUsedAtUtc;
            model.TotalCalls = key.TotalCalls;
            return this.StackView(model);
        }

        Apply(model, key);
        if (utcExpiresAt.HasValue)
        {
            key.ExpiresAtUtc = utcExpiresAt.Value;
        }
        await db.SaveChangesAsync(cancellationToken);
        TempData["SuccessMessage"] = "API key updated.";
        return RedirectToAction(nameof(Index), new { applicationId = model.ApplicationId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid applicationId, Guid id, string? confirmationName, CancellationToken cancellationToken)
    {
        if (!await CanManage(applicationId, cancellationToken)) return Forbid();
        var key = await db.ApplicationApiKeys.NotCacheable()
            .SingleOrDefaultAsync(item => item.Id == id && item.ApplicationId == applicationId, cancellationToken);
        if (key == null) return NotFound();
        if (!string.Equals(key.Name, confirmationName, StringComparison.Ordinal))
            return BadRequest(localizer["Enter the exact key name to confirm deletion."].Value);
        db.ApplicationApiKeys.Remove(key);
        await db.SaveChangesAsync(cancellationToken);
        TempData["SuccessMessage"] = "API key revoked.";
        return RedirectToAction(nameof(Index), new { applicationId });
    }

    private Task<bool> CanManage(Guid applicationId, CancellationToken cancellationToken) =>
        access.CanAccessAsync(User, applicationId, ApplicationPermission.ManageApiKeys, cancellationToken);

    private async Task<bool> CanGrant(ApplicationApiKeyEditViewModel model, ApplicationApiKey? existing, CancellationToken cancellationToken) =>
        (!model.CanQueryIncidents || existing?.CanQueryIncidents == true || await access.CanAccessAsync(User, model.ApplicationId, ApplicationPermission.ViewIncidents, cancellationToken)) &&
        (!model.CanCreateIncidents || existing?.CanCreateIncidents == true || await access.CanAccessAsync(User, model.ApplicationId, ApplicationPermission.CreateIncidents, cancellationToken)) &&
        (!model.CanChangeIncidentSeverity || existing?.CanChangeIncidentSeverity == true || await access.CanAccessAsync(User, model.ApplicationId, ApplicationPermission.UpdateIncidents, cancellationToken)) &&
        (!model.CanCommentIncidents || existing?.CanCommentIncidents == true || await access.CanAccessAsync(User, model.ApplicationId, ApplicationPermission.UpdateIncidents, cancellationToken)) &&
        (!model.CanPatchIncidentMetadata || existing?.CanPatchIncidentMetadata == true || await access.CanAccessAsync(User, model.ApplicationId, ApplicationPermission.UpdateIncidents, cancellationToken)) &&
        (!model.CanReopenIncidents || existing?.CanReopenIncidents == true || await access.CanAccessAsync(User, model.ApplicationId, ApplicationPermission.UpdateIncidents, cancellationToken)) &&
        (!model.CanMitigateIncidents || existing?.CanMitigateIncidents == true || await access.CanAccessAsync(User, model.ApplicationId, ApplicationPermission.UpdateIncidents, cancellationToken)) &&
        (!model.CanResolveIncidents || existing?.CanResolveIncidents == true || await access.CanAccessAsync(User, model.ApplicationId, ApplicationPermission.UpdateIncidents, cancellationToken));

    private static void Apply(ApplicationApiKeyEditViewModel model, ApplicationApiKey key)
    {
        key.Name = model.Name.Trim();
        key.IsEnabled = model.IsEnabled;
        key.CanQueryIncidents = model.CanQueryIncidents;
        key.CanCreateIncidents = model.CanCreateIncidents;
        key.CanMitigateIncidents = model.CanMitigateIncidents;
        key.CanReopenIncidents = model.CanReopenIncidents;
        key.CanPatchIncidentMetadata = model.CanPatchIncidentMetadata;
        key.CanCommentIncidents = model.CanCommentIncidents;
        key.CanResolveIncidents = model.CanResolveIncidents;
        key.CanChangeIncidentSeverity = model.CanChangeIncidentSeverity;
    }
}
