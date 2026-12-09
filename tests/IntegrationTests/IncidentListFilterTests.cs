using System.Net;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.WebTools;
using Microsoft.AspNetCore.WebUtilities;

namespace Aiursoft.AlertCenter.Tests.IntegrationTests;

public partial class IncidentPagesTests
{
    [TestMethod]
    [DataRow(2)]
    [DataRow(0)]
    public async Task DashboardAndIncidentListsCountOnlyVisibleUnmitigatedIncidents(int activeCount)
    {
        await LoginAsAdmin();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var owner = db.Users.Single(user => user.Email == "admin@default.com");
            var application = new SourceApplication { Name = "Visible incidents", OwnerId = owner.Id };
            for (var index = 0; index < activeCount; index++)
                db.Incidents.Add(new Incident
                {
                    Application = application, Title = "Needs action " + index,
                    AcknowledgedAtUtc = index == 0 ? DateTime.UtcNow : null,
                    OwnerId = index == 0 ? owner.Id : null
                });
            for (var index = 0; index < 4; index++)
                db.Incidents.Add(new Incident
                {
                    Application = application, Title = "Already mitigated " + index,
                    Status = Incident.Mitigated
                });
            db.Incidents.Add(new Incident { Application = application, Title = "Already resolved", Status = Incident.Resolved });
            db.Incidents.Add(new Incident { Application = new SourceApplication { Name = "Private application" }, Title = "Hidden incident" });
            await db.SaveChangesAsync();
        }

