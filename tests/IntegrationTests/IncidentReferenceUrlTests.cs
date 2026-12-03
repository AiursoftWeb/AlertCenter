using System.Net;
using Aiursoft.AiurProtocol.Exceptions;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.AlertCenter.Client;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.SDK;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.CommandFramework;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AlertCenter.Tests.IntegrationTests;

public partial class IncidentPagesTests
{
    [TestMethod]
    public async Task SdkReportingAndQueryApplyReferenceUrlValidationAndDynamicFallback()
    {
        var key = await CreateApplication();
        var appId = Guid.Parse(key.Split('.')[0]);
        var defaultUrl = "https://docs.example.com/runbooks/app-default";
        var updatedDefaultUrl = "https://docs.example.com/runbooks/app-default-v2";
        var explicitUrl = "https://docs.example.com/runbooks/disk-full";

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var app = await db.SourceApplications.SingleAsync(item => item.Id == appId);
            app.DefaultReferenceUrl = defaultUrl;
            await db.SaveChangesAsync();
        }

        await using var services = ReportingClient(key);
        var client = services.GetRequiredService<AlertCenterApiClient>();

        foreach (var invalidUrl in new[]
                 {
                     "javascript:alert(1)",
                     "ftp://docs.example.com/runbook",
                     "/relative/runbook",
                     "https://docs.example.com/" + new string('a', 2040)
                 })
        {
            await Assert.ThrowsAsync<AiurBadApiInputException>(() => client.CreateIncidentAsync(new CreateIncidentRequest
            {
                ReportId = Guid.NewGuid(),
                Title = "Invalid reference URL",
                Level = "sev3",
                OccurredAtUtc = DateTimeOffset.UtcNow,
                ReferenceUrl = invalidUrl
            }));
        }

        var fallbackReceipt = await client.CreateIncidentAsync(new CreateIncidentRequest
        {
            ReportId = Guid.NewGuid(),
            Title = "Incident using app default reference",
            Level = "sev2",
            OccurredAtUtc = DateTimeOffset.UtcNow
        });
        var explicitReceipt = await client.CreateIncidentAsync(new CreateIncidentRequest
        {
            ReportId = Guid.NewGuid(),
            Title = "Incident with explicit reference",
            Level = "sev2",
            OccurredAtUtc = DateTimeOffset.UtcNow,
            ReferenceUrl = $"  {explicitUrl}  "
        });

        // Verify Get and Query both return effective reference URLs.
        Assert.AreEqual(defaultUrl, (await client.GetIncidentAsync(fallbackReceipt.IncidentId)).Incident.ReferenceUrl);
        Assert.AreEqual(explicitUrl, (await client.GetIncidentAsync(explicitReceipt.IncidentId)).Incident.ReferenceUrl);

        var queried = (await client.QueryIncidentsAsync(new QueryIncidentsRequest())).Items;
        Assert.AreEqual(defaultUrl, queried.Single(i => i.IncidentId == fallbackReceipt.IncidentId).ReferenceUrl);
        Assert.AreEqual(explicitUrl, queried.Single(i => i.IncidentId == explicitReceipt.IncidentId).ReferenceUrl);

        // Patch metadata and query via MetadataKey+MetadataValue filter (distinct code path in IncidentReportsController.Query).
        var metadataKey = await CreateApplicationKey(appId, metadata: true);
        await using var metadataServices = ReportingClient(metadataKey);
        var metadataClient = metadataServices.GetRequiredService<AlertCenterApiClient>();
        var currentFallback = (await metadataClient.GetIncidentAsync(fallbackReceipt.IncidentId)).Incident;
        await metadataClient.PatchIncidentMetadataAsync(fallbackReceipt.IncidentId, new PatchIncidentMetadataRequest
        {
            Version = currentFallback.Version,
            Property = "probe",
            Value = new JValue("disk")
        });
        var byMetadata = (await metadataClient.QueryIncidentsAsync(new QueryIncidentsRequest { MetadataKey = "probe", MetadataValue = "disk" })).Items;
        Assert.AreEqual(defaultUrl, byMetadata.Single().ReferenceUrl);

