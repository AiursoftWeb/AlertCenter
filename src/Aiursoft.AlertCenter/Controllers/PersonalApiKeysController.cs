using System.Security.Claims;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.Models;
using Aiursoft.AlertCenter.Services;
using Aiursoft.AlertCenter.Services.Authentication;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.AlertCenter.Controllers;

[Authorize]
[LimitPerMin]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class PersonalApiKeysController(
    TemplateDbContext db,
    IStringLocalizer<PersonalApiKeysController> localizer) : Controller
{
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [RenderInNavBar(NavGroupName = "Settings", NavGroupOrder = 9998,
        CascadedLinksGroupName = "Personal", CascadedLinksIcon = "user-circle", CascadedLinksOrder = 1,
        LinkText = "API Keys", LinkOrder = 4)]
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken token)
    {
        var keys = await db.PersonalApiKeys
            .AsNoTracking()
            .NotCacheable()
            .Where(key => key.UserId == UserId)
            .OrderByDescending(key => key.CreatedAtUtc)
            .ToListAsync(token);

        return this.StackView(new PersonalApiKeysViewModel
        {
            Keys = keys
        });
    }

    [HttpGet]
    public async Task<IActionResult> Usage(Guid id, CancellationToken token)
    {
        var key = await FindKeyAsync(id, token);
        if (key == null) return NotFound();

        return this.StackView(new PersonalApiKeyUsageViewModel
        {
            Key = key,
            RawKey = TempData[$"NewPersonalApiKey:{id}"] as string,
            BaseUrl = $"{Request.Scheme}://{Request.Host}{Request.PathBase}"
        });
    }

    [HttpGet]
    public IActionResult Create() => this.StackView(new PersonalApiKeyCreateViewModel());

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(PersonalApiKeyCreateViewModel model, CancellationToken token)
    {
        if (!ModelState.IsValid)
        {
            return this.StackView(model);
        }

        var now = DateTime.UtcNow;
        var key = new PersonalApiKey
        {
            UserId = UserId,
            Name = model.Name.Trim(),
            CanHandleIncidents = model.CanHandleIncidents,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddDays(model.ExpirationDays)
        };
        var raw = PersonalApiKeyAuthenticationHandler.Issue(key.Id);
        key.SecretHash = PersonalApiKeyAuthenticationHandler.Hash(raw);
        db.PersonalApiKeys.Add(key);
        await db.SaveChangesAsync(token);

        TempData[$"NewPersonalApiKey:{key.Id}"] = raw;
        return RedirectToAction(nameof(Usage), new { id = key.Id });
    }

    [HttpGet]
    public async Task<IActionResult> Edit(Guid id, CancellationToken token)
    {
        var key = await FindKeyAsync(id, token);
        if (key == null) return NotFound();

        return this.StackView(new PersonalApiKeyEditViewModel
        {
            Id = key.Id,
            CreatedAtUtc = key.CreatedAtUtc,
            LastUsedAtUtc = key.LastUsedAtUtc,
            TotalCalls = key.TotalCalls,
            Name = key.Name,
            CanHandleIncidents = key.CanHandleIncidents,
            ExpiresAtUtc = key.ExpiresAtUtc
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Guid id, PersonalApiKeyEditViewModel model, CancellationToken token)
    {
        var key = await FindKeyAsync(id, token);
        if (key == null) return NotFound();

        DateTime utcExpires = default;
        if (model.ExpiresAtUtc.HasValue)
        {
            utcExpires = model.ExpiresAtUtc.Value.Kind switch
            {
                DateTimeKind.Utc => model.ExpiresAtUtc.Value,
                DateTimeKind.Local => model.ExpiresAtUtc.Value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(model.ExpiresAtUtc.Value, DateTimeKind.Utc)
            };

            if (utcExpires > DateTime.UtcNow.AddDays(PersonalApiKeyCreateViewModel.MaxExpirationDays).AddMinutes(5))
            {
                ModelState.AddModelError(nameof(model.ExpiresAtUtc),
                    localizer["Expiration cannot be more than 100 years from now."]);
            }
        }

        if (!ModelState.IsValid)
        {
            model.Id = key.Id;
            model.CreatedAtUtc = key.CreatedAtUtc;
            model.LastUsedAtUtc = key.LastUsedAtUtc;
            model.TotalCalls = key.TotalCalls;
            return this.StackView(model);
        }

        key.Name = model.Name.Trim();
        key.CanHandleIncidents = model.CanHandleIncidents;
        key.ExpiresAtUtc = utcExpires;
        try
        {
            await db.SaveChangesAsync(token);
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound();
        }

        TempData["SuccessMessage"] = "API key updated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Delete(Guid id, CancellationToken token)
    {
        var key = await FindKeyAsync(id, token);
        if (key == null) return NotFound();

        return this.StackView(new PersonalApiKeyDeleteViewModel
        {
            Key = key
        });
    }

    [HttpPost, ActionName(nameof(Delete)), ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConfirmed(Guid id, CancellationToken token)
    {
        var key = await FindKeyAsync(id, token);
        if (key == null) return NotFound();
        db.PersonalApiKeys.Remove(key);
        try
        {
            await db.SaveChangesAsync(token);
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound();
        }

        TempData["SuccessMessage"] = "API key revoked.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Revoke(Guid id, CancellationToken token) => DeleteConfirmed(id, token);

    private Task<PersonalApiKey?> FindKeyAsync(Guid id, CancellationToken token) =>
        db.PersonalApiKeys.NotCacheable().SingleOrDefaultAsync(item => item.Id == id && item.UserId == UserId, token);
}
