using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Aiursoft.AiurProtocol;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.AiurProtocol.Services;
using Aiursoft.AlertCenter.Client;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.SDK;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.CommandFramework;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using TestResult = Aiursoft.CommandFramework.Models.TestResult;

namespace Aiursoft.AlertCenter.Tests.IntegrationTests;

[TestClass]
public sealed class PersonalApiKeyTests : TestBase
{
    private const string KeyPage = "/PersonalApiKeys";
    private const string CreatePage = "/PersonalApiKeys/Create";
    private const string Api = "/api/v1/personal/incidents";

    private async Task<(Guid Id, string Key)> CreateKey(bool canHandle = false, int expirationDays = 30, string name = "Terminal")
    {
        using var response = await PostForm(CreatePage, KeyForm(canHandle, expirationDays, name), CreatePage);
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
        Assert.IsNotNull(response.Headers.Location);
        Assert.StartsWith("/PersonalApiKeys/Usage/", response.Headers.Location.OriginalString);

        using var usageResponse = await Http.GetAsync(response.Headers.Location);
        usageResponse.EnsureSuccessStatusCode();
        Assert.IsTrue(usageResponse.Headers.CacheControl?.NoStore);
        var html = await usageResponse.Content.ReadAsStringAsync();
        var match = Regex.Match(html, "acpat_([a-f0-9]{32})\\.[A-F0-9]{64}");
        Assert.IsTrue(match.Success, "The Usage page did not display the one-time personal key.");

        using var reloadResponse = await Http.GetAsync(response.Headers.Location);
        reloadResponse.EnsureSuccessStatusCode();
        Assert.DoesNotContain(match.Value, await reloadResponse.Content.ReadAsStringAsync());

        return (Guid.ParseExact(match.Groups[1].Value, "N"), match.Value);
    }

    private static Dictionary<string, string> KeyForm(bool canHandle = false, int expirationDays = 30, string name = "Terminal") => new()
    {
        ["Name"] = name,
        ["ExpirationDays"] = expirationDays.ToString(),
        ["CanHandleIncidents"] = canHandle ? "true" : "false"
    };

    private Task<TestResult> RunCli(string key, string command, params string[] args) => new NestedCommandApp()
        .WithFeature(new PersonalHandler())
        .TestRunAsync(["personal", command, "--server", Http.BaseAddress!.ToString(), "--api-key", key, "--json", .. args]);

    private Task<TestResult> RunCliText(string key, string command, params string[] args) => new NestedCommandApp()
        .WithFeature(new PersonalHandler())
        .TestRunAsync(["personal", command, "--server", Http.BaseAddress!.ToString(), "--api-key", key, .. args]);

    private static JObject Json(TestResult result)
    {
        Assert.AreEqual(0, result.ProgramReturn, result.StdErr);
        return JObject.Parse(result.StdOut);
    }