        // Updating application DefaultReferenceUrl dynamically updates fallback incidents without touching explicit overrides.
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var app = await db.SourceApplications.SingleAsync(item => item.Id == appId);
            app.DefaultReferenceUrl = updatedDefaultUrl;
            await db.SaveChangesAsync();
        }
        Assert.AreEqual(updatedDefaultUrl, (await client.GetIncidentAsync(fallbackReceipt.IncidentId)).Incident.ReferenceUrl);
        Assert.AreEqual(explicitUrl, (await client.GetIncidentAsync(explicitReceipt.IncidentId)).Incident.ReferenceUrl);

        // Clearing application DefaultReferenceUrl dynamically clears fallback while keeping explicit overrides.
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var app = await db.SourceApplications.SingleAsync(item => item.Id == appId);
            app.DefaultReferenceUrl = null;
            await db.SaveChangesAsync();
        }
        Assert.IsNull((await client.GetIncidentAsync(fallbackReceipt.IncidentId)).Incident.ReferenceUrl);
        Assert.AreEqual(explicitUrl, (await client.GetIncidentAsync(explicitReceipt.IncidentId)).Incident.ReferenceUrl);
    }

    [TestMethod]
    public async Task ApplicationDefaultReferencePageSupportsCreateUpdateClearValidationAndPermissions()
    {
        await LoginAsAdmin();
        const string initialUrl = "https://docs.example.com/runbooks/orders";
        const string updatedUrl = "https://docs.example.com/runbooks/orders-v2";

        // Reject invalid DefaultReferenceUrl during application creation.
        using (var invalidCreate = await PostForm("/Applications/CreateApplication", new()
               {
                   ["Name"] = "Invalid Ref App",
                   ["DefaultReferenceUrl"] = "javascript:alert(1)"
               }, "/Applications/Applications"))
        {
            Assert.AreEqual(HttpStatusCode.OK, invalidCreate.StatusCode);
            Assert.Contains("validation-summary-errors", await invalidCreate.Content.ReadAsStringAsync());
        }

        // Create application with valid DefaultReferenceUrl.
        using (var created = await PostForm("/Applications/CreateApplication", new()
               {
                   ["Name"] = "Orders Service",
                   ["DefaultReferenceUrl"] = $"  {initialUrl}  "
               }, "/Applications/Applications"))
        {
            Assert.AreEqual(HttpStatusCode.Found, created.StatusCode);
        }

        Guid appId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var app = await db.SourceApplications.SingleAsync(item => item.Name == "Orders Service");
            appId = app.Id;
            Assert.AreEqual(initialUrl, app.DefaultReferenceUrl);
        }

        var referencePageUrl = $"/Applications/Reference/{appId}";
        var appsHtml = await Http.GetStringAsync("/Applications/Applications");
        Assert.Contains(referencePageUrl, appsHtml);
        Assert.Contains($"href=\"{initialUrl}\"", appsHtml);

        Assert.Contains($"value=\"{initialUrl}\"", await Http.GetStringAsync(referencePageUrl));

        // Reject invalid URLs on /Applications/Reference/{id}.
        foreach (var bad in new[] { "javascript:alert(1)", "ftp://example.com/doc", "not-a-url", "https://example.com/" + new string('x', 2040) })
        {
            using var invalid = await PostForm(referencePageUrl, new()
            {
                ["Id"] = appId.ToString(),
                ["DefaultReferenceUrl"] = bad
            }, referencePageUrl);
            Assert.AreEqual(HttpStatusCode.OK, invalid.StatusCode);
            Assert.Contains("validation-summary-errors", await invalid.Content.ReadAsStringAsync());
        }

        // Missing antiforgery and missing app ID.
        using var missingToken = await PostForm(referencePageUrl, new() { ["Id"] = appId.ToString(), ["DefaultReferenceUrl"] = updatedUrl }, includeToken: false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingToken.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Http.GetAsync($"/Applications/Reference/{Guid.NewGuid()}")).StatusCode);

        // Update URL.
        AssertRedirect(await PostForm(referencePageUrl, new()
        {
            ["Id"] = appId.ToString(),
            ["DefaultReferenceUrl"] = $" {updatedUrl} "
        }, referencePageUrl), "/Applications/Applications");
        var afterUpdateHtml = await Http.GetStringAsync("/Applications/Applications");
        Assert.Contains("Default reference URL updated.", afterUpdateHtml);
        Assert.Contains($"href=\"{updatedUrl}\"", afterUpdateHtml);

        // Clear URL by submitting blank.
        AssertRedirect(await PostForm(referencePageUrl, new()
        {
            ["Id"] = appId.ToString(),
            ["DefaultReferenceUrl"] = "   "
        }, referencePageUrl), "/Applications/Applications");
        var afterClearHtml = await Http.GetStringAsync("/Applications/Applications");
        Assert.Contains("Default reference URL cleared.", afterClearHtml);
        Assert.DoesNotContain(updatedUrl, afterClearHtml);

        // Permission boundary check: delegate without CanManageApplication is forbidden, with CanManageApplication is allowed only for granted app.
        var otherKey = await CreateApplication();
        var otherId = Guid.Parse(otherKey.Split('.')[0]);
        var (email, _) = await RegisterAndLoginAsync();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.SingleAsync(item => item.Email == email);
            db.ApplicationUserAccesses.Add(new ApplicationUserAccess
            {
                ApplicationId = appId,
                UserId = user.Id,
                CanViewIncidents = true,
                CanManageApiKeys = true
            });
            await db.SaveChangesAsync();
        }
        Assert.DoesNotContain(referencePageUrl, await Http.GetStringAsync("/Applications/Applications"));
        AssertForbidden(await Http.GetAsync(referencePageUrl));
        AssertForbidden(await PostForm(referencePageUrl, new() { ["Id"] = appId.ToString(), ["DefaultReferenceUrl"] = updatedUrl }, "/Applications/Applications"));

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            (await db.ApplicationUserAccesses.SingleAsync(item => item.ApplicationId == appId)).CanManageApplication = true;
            await db.SaveChangesAsync();
        }
        Assert.AreEqual(HttpStatusCode.OK, (await Http.GetAsync(referencePageUrl)).StatusCode);
        AssertRedirect(await PostForm(referencePageUrl, new() { ["Id"] = appId.ToString(), ["DefaultReferenceUrl"] = updatedUrl }, referencePageUrl), "/Applications/Applications");
        AssertForbidden(await Http.GetAsync($"/Applications/Reference/{otherId}"));
        AssertForbidden(await PostForm("/Applications/Reference", new() { ["Id"] = otherId.ToString(), ["DefaultReferenceUrl"] = updatedUrl }, referencePageUrl));
    }

    [TestMethod]
    public async Task IncidentWebUiCreateAndDetailsRenderReferenceUrlWithFallbackAndValidation()
    {
        var key = await CreateApplication();
        var appId = Guid.Parse(key.Split('.')[0]);
        const string defaultUrl = "https://docs.example.com/runbooks/default-guide";
        const string explicitUrl = "https://docs.example.com/runbooks/specific-guide";

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var app = await db.SourceApplications.SingleAsync(item => item.Id == appId);
            app.DefaultReferenceUrl = defaultUrl;
            await db.SaveChangesAsync();
        }

        // Manual create form rejects invalid ReferenceUrl.
        using (var invalid = await PostForm("/Incidents/Create", new()
               {
                   ["ApplicationId"] = appId.ToString(),
                   ["Title"] = "Bad manual reference",
                   ["Level"] = "sev2",
                   ["ReferenceUrl"] = "javascript:alert(1)"
               }, "/Incidents/Create"))
        {
            Assert.AreEqual(HttpStatusCode.OK, invalid.StatusCode);
            Assert.Contains("validation-summary-errors", await invalid.Content.ReadAsStringAsync());
        }

        // Manual create with explicit ReferenceUrl renders explicit URL on Details page.
        using var explicitCreate = await PostForm("/Incidents/Create", new()
        {
            ["ApplicationId"] = appId.ToString(),
            ["Title"] = "Manual alert with explicit ref",
            ["Level"] = "sev2",
            ["ReferenceUrl"] = explicitUrl
        }, "/Incidents/Create");
        Assert.AreEqual(HttpStatusCode.Found, explicitCreate.StatusCode);
        var explicitDetailsHtml = await Http.GetStringAsync(explicitCreate.Headers.Location!);
        Assert.Contains($"href=\"{explicitUrl}\"", explicitDetailsHtml);
        Assert.Contains("Reference URL", explicitDetailsHtml);
        Assert.DoesNotContain(defaultUrl, explicitDetailsHtml);

        // Manual create without ReferenceUrl falls back to application DefaultReferenceUrl on Details page.
        using var fallbackCreate = await PostForm("/Incidents/Create", new()
        {
            ["ApplicationId"] = appId.ToString(),
            ["Title"] = "Manual alert using default ref",
            ["Level"] = "sev2"
        }, "/Incidents/Create");
        Assert.AreEqual(HttpStatusCode.Found, fallbackCreate.StatusCode);
        var fallbackDetailsHtml = await Http.GetStringAsync(fallbackCreate.Headers.Location!);
        Assert.Contains($"href=\"{defaultUrl}\"", fallbackDetailsHtml);
        Assert.Contains("Reference URL", fallbackDetailsHtml);
    }

    [TestMethod]
    public async Task MobileApiAndCliSupportReferenceUrlAndFallback()
    {
        var key = await CreateApplication();
        var appId = Guid.Parse(key.Split('.')[0]);
        var fullKey = await CreateApplicationKey(appId, severity: true, mitigate: true, metadata: true);
        const string defaultUrl = "https://docs.example.com/runbooks/mobile-default";
        const string cliUrl = "https://docs.example.com/runbooks/cli-explicit";
        const string ciUrl = "https://docs.example.com/runbooks/ci-pipeline";
        const string mobileUrl = "https://docs.example.com/runbooks/mobile-explicit";

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var app = await db.SourceApplications.SingleAsync(item => item.Id == appId);
            app.DefaultReferenceUrl = defaultUrl;
            await db.SaveChangesAsync();
        }

        // Mobile API exposes DefaultReferenceUrl, validates ReferenceUrl, and returns EffectiveReferenceUrl.
        var token = await MobileLogin();
        var apps = await MobileCall<MobileApplicationsResponse>(token, HttpMethod.Get, "/api/v1/mobile/applications");
        Assert.AreEqual(defaultUrl, apps.Applications.Single(item => item.Id == appId).DefaultReferenceUrl);

        var badMobile = await MobileCall<AiurResponse>(token, HttpMethod.Post, "/api/v1/mobile/incidents", new MobileCreateIncidentRequest
        {
            ApplicationId = appId,
            Title = "Bad mobile reference",
            Level = "sev3",
            ReferenceUrl = "ftp://invalid.example.com"
        });
        Assert.AreEqual(Code.InvalidInput, badMobile.Code);

        var mobileExplicit = await MobileCall<MobileCreatedIncidentResponse>(token, HttpMethod.Post, "/api/v1/mobile/incidents", new MobileCreateIncidentRequest
        {
            ApplicationId = appId,
            Title = "Mobile explicit ref",
            Level = "sev2",
            ReferenceUrl = mobileUrl
        });
        Assert.AreEqual(Code.JobDone, mobileExplicit.Code);
        var mobileExplicitDetail = await MobileCall<MobileIncidentResponse>(token, HttpMethod.Get, $"/api/v1/mobile/incidents/{mobileExplicit.IncidentId}");
        Assert.AreEqual(mobileUrl, mobileExplicitDetail.Incident.ReferenceUrl);

        var mobileFallback = await MobileCall<MobileCreatedIncidentResponse>(token, HttpMethod.Post, "/api/v1/mobile/incidents", new MobileCreateIncidentRequest
        {
            ApplicationId = appId,
            Title = "Mobile fallback ref",
            Level = "sev2"
        });
        Assert.AreEqual(Code.JobDone, mobileFallback.Code);
        var mobileFallbackDetail = await MobileCall<MobileIncidentResponse>(token, HttpMethod.Get, $"/api/v1/mobile/incidents/{mobileFallback.IncidentId}");
        Assert.AreEqual(defaultUrl, mobileFallbackDetail.Incident.ReferenceUrl);

        // CLI create --reference-url and get (JSON + text).
        var cliCreated = CliJson(await RunIncidentCli(fullKey, "create",
            "--report-id", Guid.NewGuid().ToString(),
            "--title", "CLI alert with reference",
            "--level", "sev2",
            "--occurred-at", "2026-12-03T07:00:00Z",
            "--reference-url", cliUrl,
            "--json"));
        var cliIncidentId = cliCreated.Value<string>("incidentId")!;
        var cliGetJson = CliJson(await RunIncidentCli(fullKey, "get", "--id", cliIncidentId, "--json"))["incident"]!;
        Assert.AreEqual(cliUrl, cliGetJson.Value<string>("referenceUrl"));
        var cliGetText = await RunIncidentCli(fullKey, "get", "--id", cliIncidentId);
        Assert.AreEqual(0, cliGetText.ProgramReturn, cliGetText.StdErr);
        Assert.Contains($"Reference URL: {cliUrl}", cliGetText.StdOut);

        // CLI ci report --reference-url.
        var ciEnv = new Dictionary<string, string>
        {
            ["CI_SERVER_URL"] = "https://gitlab.example.com",
            ["CI_PROJECT_ID"] = "777",
            ["CI_PROJECT_PATH"] = "aiursoft/demo",
            ["CI_COMMIT_BRANCH"] = "master",
            ["CI_PIPELINE_ID"] = "99",
            ["CI_PIPELINE_URL"] = "https://gitlab.example.com/aiursoft/demo/-/pipelines/99",
            ["CI_COMMIT_SHA"] = "0123456789abcdef0123456789abcdef01234567",
            ["CI_PIPELINE_CREATED_AT"] = "2026-12-03T07:00:00Z"
        };
        CliJson(await new NestedCommandApp()
            .WithFeature(new CiReportHandler(name => ciEnv.GetValueOrDefault(name)))
            .TestRunAsync(["report", "--server", Http.BaseAddress!.ToString(), "--api-key", fullKey, "--result", "failed", "--reference-url", ciUrl, "--json"]));
        var ciDetails = (await ReportedIncidents(fullKey)).Single(item => item.Value<string>("title")!.Contains("aiursoft/demo"));
        Assert.AreEqual(ciUrl, ciDetails.Value<string>("referenceUrl"));
    }
}