        var html = WebUtility.HtmlDecode(await Http.GetStringAsync("/Dashboard"));
        var count = Regex.Match(html, "Ongoing Incident.*?<h2[^>]*>([0-9]+)</h2>", RegexOptions.Singleline);
        Assert.IsTrue(count.Success);
        Assert.AreEqual(activeCount.ToString(), count.Groups[1].Value);
        Assert.Contains("href=\"/Incidents?status=new\"", html);
        Assert.DoesNotContain("Hidden incident", html);
        var urgent = Regex.Match(html, "Ongoing Incident Requires Response(.*?)<!-- Recent Incidents Stream -->", RegexOptions.Singleline);
        Assert.AreEqual(activeCount > 0, urgent.Success);
        if (activeCount > 0)
        {
            Assert.Contains("Requires Immediate Action", html);
            Assert.Contains("Needs action 0", urgent.Value);
            Assert.Contains("Needs action 1", urgent.Value);
            Assert.DoesNotContain("Already mitigated", urgent.Value);
            Assert.DoesNotContain("Already resolved", urgent.Value);
        }
        else
        {
            Assert.DoesNotContain("Requires Immediate Action", html);
            Assert.Contains("No incidents requiring immediate action", html);
        }
        foreach (var (path, expectedCount) in new[]
        {
            ("/Incidents", activeCount),
            ("/Incidents?status=new", activeCount),
            ("/Incidents?status=mitigated", activeCount),
            ("/Incidents/Mine", activeCount > 0 ? 1 : 0)
        })
        {
            var list = WebUtility.HtmlDecode(await Http.GetStringAsync(path));
            var badge = Regex.Match(list, "([0-9]+) (?:ongoing|unmitigated) incidents across accessible applications");
            if (expectedCount > 0)
            {
                Assert.IsTrue(badge.Success, path);
                Assert.AreEqual(expectedCount.ToString(), badge.Groups[1].Value, path);
                Assert.Contains($"{expectedCount} unmitigated incidents across accessible applications", list);
            }
            else
            {
                Assert.IsFalse(badge.Success, path);
                Assert.Contains("No unmitigated incidents in this queue", list);
            }
        }
        var allIncidents = await Http.GetStringAsync("/Incidents");
        Assert.Contains("Already mitigated", allIncidents);
        Assert.Contains("Already resolved", allIncidents);
        var filtered = await Http.GetStringAsync("/Incidents?status=new");
        Assert.DoesNotContain("Already mitigated", filtered);
        Assert.DoesNotContain("Already resolved", filtered);
    }

    private async Task<Incident[]> SeedIncidentFilters()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var orders = new SourceApplication { OwnerId = db.Users.Single(user => user.Email == "admin@default.com").Id, Name = "Orders application" };
        var inventory = new SourceApplication { OwnerId = db.Users.Single(user => user.Email == "admin@default.com").Id, Name = "Inventory application" };
        var start = new DateTime(2026, 9, 8, 0, 0, 0, DateTimeKind.Utc);
        var messages = new[]
        {
            new Incident { Application = orders, ReportId = Guid.NewGuid(), Title = "Needle at start", Level = "sev1", ReceivedAtUtc = start },
            new Incident { Application = orders, ReportId = Guid.NewGuid(), Title = "Body match", Content = new string('x', 300) + " NEEDLE 50%_ <script>", Level = "sev1", ReceivedAtUtc = start.AddDays(1).AddTicks(-1) },
            new Incident { Application = orders, ReportId = Guid.NewGuid(), Title = "Different severity", Content = "needle", Level = "sev4", ReceivedAtUtc = start.AddHours(1) },
            new Incident { Application = inventory, ReportId = Guid.NewGuid(), Title = "Different application", Content = "needle", Level = "sev1", ReceivedAtUtc = start.AddHours(2) },
            new Incident { Application = orders, ReportId = Guid.NewGuid(), Title = "Next day", Content = "needle", Level = "sev1", ReceivedAtUtc = start.AddDays(1) },
            new Incident { Application = orders, ReportId = Guid.NewGuid(), Title = "Previous day", Content = "needle", Level = "sev1", ReceivedAtUtc = start.AddTicks(-1) }
        };
        db.Incidents.AddRange(messages);
        await db.SaveChangesAsync();
        return messages;
    }

    private static Guid[] AlertIncidentIds(string html) => Regex.Matches(html, "href=\"/Incidents/Details/([a-fA-F0-9-]+)\"")
        .Select(match => Guid.Parse(match.Groups[1].Value)).Distinct().ToArray();

    [TestMethod]
    [DataRow(Incident.New)]
    [DataRow(Incident.Mitigated)]
    [DataRow(Incident.Resolved)]
    public async Task IncidentListKeepsOriginalOceAndShowsOnlyTheLastAcknowledgingOwner(string state)
    {
        var incidents = await SeedIncidentFilters();
        var id = incidents[0].Id;
        string ownerName;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.SingleAsync(item => item.Email == "admin@default.com");
            ownerName = user.DisplayName;
            var incident = await db.Incidents.SingleAsync(item => item.Id == id);
            incident.Status = state;
            incident.OwnerDisplayName = "Not an acknowledgement";
            foreach (var (name, offset) in new[] { ("Original <OCE>", 0), ("Later notification roster", 1) })
                db.PushDeliveries.Add(new PushDelivery
                {
                    IncidentId = id, CreatedAtUtc = incident.ReceivedAtUtc.AddMinutes(offset),
                    OnCallEmail = new OnCallEmailSnapshot
                    {
                        GroupId = Guid.NewGuid(), GroupName = "Original team",
                        NotificationAtUtc = incident.ReceivedAtUtc,
                        Recipients = [new OnCallEmailRecipient { UserId = "original-oce", DisplayName = name }]
                    }
                });
            await db.SaveChangesAsync();
        }
        static string Cell(string html, string field, Guid incidentId)
        {
            var match = Regex.Match(html, $"<td[^>]*data-{field}=\"{incidentId}\"[^>]*>(.*?)</td>", RegexOptions.Singleline);
            Assert.IsTrue(match.Success);
            return WebUtility.HtmlDecode(Regex.Replace(match.Groups[1].Value, "<[^>]*>", string.Empty)).Trim();
        }
        var page = await Http.GetStringAsync("/Incidents");
        Assert.Contains("Owner (last ACK)", WebUtility.HtmlDecode(page));
        Assert.Contains("Original on-call OCE", WebUtility.HtmlDecode(page));
        Assert.AreEqual(string.Empty, Cell(page, "incident-owner", id));
        Assert.AreEqual("Original <OCE>", Cell(page, "incident-oce", id));
        Assert.DoesNotContain("<OCE>", page);
        Assert.DoesNotContain("Later notification roster", page);
        Assert.AreEqual("Not recorded", Cell(page, "incident-oce", incidents[1].Id));
        var details = $"/Incidents/Details/{id}";
        AssertRedirect(await PostForm("/Incidents/Acknowledge", await IncidentForm(id), details), details);
        foreach (var list in new[] { "/Incidents", "/Incidents/Mine" })
        {
            page = await Http.GetStringAsync(list);
            Assert.AreEqual(ownerName, Cell(page, "incident-owner", id));
            Assert.AreEqual("Original <OCE>", Cell(page, "incident-oce", id));
        }
        var (nextOwnerEmail, _) = await RegisterAndLoginAsync();
        string nextOwnerName;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.SingleAsync(item => item.Email == nextOwnerEmail);
            nextOwnerName = user.DisplayName;
            (await db.SourceApplications.SingleAsync(item => item.Id == incidents[0].ApplicationId)).OwnerId = user.Id;
            await db.SaveChangesAsync();
        }
        AssertRedirect(await PostForm("/Incidents/Acknowledge", await IncidentForm(id), details), details);
        foreach (var list in new[] { "/Incidents", "/Incidents/Mine" })
        {
            page = await Http.GetStringAsync(list);
            Assert.AreEqual(nextOwnerName, Cell(page, "incident-owner", id));
            Assert.AreEqual("Original <OCE>", Cell(page, "incident-oce", id));
        }
        using var finalScope = Server!.Services.CreateScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var saved = await finalDb.Incidents.SingleAsync(item => item.Id == id);
        Assert.AreEqual(state, saved.Status);
        Assert.IsTrue(saved.IsAcknowledged);
    }

    [TestMethod]
    public async Task MyIncidentsUsesCurrentOwnerAndApplicationAccessAndPreservesScopeAcrossPages()
    {
        var incidents = await SeedIncidentFilters();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var userId = (await db.Users.SingleAsync(user => user.Email == "admin@default.com")).Id;
            var inaccessible = new SourceApplication { Name = "Private application" };
            for (var index = 0; index < 22; index++)
                db.Incidents.Add(new Incident
                {
                    ApplicationId = incidents[0].ApplicationId, Title = "Owned needle " + index,
                    OwnerId = userId, Level = "sev1", ReceivedAtUtc = incidents[0].ReceivedAtUtc.AddMinutes(index)
                });
            db.Incidents.Add(new Incident { Application = inaccessible, Title = "Hidden owned needle", OwnerId = userId });
            db.Incidents.Add(new Incident { ApplicationId = incidents[0].ApplicationId, Title = "Unassigned needle" });
            await db.SaveChangesAsync();
        }
        var query = $"applicationId={incidents[0].ApplicationId}&keyword=needle&level=sev1&acknowledged=false&fromDate=2026-09-08&toDate=2026-09-08";
        var html = await Http.GetStringAsync("/Incidents/Mine?" + query);
        Assert.Contains("My incidents", html);
        Assert.AreEqual(20, AlertIncidentIds(html).Length);
        Assert.DoesNotContain("Hidden owned needle", html);
        Assert.DoesNotContain("Unassigned needle", html);
        var next = WebUtility.HtmlDecode(Regex.Match(html, "href=\"([^\"]+)\"[^>]*>Next page</a>").Groups[1].Value);
        Assert.Contains("/Incidents/Mine", next);
        var parameters = QueryHelpers.ParseQuery(new Uri(Http.BaseAddress!, next).Query);
        foreach (var parameter in QueryHelpers.ParseQuery("?" + query))
            Assert.AreEqual(parameter.Value.ToString(), parameters[parameter.Key].ToString());
        Assert.AreEqual(2, AlertIncidentIds(await Http.GetStringAsync(next)).Length);
        var dashboard = await Http.GetStringAsync("/Dashboard");
        Assert.Contains("id=\"my-incidents-card\"", dashboard);
        Assert.Contains("data-my-active-count=\"22\"", dashboard);
        Assert.Contains("href=\"/Incidents/Mine\"", dashboard);
    }

    [TestMethod]
    public async Task MyIncidentsUpdatesAfterOwnershipChangesAndSupportsResolvedFilter()
    {
        var incidents = await SeedIncidentFilters();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var userId = (await db.Users.SingleAsync(user => user.Email == "admin@default.com")).Id;
            var item = await db.Incidents.SingleAsync(incident => incident.Id == incidents[0].Id);
            item.OwnerId = userId;
            item.Status = Incident.Resolved;
            await db.SaveChangesAsync();
        }
        CollectionAssert.AreEqual(new[] { incidents[0].Id }, AlertIncidentIds(await Http.GetStringAsync("/Incidents/Mine?status=resolved")));
        Assert.Contains("data-my-active-count=\"0\"", await Http.GetStringAsync("/Dashboard"));
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            (await db.Incidents.SingleAsync(incident => incident.Id == incidents[0].Id)).OwnerId = null;
            await db.SaveChangesAsync();
        }
        Assert.AreEqual(0, AlertIncidentIds(await Http.GetStringAsync("/Incidents/Mine")).Length);
    }

    [TestMethod]
    public async Task AlertMessagesSupportCombinedFiltersWithInclusiveDatesAndLiteralKeywords()
    {
        var messages = await SeedIncidentFilters();
        var url = $"/Incidents?keyword=NeEdLe&applicationId={messages[0].ApplicationId}&level=sev1" +
            "&fromDate=2026-09-08&toDate=2026-09-08";
        CollectionAssert.AreEquivalent(new[] { messages[0].Id, messages[1].Id }, AlertIncidentIds(await Http.GetStringAsync(url)));
        CollectionAssert.AreEqual(new[] { messages[1].Id }, AlertIncidentIds(await Http.GetStringAsync(
            "/Incidents?keyword=" + Uri.EscapeDataString("50%_"))));
        var escaped = await Http.GetStringAsync("/Incidents?keyword=" + Uri.EscapeDataString("<script>"));
        CollectionAssert.AreEqual(new[] { messages[1].Id }, AlertIncidentIds(escaped));
        Assert.Contains("&lt;script&gt;", escaped);
        Assert.DoesNotContain("value=\"<script>\"", escaped);
        Assert.AreEqual(6, AlertIncidentIds(await Http.GetStringAsync("/Incidents?toDate=9999-12-31")).Length);
    }

    [TestMethod]
    [DataRow("sev1")]
    [DataRow("lte-sev3")]
    public async Task AlertMessageFiltersRenderControlsAndPersistThroughPagination(string level)
    {
        var messages = await SeedIncidentFilters();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            for (var index = 0; index < 20; index++)
            {
                db.Incidents.Add(new Incident
                {
                    ApplicationId = messages[0].ApplicationId, ReportId = Guid.NewGuid(), Title = "Needle page " + index,
                    Level = "sev1", ReceivedAtUtc = messages[0].ReceivedAtUtc.AddMinutes(index + 1)
                });
            }
            await db.SaveChangesAsync();
        }

        var query = $"keyword=needle&applicationId={messages[0].ApplicationId}&level={level}&fromDate=2026-09-08&toDate=2026-09-08";
        var html = await Http.GetStringAsync("/Incidents?" + query);
        Assert.Contains("id=\"incident-keyword\"", html);
        Assert.Contains("id=\"incident-from-date\"", html);
        Assert.Contains("id=\"incident-to-date\"", html);
        Assert.Contains("id=\"incident-sort\"", html);
        Assert.AreEqual(20, AlertIncidentIds(html).Length);
        var next = WebUtility.HtmlDecode(Regex.Match(html, "href=\"([^\"]+)\"[^>]*>Next page</a>").Groups[1].Value);
        Assert.IsFalse(string.IsNullOrEmpty(next));
        var parameters = QueryHelpers.ParseQuery(new Uri(Http.BaseAddress!, next).Query);
        foreach (var parameter in QueryHelpers.ParseQuery("?" + query))
            Assert.AreEqual(parameter.Value.ToString(), parameters[parameter.Key].ToString());
        Assert.AreEqual("2", parameters["page"].ToString());
        Assert.AreEqual(2, AlertIncidentIds(await Http.GetStringAsync(next)).Length);
    }

    [TestMethod]
    public async Task IncidentListDefaultsToOccurredAtDescRegardlessOfStatusAndSupportsAllSortModes()
    {
        await LoginAsAdmin();
        Incident incA, incB, incC, incD;
        var baseTime = new DateTime(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var ownerId = (await db.Users.SingleAsync(user => user.Email == "admin@default.com")).Id;
            var app = new SourceApplication { Name = "Sort test app", OwnerId = ownerId };
            incA = new Incident
            {
                Application = app, Title = "Resolved newest occurred", Level = "sev2", Status = Incident.Resolved,
                OwnerId = ownerId,
                OccurredAtUtc = baseTime.AddMinutes(40), ReceivedAtUtc = baseTime.AddMinutes(45),
                AcknowledgedAtUtc = baseTime.AddMinutes(46), ResolvedAtUtc = baseTime.AddMinutes(60)
            };
            incB = new Incident
            {
                Application = app, Title = "New delayed report", Level = "sev3", Status = Incident.New,
                OwnerId = ownerId,
                OccurredAtUtc = baseTime.AddMinutes(10), ReceivedAtUtc = baseTime.AddMinutes(70)
            };
            incC = new Incident
            {
                Application = app, Title = "Mitigated sev0", Level = "sev0", Status = Incident.Mitigated,
                OwnerId = ownerId,
                OccurredAtUtc = baseTime.AddMinutes(20), ReceivedAtUtc = baseTime.AddMinutes(22),
                AcknowledgedAtUtc = baseTime.AddMinutes(48)
            };
            incD = new Incident
            {
                Application = app, Title = "Resolved latest ack and resolve", Level = "sev1", Status = Incident.Resolved,
                OwnerId = ownerId,
                OccurredAtUtc = baseTime.AddMinutes(30), ReceivedAtUtc = baseTime.AddMinutes(50),
                AcknowledgedAtUtc = baseTime.AddMinutes(58), ResolvedAtUtc = baseTime.AddMinutes(65)
            };
            db.Incidents.AddRange(incA, incB, incC, incD);
            await db.SaveChangesAsync();
        }

        static string TimeCell(string html, Guid incidentId)
        {
            var match = Regex.Match(html, $"<td[^>]*data-incident-time=\"{incidentId}\"[^>]*>(.*?)</td>", RegexOptions.Singleline);
            Assert.IsTrue(match.Success, $"Missing time cell for {incidentId}");
            return match.Groups[1].Value;
        }

        // Default sort: strictly OccurredAtUtc DESC even across Resolved/Mitigated/New statuses
        var defaultHtml = await Http.GetStringAsync("/Incidents");
        CollectionAssert.AreEqual(new[] { incA.Id, incD.Id, incC.Id, incB.Id }, AlertIncidentIds(defaultHtml));
        Assert.Contains("id=\"incident-sort\"", defaultHtml);
        Assert.IsTrue(Regex.IsMatch(defaultHtml, "<option value=\"occurred-desc\" selected(?:=\"selected\")?>"));
        Assert.Contains("Occurred at", defaultHtml);
        Assert.DoesNotContain("Reset Filters", defaultHtml);
        Assert.Contains($"data-utc-time=\"{incA.OccurredAtUtc.ToHtmlDateTime()}\"", TimeCell(defaultHtml, incA.Id));
        Assert.Contains($"Received: <span data-utc-time=\"{incA.ReceivedAtUtc.ToHtmlDateTime()}\">", TimeCell(defaultHtml, incA.Id));

        // /Incidents/Mine also defaults to OccurredAtUtc DESC
        var mineHtml = await Http.GetStringAsync("/Incidents/Mine");
        CollectionAssert.AreEqual(new[] { incA.Id, incD.Id, incC.Id, incB.Id }, AlertIncidentIds(mineHtml));

        // All 6 sort modes produce their exact distinct orders and matching time headers
        var expectedOrders = new (string Sort, Guid[] Order, string Header)[]
        {
            (IncidentSortOptions.OccurredDesc, [incA.Id, incD.Id, incC.Id, incB.Id], "Occurred at"),
            (IncidentSortOptions.ReceivedDesc, [incB.Id, incD.Id, incA.Id, incC.Id], "Received at"),
            (IncidentSortOptions.SeverityDesc, [incC.Id, incD.Id, incA.Id, incB.Id], "Occurred at"),
            (IncidentSortOptions.AckedDesc, [incD.Id, incC.Id, incA.Id, incB.Id], "Acknowledged at"),
            (IncidentSortOptions.ResolvedDesc, [incD.Id, incA.Id, incC.Id, incB.Id], "Resolved at"),
            (IncidentSortOptions.ActiveFirst, [incC.Id, incB.Id, incA.Id, incD.Id], "Occurred at")
        };

        foreach (var (sort, expected, header) in expectedOrders)
        {
            var html = await Http.GetStringAsync("/Incidents?sort=" + sort);
            CollectionAssert.AreEqual(expected, AlertIncidentIds(html), sort);
            Assert.IsTrue(Regex.IsMatch(html, $"<option value=\"{sort}\" selected(?:=\"selected\")?>"), sort);
            Assert.Contains(header, html, sort);
            if (sort != IncidentSortOptions.OccurredDesc)
                Assert.Contains("Reset Filters", html, sort);
        }

        // AckedDesc & ResolvedDesc display primary acked/resolved timestamps or placeholder, plus Occurred sub-line
        var ackedHtml = await Http.GetStringAsync("/Incidents?sort=" + IncidentSortOptions.AckedDesc);
        Assert.Contains($"data-utc-time=\"{incD.AcknowledgedAtUtc!.Value.ToHtmlDateTime()}\"", TimeCell(ackedHtml, incD.Id));
        Assert.Contains("—", TimeCell(ackedHtml, incB.Id));
        Assert.Contains($"Occurred: <span data-utc-time=\"{incB.OccurredAtUtc.ToHtmlDateTime()}\">", TimeCell(ackedHtml, incB.Id));

        var resolvedHtml = await Http.GetStringAsync("/Incidents?sort=" + IncidentSortOptions.ResolvedDesc);
        Assert.Contains($"data-utc-time=\"{incD.ResolvedAtUtc!.Value.ToHtmlDateTime()}\"", TimeCell(resolvedHtml, incD.Id));
        Assert.Contains("—", TimeCell(resolvedHtml, incC.Id));

        // ReceivedDesc shows ReceivedAtUtc primary + Occurred sub-line
        var receivedHtml = await Http.GetStringAsync("/Incidents?sort=" + IncidentSortOptions.ReceivedDesc);
        Assert.Contains($"data-utc-time=\"{incB.ReceivedAtUtc.ToHtmlDateTime()}\"", TimeCell(receivedHtml, incB.Id));
        Assert.Contains($"Occurred: <span data-utc-time=\"{incB.OccurredAtUtc.ToHtmlDateTime()}\">", TimeCell(receivedHtml, incB.Id));
    }

    [TestMethod]
    public async Task IncidentSortPersistsThroughPaginationAndWorksOnMine()
    {
        await LoginAsAdmin();
        Guid appId;
        var baseTime = new DateTime(2026, 9, 11, 0, 0, 0, DateTimeKind.Utc);
        var ids = new List<Guid>();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var ownerId = (await db.Users.SingleAsync(user => user.Email == "admin@default.com")).Id;
            var app = new SourceApplication { Name = "Paged sort app", OwnerId = ownerId };
            for (var index = 0; index < 22; index++)
            {
                var item = new Incident
                {
                    Application = app, Title = $"Paged {index:D2}", Level = "sev2", OwnerId = ownerId,
                    OccurredAtUtc = baseTime.AddMinutes(index),
                    ReceivedAtUtc = baseTime.AddMinutes(100 - index)
                };
                ids.Add(item.Id);
                db.Incidents.Add(item);
            }
            await db.SaveChangesAsync();
            appId = app.Id;
        }

        // With received-desc, index 0 (ReceivedAtUtc +100) comes first and index 20,21 (ReceivedAtUtc +80,+79) land on page 2.
        var page1 = await Http.GetStringAsync($"/Incidents/Mine?applicationId={appId}&sort=received-desc");
        CollectionAssert.AreEqual(ids.Take(20).ToArray(), AlertIncidentIds(page1));
        var next = WebUtility.HtmlDecode(Regex.Match(page1, "href=\"([^\"]+)\"[^>]*>Next page</a>").Groups[1].Value);
        Assert.Contains("/Incidents/Mine", next);
        var parameters = QueryHelpers.ParseQuery(new Uri(Http.BaseAddress!, next).Query);
        Assert.AreEqual("received-desc", parameters["sort"].ToString());
        Assert.AreEqual("2", parameters["page"].ToString());
        CollectionAssert.AreEqual(ids.Skip(20).ToArray(), AlertIncidentIds(await Http.GetStringAsync(next)));
    }

    [TestMethod]
    [DataRow("sev0", 0, 0)]
    [DataRow("sev1", 1, 1)]
    [DataRow("sev2", 2, 2)]
    [DataRow("sev3", 3, 3)]
    [DataRow("sev4", 4, 4)]
    [DataRow("lte-sev1", 0, 1)]
    [DataRow("lte-sev2", 0, 2)]
    [DataRow("lte-sev3", 0, 3)]
    [DataRow("lte-sev4", 0, 4)]
    public async Task SeverityFiltersIncludeExactlyTheRequestedLevels(string level, int first, int last)
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var application = new SourceApplication
        {
            OwnerId = db.Users.Single(user => user.Email == "admin@default.com").Id,
            Name = "Severity filter application"
        };
        var incidents = Enumerable.Range(0, 5).Select(index => new Incident
        {
            Application = application, ReportId = Guid.NewGuid(), Title = "Severity " + index,
            Level = "sev" + index
        }).ToArray();
        db.Incidents.AddRange(incidents);
        db.Incidents.Add(new Incident
        {
            Application = new SourceApplication { Name = "Unshared application" },
            ReportId = Guid.NewGuid(), Title = "Private critical incident", Level = "sev0"
        });
        await db.SaveChangesAsync();

        var html = await Http.GetStringAsync("/Incidents?level=" + level);
        CollectionAssert.AreEquivalent(incidents.Skip(first).Take(last - first + 1).Select(incident => incident.Id).ToArray(),
            AlertIncidentIds(html));
        Assert.IsTrue(Regex.IsMatch(html, "<option value=\"" + level + "\" selected(?:=\"selected\")?>"));
    }

    [TestMethod]
    [DataRow("keyword=" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [DataRow("fromDate=invalid")]
    [DataRow("fromDate=2026-09-09&toDate=2026-09-08")]
    [DataRow("applicationId=invalid")]
    [DataRow("level=sev5")]
    [DataRow("level=lte-sev5")]
    [DataRow("level=gt-sev3")]
    [DataRow("sort=invalid")]
    public async Task AlertMessageInvalidFiltersShowValidationInsteadOfUnfilteredResults(string query)
    {
        await SeedIncidentFilters();
        var response = await Http.GetAsync("/Incidents?" + query);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("validation-summary-errors", html);
        Assert.AreEqual(0, AlertIncidentIds(html).Length);
    }
}