    private async Task<HttpResponseMessage> Bearer(string key, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body != null) request.Content = JsonContent.Create(body);
        return await Http.SendAsync(request);
    }

    [TestMethod]
    public async Task PersonalCliCanHandleIncidentsAcrossAuthorizedApplicationsWithoutBypassingScopeOrVersion()
    {
        var (email, _) = await RegisterAndLoginAsync();
        Incident mine, shared, readOnly, hidden;
        string accountId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            accountId = (await db.Users.SingleAsync(user => user.Email == email)).Id;
            mine = NewIncident("Owned", "sev2", accountId);
            shared = NewIncident("Shared", "sev2");
            readOnly = NewIncident("Read only", "sev4");
            hidden = NewIncident("Private", "sev2");
            var resolved = NewIncident("Old", "sev2", accountId);
            resolved.Status = Incident.Resolved;
            db.Incidents.AddRange(mine, shared, readOnly, hidden, resolved);
            db.ApplicationUserAccesses.AddRange(
                new ApplicationUserAccess { UserId = accountId, ApplicationId = shared.Application.Id, CanViewIncidents = true, CanUpdateIncidents = true },
                new ApplicationUserAccess { UserId = accountId, ApplicationId = readOnly.Application.Id, CanViewIncidents = true });
            (await db.SeverityRules.SingleAsync(rule => rule.Level == "sev4")).ShowInLists = false;
            await db.SaveChangesAsync();
        }
        var (_, key) = await CreateKey(canHandle: true);
        var (_, reader) = await CreateKey();
        var active = ReadIds(Json(await RunCli(key, "list", "--level", "sev2")));
        CollectionAssert.AreEquivalent(new[] { mine.Id, shared.Id }, active);
        var visible = ReadIds(Json(await RunCli(key, "list", "--all-visible")));
        CollectionAssert.AreEquivalent(new[] { mine.Id, shared.Id, readOnly.Id }, visible);
        Assert.AreEqual(4, ReadIds(Json(await RunCli(key, "list", "--all-visible", "--status", "all"))).Length);
        Assert.AreEqual(0, ReadIds(Json(await RunCli(key, "list", "--mine"))).Length);
        Assert.AreNotEqual(0, (await RunCli(key, "get", "--id", hidden.Id.ToString())).ProgramReturn);
        var sharedId = shared.Id.ToString();
        var initial = Json(await RunCli(reader, "get", "--id", sharedId))["incident"]!;
        Assert.IsFalse(initial.Value<bool>("canManage"));
        var version = initial.Value<string>("version")!;
        var denied = await RunCli(reader, "ack", "--id", sharedId, "--version", version);
        Assert.AreNotEqual(0, denied.ProgramReturn);
        Assert.Contains("Unauthorized", denied.StdErr);
        var premature = await RunCli(key, "resolve", "--id", sharedId, "--version", version, "--reason", "Recovered");
        Assert.AreNotEqual(0, premature.ProgramReturn);
        Json(await RunCli(key, "ack", "--id", sharedId, "--version", version));
        var stale = await RunCli(key, "mitigate", "--id", sharedId, "--version", version, "--reason", "Rolled back");
        Assert.AreNotEqual(0, stale.ProgramReturn);
        Assert.Contains("Conflict", stale.StdErr);
        version = Json(await RunCli(key, "get", "--id", sharedId))["incident"]!.Value<string>("version")!;
        CollectionAssert.AreEqual(new[] { shared.Id }, ReadIds(Json(await RunCli(key, "list", "--mine"))));
        Json(await RunCli(key, "mitigate", "--id", sharedId, "--version", version, "--reason", "Rolled back"));
        version = Json(await RunCli(key, "get", "--id", sharedId))["incident"]!.Value<string>("version")!;
        Json(await RunCli(key, "resolve", "--id", sharedId, "--version", version, "--reason", "Verified recovery"));
        var resolvedDetails = Json(await RunCli(key, "get", "--id", sharedId));
        Assert.AreEqual("resolved", resolvedDetails["incident"]!.Value<string>("status"));
        Assert.IsNotNull(resolvedDetails["incident"]!.Value<string>("ownerName"));
        Assert.AreEqual(3, resolvedDetails["activities"]!.Count());

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var permission = await db.ApplicationUserAccesses.SingleAsync(item => item.ApplicationId == shared.ApplicationId && item.UserId == accountId);
            db.ApplicationUserAccesses.Remove(permission);
            await db.SaveChangesAsync();
        }
        Assert.AreNotEqual(0, (await RunCli(key, "get", "--id", sharedId)).ProgramReturn);
        using var noWrite = await Bearer(key, HttpMethod.Post, $"{Api}/{sharedId}/acknowledge",
            new MobileIncidentAction { Version = Guid.Parse(resolvedDetails["incident"]!.Value<string>("version")!) });
        Assert.AreEqual(Code.Unauthorized, (await noWrite.Content.ReadFromJsonAsync<AiurResponse>())!.Code);
    }

    [TestMethod]
    public async Task PersonalListDefaultsToOccurredAtDescAndSupportsSortOption()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var baseTime = new DateTime(2026, 9, 13, 6, 0, 0, DateTimeKind.Utc);
        Incident incResolved, incNew, incMitigated;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var accountId = (await db.Users.SingleAsync(user => user.Email == email)).Id;
            var app = new SourceApplication { Name = "Personal sort app", OwnerId = accountId };
            incResolved = new Incident
            {
                Application = app, Title = "Resolved newest occurred", Level = "sev2", Status = Incident.Resolved,
                OccurredAtUtc = baseTime.AddMinutes(30), ReceivedAtUtc = baseTime.AddMinutes(31),
                AcknowledgedAtUtc = baseTime.AddMinutes(35), ResolvedAtUtc = baseTime.AddMinutes(40)
            };
            incNew = new Incident
            {
                Application = app, Title = "New delayed received", Level = "sev3", Status = Incident.New,
                OccurredAtUtc = baseTime.AddMinutes(10), ReceivedAtUtc = baseTime.AddMinutes(50)
            };
            incMitigated = new Incident
            {
                Application = app, Title = "Mitigated highest severity", Level = "sev0", Status = Incident.Mitigated,
                OccurredAtUtc = baseTime.AddMinutes(20), ReceivedAtUtc = baseTime.AddMinutes(21),
                AcknowledgedAtUtc = baseTime.AddMinutes(45)
            };
            db.Incidents.AddRange(incResolved, incNew, incMitigated);
            await db.SaveChangesAsync();
        }

        var (_, key) = await CreateKey(canHandle: true);
        CollectionAssert.AreEqual(
            new[] { incResolved.Id, incMitigated.Id, incNew.Id },
            ReadIds(Json(await RunCli(key, "list", "--status", "all"))));
        CollectionAssert.AreEqual(
            new[] { incNew.Id, incResolved.Id, incMitigated.Id },
            ReadIds(Json(await RunCli(key, "list", "--status", "all", "--sort", IncidentSortOptions.ReceivedDesc))));
        CollectionAssert.AreEqual(
            new[] { incMitigated.Id, incResolved.Id, incNew.Id },
            ReadIds(Json(await RunCli(key, "list", "--status", "all", "--sort", IncidentSortOptions.SeverityDesc))));
        CollectionAssert.AreEqual(
            new[] { incMitigated.Id, incResolved.Id, incNew.Id },
            ReadIds(Json(await RunCli(key, "list", "--status", "all", "--sort", IncidentSortOptions.AckedDesc))));
        CollectionAssert.AreEqual(
            new[] { incResolved.Id, incMitigated.Id, incNew.Id },
            ReadIds(Json(await RunCli(key, "list", "--status", "all", "--sort", IncidentSortOptions.ResolvedDesc))));
        CollectionAssert.AreEqual(
            new[] { incMitigated.Id, incNew.Id, incResolved.Id },
            ReadIds(Json(await RunCli(key, "list", "--status", "all", "--sort", IncidentSortOptions.ActiveFirst))));

        var invalid = await RunCli(key, "list", "--status", "all", "--sort", "invalid");
        Assert.AreNotEqual(0, invalid.ProgramReturn);
        Assert.Contains("InvalidInput", invalid.StdErr);
    }

    [TestMethod]
    public async Task PersonalCommentRecordsRealAuthorWithoutChangingStateOrBypassingPermissions()
    {
        var (email, _) = await RegisterAndLoginAsync();
        Incident mine, shared, readOnly, hidden;
        string accountId;
        string displayName;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.SingleAsync(item => item.Email == email);
            user.DisplayName = "Cici Engineer";
            accountId = user.Id;
            displayName = user.DisplayName;
            mine = NewIncident("Owned Comment App", "sev2", accountId);
            shared = NewIncident("Shared Comment App", "sev2");
            readOnly = NewIncident("ReadOnly Comment App", "sev2");
            hidden = NewIncident("Hidden Comment App", "sev2");
            db.Incidents.AddRange(mine, shared, readOnly, hidden);
            db.ApplicationUserAccesses.AddRange(
                new ApplicationUserAccess { UserId = accountId, ApplicationId = shared.Application.Id, CanViewIncidents = true, CanUpdateIncidents = true },
                new ApplicationUserAccess { UserId = accountId, ApplicationId = readOnly.Application.Id, CanViewIncidents = true });
            await db.SaveChangesAsync();
        }

        var (_, handleKey) = await CreateKey(canHandle: true, name: "Handle Key");
        var (_, readOnlyKey) = await CreateKey(canHandle: false, name: "ReadOnly Key");

        var sharedId = shared.Id.ToString();
        var before = Json(await RunCli(handleKey, "get", "--id", sharedId))["incident"]!;
        var versionBefore = before.Value<string>("version")!;
        Assert.AreEqual("new", before.Value<string>("status"));

        // Read-only personal API key cannot comment
        var readerDenied = await RunCli(readOnlyKey, "comment", "--id", sharedId, "--markdown", "Read-only should fail");
        Assert.AreNotEqual(0, readerDenied.ProgramReturn);
        Assert.Contains("Unauthorized", readerDenied.StdErr);
        using var readerHttpDenied = await Bearer(readOnlyKey, HttpMethod.Post, $"{Api}/{sharedId}/comments",
            new MobileCommentRequest { Markdown = "Read-only HTTP should fail" });
        Assert.AreEqual(Code.Unauthorized, (await readerHttpDenied.Content.ReadFromJsonAsync<AiurResponse>())!.Code);

        // View-only app permission and unauthorized app cannot be commented on
        var viewOnlyDenied = await RunCli(handleKey, "comment", "--id", readOnly.Id.ToString(), "--markdown", "No update grant");
        Assert.AreNotEqual(0, viewOnlyDenied.ProgramReturn);
        Assert.Contains("Unauthorized", viewOnlyDenied.StdErr);
        var hiddenDenied = await RunCli(handleKey, "comment", "--id", hidden.Id.ToString(), "--markdown", "Hidden app");
        Assert.AreNotEqual(0, hiddenDenied.ProgramReturn);
        Assert.Contains("Unauthorized", hiddenDenied.StdErr);

        // Nonexistent incident returns NotFound
        var missing = await RunCli(handleKey, "comment", "--id", Guid.NewGuid().ToString(), "--markdown", "Missing incident");
        Assert.AreNotEqual(0, missing.ProgramReturn);
        Assert.Contains("NotFound", missing.StdErr);

        // Validation: blank and >4000 characters rejected
        var blank = await RunCli(handleKey, "comment", "--id", sharedId, "--markdown", "   ");
        Assert.AreNotEqual(0, blank.ProgramReturn);
        Assert.Contains("InvalidInput", blank.StdErr);
        var tooLong = await RunCli(handleKey, "comment", "--id", sharedId, "--markdown", new string('x', 4001));
        Assert.AreNotEqual(0, tooLong.ProgramReturn);
        Assert.Contains("InvalidInput", tooLong.StdErr);

        // Happy path via CLI (human output) on shared incident
        const string cliMarkdown = "**Root cause:** Runner graceful shutdown fixed.";
        var textResult = await RunCliText(handleKey, "comment", "--id", sharedId, "--markdown", cliMarkdown);
        Assert.AreEqual(0, textResult.ProgramReturn, textResult.StdErr);
        Assert.Contains("Comment added.", textResult.StdOut);
        Assert.DoesNotContain("updated version", textResult.StdOut);
        Assert.DoesNotContain(handleKey, textResult.StdOut + textResult.StdErr);

        // Happy path via CLI (--json) on owned incident
        var ownedJson = Json(await RunCli(handleKey, "comment", "--id", mine.Id.ToString(), "--markdown", "Owned app note"));
        Assert.AreEqual((int)Code.JobDone, ownedJson.Value<int>("code"));

        // Happy path via SDK AlertCenterPersonalClient
        const string sdkMarkdown = "**Follow-up:** Confirmed green after deploy.";
        var sdkServices = new ServiceCollection();
        sdkServices.AddLogging();
        sdkServices.AddAiurProtocolClient();
        await using (var provider = sdkServices.BuildServiceProvider())
        {
            var sdkClient = new AlertCenterPersonalClient(
                provider.GetRequiredService<AiurProtocolClient>(), Http.BaseAddress!.ToString(), handleKey);
            var sdkResponse = await sdkClient.CommentAsync(shared.Id, sdkMarkdown);
            Assert.AreEqual(Code.JobDone, sdkResponse.Code);
        }

        // Verify incident state & version are unchanged and timeline attributes the real user (not "Application")
        var after = Json(await RunCli(handleKey, "get", "--id", sharedId));
        Assert.AreEqual("new", after["incident"]!.Value<string>("status"));
        Assert.AreEqual(versionBefore, after["incident"]!.Value<string>("version"));
        var activities = after["activities"]!.ToList();
        Assert.HasCount(2, activities);
        Assert.IsTrue(activities.All(item => item.Value<string>("type") == "comment" && item.Value<string>("actorName") == displayName));
        CollectionAssert.AreEquivalent(
            new[] { cliMarkdown, sdkMarkdown },
            activities.Select(item => item.Value<string>("note")!).ToArray());

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var savedComments = await db.IncidentComments.AsNoTracking()
                .Where(item => item.IncidentId == shared.Id)
                .ToListAsync();
            Assert.HasCount(2, savedComments);
            Assert.IsTrue(savedComments.All(item => item.AuthorId == accountId && item.AuthorName == displayName));

            // Revoke shared app access and verify subsequent comment is rejected
            var permission = await db.ApplicationUserAccesses.SingleAsync(
                item => item.ApplicationId == shared.ApplicationId && item.UserId == accountId);
            db.ApplicationUserAccesses.Remove(permission);
            await db.SaveChangesAsync();
        }

        using var afterRevoke = await Bearer(handleKey, HttpMethod.Post, $"{Api}/{sharedId}/comments",
            new MobileCommentRequest { Markdown = "After revoke" });
        Assert.AreEqual(Code.Unauthorized, (await afterRevoke.Content.ReadFromJsonAsync<AiurResponse>())!.Code);
    }

    [TestMethod]
    public async Task PersonalKeysAreShownOnceAndCannotBeManagedByOtherAccountsOrUsedOutsidePersonalApi()
    {
        var (ownerEmail, ownerPassword) = await RegisterAndLoginAsync();
        using var noCsrf = await PostForm(CreatePage, KeyForm(), CreatePage, includeToken: false);
        Assert.AreEqual(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        var (id, key) = await CreateKey();
        using var keyPage = await Http.GetAsync(KeyPage);
        var html = await keyPage.Content.ReadAsStringAsync();
        Assert.Contains("href=\"/PersonalApiKeys", html);
        Assert.DoesNotContain(key, html);
        using var cookieOnly = await Http.GetAsync(Api);
        Assert.AreEqual(HttpStatusCode.Unauthorized, cookieOnly.StatusCode);
        using var wrongSecret = await Bearer(key[..^1] + (key[^1] == 'A' ? 'B' : 'A'), HttpMethod.Get, Api);
        Assert.AreEqual(HttpStatusCode.Unauthorized, wrongSecret.StatusCode);
        using var mobile = await Bearer(key, HttpMethod.Get, "/api/v1/mobile/incidents");
        Assert.AreEqual(HttpStatusCode.Unauthorized, mobile.StatusCode);
        using var integration = await Bearer(key, HttpMethod.Get, "/api/v1/incidents");
        Assert.AreEqual(HttpStatusCode.Unauthorized, integration.StatusCode);
        using var local = await Http.PostAsJsonAsync("/api/v1/auth/local/login", new LocalLoginRequest
            { EmailOrUserName = ownerEmail, Password = ownerPassword });
        local.EnsureSuccessStatusCode();
        var auth = (await local.Content.ReadFromJsonAsync<LocalAuthenticationResponse>())!;
        using var localInPersonal = await Bearer(auth.AccessToken, HttpMethod.Get, Api);
        Assert.AreEqual(HttpStatusCode.Unauthorized, localInPersonal.StatusCode);

        await RegisterAndLoginAsync();
        using var otherUsage = await Http.GetAsync($"{KeyPage}/Usage/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, otherUsage.StatusCode);
        using var otherEdit = await Http.GetAsync($"{KeyPage}/Edit/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, otherEdit.StatusCode);
        using var other = await PostForm(KeyPage + "/Revoke", new() { ["id"] = id.ToString() }, CreatePage);
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);
        using var stillValid = await Bearer(key, HttpMethod.Get, Api);
        Assert.AreEqual(HttpStatusCode.OK, stillValid.StatusCode);

        using var login = await PostForm("/Account/Login", new()
            { ["EmailOrUserName"] = ownerEmail, ["Password"] = ownerPassword });
        Assert.AreEqual(HttpStatusCode.Found, login.StatusCode);
        using var noCsrfRevoke = await PostForm(KeyPage + "/Revoke", new() { ["id"] = id.ToString() }, CreatePage, includeToken: false);
        Assert.AreEqual(HttpStatusCode.BadRequest, noCsrfRevoke.StatusCode);
        using var revoked = await PostForm(KeyPage + "/Revoke", new() { ["id"] = id.ToString() }, CreatePage);
        Assert.AreEqual(HttpStatusCode.Found, revoked.StatusCode);
        using var after = await Bearer(key, HttpMethod.Get, Api);
        Assert.AreEqual(HttpStatusCode.Unauthorized, after.StatusCode);

        var (expiredId, expiredKey) = await CreateKey();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var record = await db.PersonalApiKeys.SingleAsync(item => item.Id == expiredId);
            Assert.HasCount(32, record.SecretHash);
            record.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        using var expired = await Bearer(expiredKey, HttpMethod.Get, Api);
        Assert.AreEqual(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [TestMethod]
    public async Task PersonalKeyLifecycleSupports100YearCapNonRotatingEditDeleteAndTelemetry()
    {
        await RegisterAndLoginAsync();

        // > 100 years rejected on Create
        using var tooLong = await PostForm(CreatePage, KeyForm(expirationDays: 36501, name: "Too Long"), CreatePage);
        Assert.AreEqual(HttpStatusCode.OK, tooLong.StatusCode);
        Assert.Contains("100 years", await tooLong.Content.ReadAsStringAsync());

        // 100 years accepted on Create
        var (id, rawKey) = await CreateKey(canHandle: false, expirationDays: 36500, name: "Century CLI");

        // Usage telemetry tracked atomically on Bearer call
        using var call1 = await Bearer(rawKey, HttpMethod.Get, Api);
        Assert.AreEqual(HttpStatusCode.OK, call1.StatusCode);
        using var call2 = await Bearer(rawKey, HttpMethod.Get, Api);
        Assert.AreEqual(HttpStatusCode.OK, call2.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var record = await db.PersonalApiKeys.SingleAsync(item => item.Id == id);
            Assert.AreEqual(2L, record.TotalCalls);
            Assert.IsNotNull(record.LastUsedAtUtc);
        }

        // Edit GET renders metadata & UTC input
        var editPath = $"{KeyPage}/Edit/{id}";
        using var editGet = await Http.GetAsync(editPath);
        editGet.EnsureSuccessStatusCode();
        Assert.Contains("Century CLI", await editGet.Content.ReadAsStringAsync());

        // Edit > 100 years rejected
        using var editTooLong = await PostForm(editPath, new()
        {
            ["Name"] = "Century CLI",
            ["CanHandleIncidents"] = "true",
            ["ExpiresAtUtc"] = DateTime.UtcNow.AddDays(36510).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
        }, editPath);
        Assert.AreEqual(HttpStatusCode.OK, editTooLong.StatusCode);
        Assert.Contains("100 years", await editTooLong.Content.ReadAsStringAsync());

        // Valid non-rotating Edit updates Name, scope, and expiration while preserving secret
        var newExpiry = DateTime.UtcNow.AddDays(365);
        using var editOk = await PostForm(editPath, new()
        {
            ["Name"] = "Renamed CLI",
            ["CanHandleIncidents"] = "true",
            ["ExpiresAtUtc"] = newExpiry.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
        }, editPath);
        Assert.AreEqual(HttpStatusCode.Found, editOk.StatusCode);

        using var afterEditCall = await Bearer(rawKey, HttpMethod.Get, Api);
        Assert.AreEqual(HttpStatusCode.OK, afterEditCall.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var record = await db.PersonalApiKeys.SingleAsync(item => item.Id == id);
            Assert.AreEqual("Renamed CLI", record.Name);
            Assert.IsTrue(record.CanHandleIncidents);
            Assert.AreEqual(3L, record.TotalCalls);
        }

        // Dedicated Delete GET & POST revokes key
        var deletePath = $"{KeyPage}/Delete/{id}";
        using var deleteGet = await Http.GetAsync(deletePath);
        deleteGet.EnsureSuccessStatusCode();
        Assert.Contains("Renamed CLI", await deleteGet.Content.ReadAsStringAsync());

        using var deletePost = await PostForm(deletePath, new(), deletePath);
        Assert.AreEqual(HttpStatusCode.Found, deletePost.StatusCode);

        using var afterDeleteCall = await Bearer(rawKey, HttpMethod.Get, Api);
        Assert.AreEqual(HttpStatusCode.Unauthorized, afterDeleteCall.StatusCode);
    }

    private static Incident NewIncident(string app, string level, string? owner = null) => new()
    {
        Application = new SourceApplication { Name = app, OwnerId = owner }, Title = $"Incident in {app}", Level = level
    };

    private static Guid[] ReadIds(JObject list) => list["incidents"]!.Select(item => Guid.Parse(item.Value<string>("id")!)).ToArray();
}
