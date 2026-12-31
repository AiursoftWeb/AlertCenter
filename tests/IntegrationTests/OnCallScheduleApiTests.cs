using System.Globalization;
using System.Net;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.Models;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.AlertCenter.Tests.IntegrationTests;

[TestClass]
public class OnCallScheduleApiTests : TestBase
{
    private async Task<Guid> SeedGroup(bool withTemplate = true)
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var users = Enumerable.Range(0, 4).Select(index => new User { UserName = $"api-staff-{index}", DisplayName = $"Staff {index}" }).ToArray();
        db.Users.AddRange(users);
        var today = DateTime.UtcNow.Date;
        var monday = today.AddDays(-((int)today.DayOfWeek + 6) % 7);
        var group = new OnCallGroup
        {
            Name = "API team", Rule = withTemplate ? new OnCallRule { Name = "Three shifts" } : null,
            AnchorUtc = monday,
            Members = users.Select((user, index) => new OnCallGroupMember { UserId = user.Id, RotationOrder = index }).ToList()
        };
        db.OnCallGroups.Add(group);
        await db.SaveChangesAsync();
        return group.Id;
    }

    private async Task<HttpResponseMessage> Save(string action, SaveOnCallScheduleRequest payload, string? tokenPath = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/OnCall/{action}");
        message.Content = JsonContent.Create(payload);
        message.Headers.Add("RequestVerificationToken", await GetAntiCsrfToken(tokenPath ?? $"/OnCall/ScheduleDetails/{payload.GroupId}"));
        return await Http.SendAsync(message);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OrdinaryUserScheduleDetailsRejectsUnboundedRangesQuicklyAndAllowsOneWeek(bool local)
    {
        await RegisterAndLoginAsync();
        var id = await SeedGroup(false);
        var denied = await Http.GetAsync($"/OnCall/GetSchedule?id={id}");
        Assert.IsTrue(denied.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Found);
        var now = DateTime.UtcNow;
        var ranges = new (DateTime Start, DateTime? End)[]
        {
            (new DateTime(2, 1, 1), new DateTime(9990, 1, 1)),
            (now.AddYears(-11), now.AddYears(-11).AddDays(7)),
            (now.AddYears(11), null),
            (DateTime.MinValue, null),
            (DateTime.MaxValue, null),
            (now.AddYears(10).AddDays(-1), null),
            (now, now.AddDays(93))
        };
        string Query(DateTime start, DateTime? end) => local
            ? $"startLocal={start:yyyy-MM-ddTHH:mm}" + (end.HasValue ? $"&endLocal={end:yyyy-MM-ddTHH:mm}" : "")
            : $"startUtc={Uri.EscapeDataString(start.ToString("O", CultureInfo.InvariantCulture))}" + (end.HasValue ? $"&endUtc={Uri.EscapeDataString(end.Value.ToString("O", CultureInfo.InvariantCulture))}" : "");
        foreach (var (start, end) in ranges)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var response = await Http.GetAsync($"/OnCall/ScheduleDetails/{id}?{Query(start, end)}", timeout.Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("The schedule range must not exceed 92 days and must be within 10 years of now.",
                await response.Content.ReadAsStringAsync(timeout.Token));
            Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5));
        }
        foreach (var end in new DateTime?[] { null, now.AddDays(7) })
            Assert.AreEqual(HttpStatusCode.OK, (await Http.GetAsync($"/OnCall/ScheduleDetails/{id}?{Query(now, end)}")).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GetScheduleRejectsUnboundedAndOutOfWindowRanges(bool local)
    {
        await LoginAsAdmin();
        var id = await SeedGroup(false);
        var ranges = local
            ? new[] { "startLocal=0002-01-01T00:00&endLocal=9990-01-01T00:00", "startLocal=9999-12-31T23:59", "startLocal=0001-01-01T00:00" }
            : new[] { "startUtc=0002-01-01&endUtc=9990-01-01", "startUtc=9999-12-31", "startUtc=0001-01-01" };
        foreach (var query in ranges)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await Http.GetAsync($"/OnCall/GetSchedule?id={id}&{query}", timeout.Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(timeout.Token);
            Assert.AreEqual("The schedule range must not exceed 92 days and must be within 10 years of now.", result.GetProperty("errors")[0].GetString());
        }
    }

    [TestMethod]
    [DataRow("SaveSchedule")]
    [DataRow("PreviewSchedule")]
    [DataRow("GenerateSchedule")]
    [DataRow("PreviewSchedule?generate=true")]
    [DataRow("PreviewSchedule?clear=true")]
    public async Task ScheduleWriteEndpointsRejectOver92DaysAndAcceptExactly92Days(string action)
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var group = await db.OnCallGroups.SingleAsync(item => item.Id == id);
        var start = DateTime.UtcNow.Date;
        var request = new SaveOnCallScheduleRequest
        {
            GroupId = id, Version = group.ScheduleVersion, StartUtc = start, EndUtc = start.AddDays(92).AddTicks(1),
            ClearRanges = action.EndsWith("clear=true", StringComparison.Ordinal)
                ? [new() { StartUtc = start, EndUtc = start.AddDays(1) }] : []
        };
        var rejected = await Save(action, request);
        Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
        var errors = await rejected.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.AreEqual("The schedule range must not exceed 92 days and must be within 10 years of now.", errors.GetProperty("errors")[0].GetString());
        Assert.AreEqual(0, await db.OnCallShifts.CountAsync(shift => shift.GroupId == id));
        request.EndUtc = start.AddDays(92);
        Assert.AreEqual(HttpStatusCode.OK, (await Save(action, request)).StatusCode);
    }

    [TestMethod]
    public async Task LegacyOverlapsRemainLoadableAndPreviewableUntilRepairedBeforeSaving()
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        var start = DateTime.UtcNow.AddDays(2).Date;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var userId = await db.OnCallGroupMembers.Where(member => member.GroupId == id).Select(member => member.UserId).FirstAsync();
            db.OnCallShifts.AddRange(new OnCallShift { GroupId = id, StartsAtUtc = start, EndsAtUtc = start.AddHours(2), Members = [new() { UserId = userId }] },
                new OnCallShift { GroupId = id, StartsAtUtc = start.AddHours(1), EndsAtUtc = start.AddHours(3), Members = [new() { UserId = userId }] });
            await db.SaveChangesAsync();
        }
        var path = $"/OnCall/GetSchedule?id={id}&startUtc={Uri.EscapeDataString(start.ToString("O", CultureInfo.InvariantCulture))}&endUtc={Uri.EscapeDataString(start.AddDays(1).ToString("O", CultureInfo.InvariantCulture))}";
        var loaded = await Http.GetFromJsonAsync<System.Text.Json.JsonElement>(path);
        Assert.IsTrue(loaded.GetProperty("saved").GetBoolean());
        Assert.AreEqual(2, loaded.GetProperty("slots").GetArrayLength());
        Assert.IsTrue(loaded.GetProperty("warnings").EnumerateArray().Any(warning => warning.GetString()!.Contains("Cannot save overlapping")));
        var request = System.Text.Json.JsonSerializer.Deserialize<SaveOnCallScheduleRequest>(loaded, System.Text.Json.JsonSerializerOptions.Web)!;
        var preview = await Save("PreviewSchedule", request);
        Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode);
        var draft = await preview.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.AreEqual(2, draft.GetProperty("slots").GetArrayLength());
        Assert.AreEqual(1, draft.GetProperty("errors").GetArrayLength());
        Assert.Contains("Staff ", draft.GetProperty("errors")[0].GetString()!);
        Assert.AreEqual(start.AddHours(2), draft.GetProperty("slots")[0].GetProperty("endsAtUtc").GetDateTime());
        Assert.IsTrue(draft.GetProperty("timelineWarnings").EnumerateArray().Any(warning => warning.GetProperty("message").GetString()!.Contains("Cannot save overlapping")));
        var rejected = await Save("SaveSchedule", request);
        Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
        var errors = await rejected.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Contains("Staff ", errors.GetProperty("errors")[0].GetString()!);
        request.Slots[0].EndsAtUtc = request.Slots[1].StartsAtUtc;
        var repaired = await Save("PreviewSchedule", request);
        Assert.AreEqual(HttpStatusCode.OK, repaired.StatusCode);
        Assert.AreEqual(0, (await repaired.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("errors").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.OK, (await Save("SaveSchedule", request)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EmptyRangeSuggestionStartsAtAnchorWithoutChangingRetainedNeighbour(bool weekly)
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        var start = new DateTime(2026, 11, 21, 0, 17, 0, DateTimeKind.Utc);
        var end = start.AddMinutes(37);
        var alignedEnd = weekly ? start.Date.AddDays(2).AddHours(22) : start.Date.AddHours(8);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.Include(item => item.Rule).Include(item => item.Members).SingleAsync(item => item.Id == id);
            if (weekly)
            {
                group.Rule!.HandoverPoints = OnCallScheduleGeneratorTests.WeeklyRule().HandoverPoints;
                db.AddRange(group.Rule.HandoverPoints);
            }
            group.AnchorUtc = start.Date;
            db.OnCallShifts.Add(new() { GroupId = id, StartsAtUtc = end, EndsAtUtc = end.AddDays(7),
                Members = group.Members.Select(member => new OnCallShiftMember { UserId = member.UserId }).ToList() });
            await db.SaveChangesAsync();
        }
        var path = $"/OnCall/GetSchedule?id={id}&startUtc={Uri.EscapeDataString(start.ToString("O", CultureInfo.InvariantCulture))}&endUtc={Uri.EscapeDataString(end.ToString("O", CultureInfo.InvariantCulture))}";
        var request = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>(path))!;
        Assert.AreEqual(1, request.Slots.Count);
        Assert.AreEqual(start.Date, request.Slots[0].StartsAtUtc);
        Assert.AreEqual(alignedEnd, request.Slots[0].EndsAtUtc);
        var neighbour = (await ReadPersistedSlots(id)).Single();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Save("SaveSchedule", request)).StatusCode);
        var saved = await ReadPersistedSlots(id);
        Assert.AreEqual(neighbour.Id, saved.Single().Id);
        CollectionAssert.AreEqual(SlotDetails([neighbour]), SlotDetails(saved));
    }

    [TestMethod]
    [DataRow(false, 0, 7)]
    [DataRow(true, 0, 7)]
    [DataRow(false, 1, 7)]
    [DataRow(false, 1, 75)]
    public async Task FixedTemplateSnapCandidatesSupportEmptyDraftsAndSavedTimingWithBoundedCounts(bool saved, int shiftMinutes, int days)
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        var start = new DateTime(2030, 3, 9, 4, 17, 0, DateTimeKind.Utc);
        var end = start.AddDays(days);
        var origin = saved ? start.AddMinutes(71).AddSeconds(13) : start;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.Include(item => item.Rule).Include(item => item.Members).SingleAsync(item => item.Id == id);
            db.OnCallGroupMembers.RemoveRange(group.Members);
            group.TimeZoneId = "America/New_York";
            group.AnchorUtc = start.AddDays(-3).AddHours(2);
            group.Rule!.ShiftMinutes = shiftMinutes == 0 ? null : shiftMinutes;
            if (saved)
            {
                db.OnCallShifts.AddRange(
                    new OnCallShift { GroupId = id, StartsAtUtc = origin.AddHours(-8), EndsAtUtc = origin, Source = OnCallShiftSource.Generated },
                    new OnCallShift { GroupId = id, StartsAtUtc = start.AddDays(2), EndsAtUtc = start.AddDays(2).AddHours(3), Source = OnCallShiftSource.Manual });
            }
            await db.SaveChangesAsync();
        }

        var html = await Http.GetStringAsync($"/OnCall/ScheduleDetails/{id}?startUtc={Uri.EscapeDataString(start.ToString("O", CultureInfo.InvariantCulture))}&endUtc={Uri.EscapeDataString(end.ToString("O", CultureInfo.InvariantCulture))}");
        string Attribute(string name) => WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(html, $"data-{name}=\"([^\"]*)\"").Groups[1].Value);
        var handovers = System.Text.Json.JsonSerializer.Deserialize<DateTime[]>(Attribute("handovers"))!;
        var duration = TimeSpan.FromMinutes(shiftMinutes == 0 ? 480 : shiftMinutes);
        var lower = start.AddHours(-36);
        var upper = end.AddHours(36);
        var first = origin;
        while (first - duration >= lower) first -= duration;
        var expectedCount = Math.Min(100000, (int)((upper - first).Ticks / duration.Ticks) + 1);
        Assert.AreEqual(expectedCount, handovers.Length);
        Assert.AreEqual(first, handovers[0]);
        Assert.IsTrue(handovers.All(time => time.Kind == DateTimeKind.Utc && time >= lower && time <= upper));
        Assert.IsTrue(handovers.Zip(handovers.Skip(1)).All(pair => pair.Second - pair.First == duration));
        if (!saved)
        {
            using var slots = System.Text.Json.JsonDocument.Parse(Attribute("slots"));
            Assert.AreEqual(0, slots.RootElement.GetArrayLength());
        }
    }

    [TestMethod]
    public async Task ClearPreviewUsesTeamTimeAndSaveAtomicallyDisablesExtensionWithVersionCheck()
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        var now = DateTime.UtcNow;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.SingleAsync(item => item.Id == id);
            group.TimeZoneId = "Asia/Shanghai";
            group.AutoExtend = true;
            db.OnCallShifts.Add(new() { GroupId = id, StartsAtUtc = now.AddDays(1), EndsAtUtc = now.AddDays(2), Source = OnCallShiftSource.Generated });
            await db.SaveChangesAsync();
        }
        var path = $"/OnCall/GetSchedule?id={id}&startUtc={Uri.EscapeDataString(now.ToString("O", CultureInfo.InvariantCulture))}&endUtc={Uri.EscapeDataString(now.AddDays(3).ToString("O", CultureInfo.InvariantCulture))}";
        var metadata = await Http.GetFromJsonAsync<System.Text.Json.JsonElement>(path);
        Assert.IsTrue(metadata.GetProperty("autoExtend").GetBoolean());
        Assert.AreEqual(now.AddDays(2), metadata.GetProperty("lastShiftEndUtc").GetDateTime());
        Assert.AreEqual(1, metadata.GetProperty("slots")[0].GetProperty("source").GetInt32());
        var request = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>(path))!;
        request.ClearRanges = [new() { StartUtc = now, EndUtc = now.AddDays(3), AutoExtendAction = "disable" }];
        var preview = await Save("PreviewSchedule?clear=true", request);
        Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode);
        var responseJson = await preview.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.IsTrue(responseJson.GetProperty("clearRanges")[0].TryGetProperty("clearedAtUtc", out _));
        Assert.IsTrue(responseJson.GetProperty("clearRanges")[0].TryGetProperty("startUtc", out _));
        var result = System.Text.Json.JsonSerializer.Deserialize<SaveOnCallScheduleRequest>(responseJson,
            System.Text.Json.JsonSerializerOptions.Web)!;
        Assert.AreEqual(0, result.Slots.Count);
        Assert.IsNotNull(result.ClearRanges.Single().ClearedAtUtc);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.AreEqual(1, await db.OnCallShifts.CountAsync(shift => shift.GroupId == id));
            Assert.IsTrue((await db.OnCallGroups.SingleAsync(group => group.Id == id)).AutoExtend);
        }
        request.Slots = result.Slots;
        request.ClearRanges = result.ClearRanges;
        Assert.AreEqual(HttpStatusCode.OK, (await Save("SaveSchedule", request)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Save("SaveSchedule", request)).StatusCode);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.AreEqual(0, await db.OnCallShifts.CountAsync(shift => shift.GroupId == id));
            Assert.IsFalse((await db.OnCallGroups.SingleAsync(group => group.Id == id)).AutoExtend);
        }
        await RegisterAndLoginAsync();
        Assert.DoesNotContain("id=\"oncall-clear-schedule\"", await Http.GetStringAsync($"/OnCall/ScheduleDetails/{id}"));
        var forbidden = await Save("PreviewSchedule?clear=true", request, "/Manage/ChangePassword");
        Assert.IsTrue(forbidden.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Found);
    }

    [TestMethod]
    public async Task AtomicMultiweekApiSavesWarningsAndRejectsConflictsMalformedWeeksAndStaleVersions()
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        DateTime anchor;
        Guid version;
        string[] users;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.Include(item => item.Rule).Include(item => item.Members).SingleAsync(item => item.Id == id);
            group.Rule!.MinimumStaff = 2;
            group.Rule.TargetStaff = 2;
            group.MinimumShiftStaff = 2;
            group.MinimumRestHours = 16;
            await db.SaveChangesAsync();
            anchor = DateTime.SpecifyKind(group.AnchorUtc, DateTimeKind.Utc);
            version = group.ScheduleVersion;
            users = group.Members.OrderBy(member => member.RotationOrder).Select(member => member.UserId).ToArray();
        }
        List<OnCallSlotRequest> Slots(DateTime start) => Enumerable.Range(0, 21).Select(index => new OnCallSlotRequest
        {
            StartsAtUtc = start.AddHours(index * 8), UserIds = [users[index % 3]]
        }).ToList();
        var payload = new SaveOnCallScheduleRequest
        {
            GroupId = id, Version = version, StartUtc = anchor.AddDays(7), Slots = Slots(anchor.AddDays(7)),
            AdjacentWeeks =
            [
                new() { StartUtc = anchor, Slots = Slots(anchor) },
                new() { StartUtc = anchor.AddDays(14), Slots = Slots(anchor.AddDays(14)) }
            ]
        };

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Save("GenerateSchedule", payload)).StatusCode);
        var response = await Save("SaveSchedule", payload);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.IsTrue(result.GetProperty("warnings").GetArrayLength() > 0);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Save("SaveSchedule", payload)).StatusCode);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            payload.Version = (await db.OnCallGroups.SingleAsync(item => item.Id == id)).ScheduleVersion;
            Assert.AreNotEqual(version, payload.Version);
            Assert.AreEqual(63, await db.OnCallShifts.CountAsync(shift => shift.GroupId == id));
            Assert.AreEqual(63, await db.OnCallShiftMembers.CountAsync(member => member.Shift.GroupId == id));
        }
        payload.Slots[5].UserIds = [users[3]];
        payload.AdjacentWeeks[0].Slots[^1].UserIds = [users[0]];
        response = await Save("SaveSchedule", payload);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        result = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.IsTrue(result.GetProperty("warnings").EnumerateArray().Any(error => error.GetString()!.Contains("insufficient rest")));
        payload.Version = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}"))!.Version;
        payload.AdjacentWeeks[0].Slots[^1].UserIds = [users[2]];
        payload.AdjacentWeeks[1].StartUtc = payload.AdjacentWeeks[0].StartUtc;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Save("SaveSchedule", payload)).StatusCode);
        payload.AdjacentWeeks = null!;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Save("SaveSchedule", payload)).StatusCode);
        payload.AdjacentWeeks = [null!];
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Save("SaveSchedule", payload)).StatusCode);
        using var checkScope = Server!.Services.CreateScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        Assert.AreEqual(payload.Version, (await checkDb.OnCallGroups.SingleAsync(item => item.Id == id)).ScheduleVersion);
        Assert.AreEqual(63, await checkDb.OnCallShifts.CountAsync(shift => shift.GroupId == id));
        Assert.AreEqual(63, await checkDb.OnCallShiftMembers.CountAsync(member => member.Shift.GroupId == id));
        Assert.IsTrue(await checkDb.OnCallShiftMembers.AnyAsync(member => member.Shift.GroupId == id && member.UserId == users[3]));
    }

    [TestMethod]
    public async Task AdminCanGenerateReadAndEditScheduleWithValidationAndVersionChecks()
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        var suggestion = await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}");
        Assert.IsNotNull(suggestion);
        Assert.AreEqual(id, suggestion.GroupId);
        using (var metadataScope = Server!.Services.CreateScope())
        {
            var group = await metadataScope.ServiceProvider.GetRequiredService<TemplateDbContext>().OnCallGroups.SingleAsync(item => item.Id == id);
            Assert.AreEqual(group.ScheduleVersion, suggestion.Version);
            Assert.AreEqual(HttpStatusCode.NotFound, (await Http.GetAsync($"/OnCall/GetSchedule?id={group.RuleId}")).StatusCode);
        }
        Assert.AreEqual(21, suggestion.Slots.Count);
        Assert.AreEqual(21, suggestion.Slots.Sum(slot => slot.UserIds.Count));
        var metadata = await Http.GetFromJsonAsync<System.Text.Json.JsonElement>($"/OnCall/GetSchedule?id={id}");
        Assert.AreEqual(16, metadata.GetProperty("restHours").GetInt32());
        Assert.IsFalse(metadata.GetProperty("balanceShiftTimes").GetBoolean());
        Assert.IsTrue(metadata.GetProperty("members")[0].TryGetProperty("id", out _));
        var noToken = await Http.PostAsJsonAsync("/OnCall/GenerateSchedule", suggestion);
        Assert.AreEqual(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Save("GenerateSchedule", suggestion)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Save("SaveSchedule", suggestion)).StatusCode);

        var saved = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}"))!;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Save("GenerateSchedule", saved)).StatusCode);
        var removed = saved.Slots[0].UserIds[0];
        saved.Slots[0].UserIds.Remove(removed);
        Assert.AreEqual(HttpStatusCode.OK, (await Save("SaveSchedule", saved)).StatusCode);
        var edited = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}"))!;
        Assert.DoesNotContain(removed, edited.Slots[0].UserIds);
        edited.Slots[0].UserIds.Clear();
        var empty = await Save("SaveSchedule", edited);
        Assert.AreEqual(HttpStatusCode.OK, empty.StatusCode);
        Assert.IsTrue(System.Text.Json.JsonDocument.Parse(await empty.Content.ReadAsStringAsync()).RootElement.GetProperty("warnings").GetArrayLength() > 0);
        using var scope = Server!.Services.CreateScope();
        Assert.AreEqual(20, await scope.ServiceProvider.GetRequiredService<TemplateDbContext>().OnCallShiftMembers.CountAsync(member => member.Shift.GroupId == id));
        var nextStart = edited.StartUtc.AddDays(7);
        var next = await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}&startUtc={Uri.EscapeDataString(nextStart.ToString("O", CultureInfo.InvariantCulture))}");
        Assert.AreEqual(nextStart, next!.StartUtc);
        Assert.AreEqual(21, next.Slots.Count);
    }

    [TestMethod]
    [DataRow(1e9, 1d)]
    [DataRow(12d, 1e9)]
    public async Task HomeAndTeamPagesShowNamesAndSurviveLegacyLargeThresholds(double minimumRest, double maximumContinuous)
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        var start = DateTime.UtcNow.AddHours(1);
        string userId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.Include(item => item.Members).SingleAsync(item => item.Id == id);
            group.MinimumRestHours = minimumRest;
            group.MaximumContinuousHours = maximumContinuous;
            userId = group.Members.OrderBy(member => member.RotationOrder).First().UserId;
            db.OnCallShifts.AddRange(
                new() { GroupId = id, StartsAtUtc = start.AddHours(-3), EndsAtUtc = start.AddHours(-2), Members = [new() { UserId = userId }] },
                new() { GroupId = id, StartsAtUtc = start, EndsAtUtc = start.AddHours(2), Members = [new() { UserId = userId }] });
            await db.SaveChangesAsync();
        }
        foreach (var path in new[] { "/Dashboard/Index", $"/OnCall/GroupDetails/{id}", $"/OnCall/ScheduleDetails/{id}?startUtc={Uri.EscapeDataString(start.ToString("O", CultureInfo.InvariantCulture))}" })
        {
            var response = await Http.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            Assert.Contains("Staff 0: An engineer has insufficient rest between shifts.", html, path);
            Assert.DoesNotContain($"{userId}: An engineer", html, path);
        }
    }

    [TestMethod]
    public async Task TeamThresholdWarningsPersistAndEmptySlotsSave()
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.Include(item => item.Rule).SingleAsync(item => item.Id == id);
            group.Rule!.MinimumStaff = 2;
            group.Rule.TargetStaff = 2;
            group.MinimumShiftStaff = 2;
            await db.SaveChangesAsync();
        }
        Guid ruleId;
        using (var scope = Server!.Services.CreateScope())
            ruleId = (await scope.ServiceProvider.GetRequiredService<TemplateDbContext>().OnCallGroups.SingleAsync(group => group.Id == id)).RuleId!.Value;
        var editPage = await Http.GetStringAsync($"/OnCall/Edit/{ruleId}");
        foreach (var field in new[] { "StaffPerShift" })
        {
            var input = System.Text.RegularExpressions.Regex.Match(editPage, $"<input[^>]*name=\"RuleInput.{field}\"[^>]*>").Value;
            Assert.Contains("value=\"1\"", input);
        }
        var metadata = await Http.GetFromJsonAsync<System.Text.Json.JsonElement>($"/OnCall/GetSchedule?id={id}");
        Assert.AreEqual(2, metadata.GetProperty("minimumStaff").GetInt32());
        Assert.AreEqual(2, metadata.GetProperty("targetStaff").GetInt32());
        Assert.IsTrue(metadata.GetProperty("canGenerate").GetBoolean());
        var draft = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}"))!;
        var users = metadata.GetProperty("members").EnumerateArray().Select(user => user.GetProperty("id").GetString()!).Take(3).ToArray();
        for (var index = 0; index < draft.Slots.Count; index++)
            draft.Slots[index].UserIds = [users[index % 3]];
        var response = await Save("SaveSchedule", draft);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.IsTrue(result.GetProperty("warnings").GetArrayLength() > 0);
        Assert.AreEqual(0, result.GetProperty("errors").GetArrayLength());
        metadata = await Http.GetFromJsonAsync<System.Text.Json.JsonElement>($"/OnCall/GetSchedule?id={id}");
        Assert.IsTrue(metadata.GetProperty("saved").GetBoolean());
        Assert.IsTrue(metadata.GetProperty("warnings").GetArrayLength() > 0);
        CollectionAssert.AreEqual(result.GetProperty("warnings").EnumerateArray().Select(warning => warning.GetString()).ToArray(),
            metadata.GetProperty("warnings").EnumerateArray().Select(warning => warning.GetString()).ToArray());
        var details = WebUtility.HtmlDecode(await Http.GetStringAsync($"/OnCall/ScheduleDetails/{id}"));
        Assert.Contains("Shift staffing is below the team threshold.", details);
        Assert.Contains("id=\"oncall-warning-lane\"", details);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.Include(item => item.Rule).SingleAsync(item => item.Id == id);
            group.Rule!.MinimumStaff = 1;
            group.Rule.TargetStaff = null;
            await db.SaveChangesAsync();
        }
        metadata = await Http.GetFromJsonAsync<System.Text.Json.JsonElement>($"/OnCall/GetSchedule?id={id}");
        Assert.AreEqual(2, metadata.GetProperty("minimumStaff").GetInt32());
        Assert.AreEqual(System.Text.Json.JsonValueKind.Null, metadata.GetProperty("targetStaff").ValueKind);
        Assert.IsTrue(metadata.GetProperty("warnings").GetArrayLength() > 0);
        draft = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}"))!;
        var version = draft.Version;
        draft.Slots[0].UserIds.Clear();
        response = await Save("SaveSchedule", draft);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        result = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.IsTrue(result.GetProperty("warnings").EnumerateArray().Any(error => error.GetString()!.Contains("no on-duty")));
        using var checkScope = Server!.Services.CreateScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        Assert.AreNotEqual(version, (await checkDb.OnCallGroups.SingleAsync(group => group.Id == id)).ScheduleVersion);
        Assert.AreEqual(20, await checkDb.OnCallShiftMembers.CountAsync(member => member.Shift.GroupId == id));
        Assert.IsTrue(await checkDb.OnCallShifts.Where(shift => shift.GroupId == id).AllAsync(shift => shift.MinimumStaff == 2));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WarningLaneRendersMergedSegmentsWithUniqueCountsAndCompleteAccessibleDetails(bool administrator)
    {
        if (administrator) await LoginAsAdmin();
        else await RegisterAndLoginAsync();
        var id = await SeedGroup(withTemplate: false);
        var start = new DateTime(2026, 11, 9, 0, 0, 0, DateTimeKind.Utc);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.SingleAsync(item => item.Id == id);
            group.TimeZoneId = "Asia/Shanghai";
            group.MinimumShiftStaff = 2;
            db.OnCallShifts.AddRange(
                new OnCallShift { GroupId = id, StartsAtUtc = start, EndsAtUtc = start.AddHours(6) },
                new OnCallShift { GroupId = id, StartsAtUtc = start.AddHours(2), EndsAtUtc = start.AddHours(8) },
                new OnCallShift { GroupId = id, StartsAtUtc = start.AddHours(8), EndsAtUtc = start.AddHours(10) });
            await db.SaveChangesAsync();
        }

        var rawHtml = await Http.GetStringAsync($"/OnCall/ScheduleDetails/{id}?startUtc={Uri.EscapeDataString(start.ToString("O", CultureInfo.InvariantCulture))}");
        Assert.Contains("class=\"ac-gantt-row ac-gantt-warning-row\"", rawHtml);
        var buttons = System.Text.RegularExpressions.Regex.Matches(rawHtml,
            "<button[^>]*class=\"ac-gantt-shift ac-gantt-warning bg-warning text-dark\"[^>]*>.*?</button>",
            System.Text.RegularExpressions.RegexOptions.Singleline).Select(match => match.Value).ToArray();
        Assert.AreEqual(5, buttons.Length);
        var expectedMessages = new[]
        {
            new[] { "Schedule contains a coverage gap.", "Schedule contains overlapping shifts.",
                "Shift has no on-duty engineers.", "Shift staffing is below the team threshold." },
            new[] { "Cannot save overlapping shifts for Unassigned: 2026-11-09 00:00–2026-11-09 06:00 UTC and 2026-11-09 02:00–2026-11-09 08:00 UTC.",
                "Schedule contains a coverage gap.", "Schedule contains overlapping shifts.",
                "Shift has no on-duty engineers.", "Shift staffing is below the team threshold." },
            new[] { "Schedule contains a coverage gap.", "Schedule contains overlapping shifts.",
                "Shift has no on-duty engineers.", "Shift staffing is below the team threshold." },
            new[] { "Schedule contains a coverage gap.", "Shift has no on-duty engineers.",
                "Shift staffing is below the team threshold." },
            new[] { "Schedule contains a coverage gap." }
        };
        var boundaries = new[] { start, start.AddHours(2), start.AddHours(6), start.AddHours(8), start.AddHours(10), start.AddDays(7) };
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        for (var index = 0; index < buttons.Length; index++)
        {
            var button = buttons[index];
            string Attribute(string name) => WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(
                button, $"{name}=\"([^\"]*)\"").Groups[1].Value);
            var summary = string.Join("\n", expectedMessages[index]);
            var localStart = TimeZoneInfo.ConvertTime(new DateTimeOffset(boundaries[index]), zone).ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture);
            var localEnd = TimeZoneInfo.ConvertTime(new DateTimeOffset(boundaries[index + 1]), zone).ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture);
            var details = $"{summary} · {localStart} → {localEnd} · Asia/Shanghai";
            Assert.AreEqual(summary, Attribute("data-summary"));
            Assert.AreEqual(localStart, Attribute("data-start"));
            Assert.AreEqual(localEnd, Attribute("data-end"));
            Assert.AreEqual(details, Attribute("title"));
            Assert.AreEqual(details, Attribute("aria-label"));
            Assert.AreEqual("true", Attribute("data-readonly"));
            Assert.AreEqual("oncall-shift-detail", Attribute("aria-describedby"));
            var left = (boundaries[index] - start).TotalHours / 168 * 100;
            var width = (boundaries[index + 1] - boundaries[index]).TotalHours / 168 * 100;
            Assert.AreEqual($"left: {left.ToString("0.######", CultureInfo.InvariantCulture)}%; width: {width.ToString("0.######", CultureInfo.InvariantCulture)}%", Attribute("style"));
            Assert.Contains($"<span class=\"badge bg-dark ac-gantt-warning-count\" aria-hidden=\"true\">{expectedMessages[index].Length}</span>", button);
            Assert.Contains($"<span class=\"ac-gantt-warning-text\" aria-hidden=\"true\">{summary}</span>", WebUtility.HtmlDecode(button));
        }
    }

    [TestMethod]
    public async Task GanttRetainsUnassignedEngineersAndTableAllowsFreeShiftEditing()
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        var draft = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}"))!;
        var redundant = draft.Slots[0].UserIds[0];
        var replacement = draft.Slots[1].UserIds[0];
        foreach (var slot in draft.Slots)
            slot.UserIds = slot.UserIds.Select(userId => userId == redundant ? replacement : userId).ToList();
        Assert.IsTrue(draft.Slots.All(slot => slot.UserIds.Count > 0));
        Assert.AreEqual(HttpStatusCode.OK, (await Save("SaveSchedule", draft)).StatusCode);
        var details = WebUtility.HtmlDecode(await Http.GetStringAsync($"/OnCall/ScheduleDetails/{id}"));
        Assert.Contains($"data-user-id=\"{redundant}\"", details);
        Assert.Contains("0 shifts / 0 hours", details);
        Assert.DoesNotContain("class=\"ac-gantt-cell\"", details);
        Assert.Contains("id=\"oncall-shift-rows\"", details);
        Assert.Contains("id=\"oncall-add-shift\"", details);
        Assert.Contains("id=\"oncall-reset-schedule\"", details);
        Assert.Contains("id=\"oncall-undo-schedule\"", details);
        Assert.Contains("id=\"oncall-redo-schedule\"", details);
        Assert.Contains("id=\"oncall-handover-lane\"", details);
        Assert.Contains("id=\"oncall-shift-dialog\"", details);
        Assert.IsTrue(details.IndexOf("id=\"oncall-gantt\"", StringComparison.Ordinal) < details.IndexOf("id=\"oncall-shift-rows\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task TeamWithoutTemplateCanReadEmptyWeekAndSaveManualScheduleWithDefaultRest()
    {
        await LoginAsAdmin();
        var id = await SeedGroup(false);
        var draft = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}"))!;
        var metadata = await Http.GetFromJsonAsync<System.Text.Json.JsonElement>($"/OnCall/GetSchedule?id={id}");
        Assert.AreEqual(id, draft.GroupId);
        Assert.AreEqual(0, draft.Slots.Count);
        Assert.IsFalse(metadata.GetProperty("saved").GetBoolean());
        Assert.IsFalse(metadata.GetProperty("canGenerate").GetBoolean());
        Assert.AreEqual(16, metadata.GetProperty("restHours").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Save("GenerateSchedule", draft)).StatusCode);
        var details = WebUtility.HtmlDecode(await Http.GetStringAsync($"/OnCall/ScheduleDetails/{id}"));
        Assert.Contains("id=\"oncall-schedule\"", details);
        Assert.Contains("id=\"oncall-editor\"", details);
        Assert.DoesNotContain("id=\"oncall-generate\"", details);
        var users = metadata.GetProperty("members").EnumerateArray().Select(user => user.GetProperty("id").GetString()!).Take(3).ToArray();
        draft.Slots = [new() { StartsAtUtc = draft.StartUtc.AddMinutes(17), EndsAtUtc = draft.StartUtc.AddDays(3), UserIds = [users[0], users[1]] }];
        for (var index = 0; index < draft.Slots.Count; index++)
            draft.Slots[index].UserIds = [users[index % 3]];
        Assert.AreEqual(HttpStatusCode.OK, (await Save("SaveSchedule", draft)).StatusCode);
        metadata = await Http.GetFromJsonAsync<System.Text.Json.JsonElement>($"/OnCall/GetSchedule?id={id}");
        Assert.IsTrue(metadata.GetProperty("saved").GetBoolean());
        Assert.AreEqual(16, metadata.GetProperty("restHours").GetInt32());
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        Assert.IsNull((await db.OnCallGroups.SingleAsync(group => group.Id == id)).RuleId);
        Assert.AreEqual(1, await db.OnCallShifts.CountAsync(shift => shift.GroupId == id));
        Assert.IsTrue(await db.OnCallShifts.Where(shift => shift.GroupId == id).AllAsync(shift => shift.RestHours == 16));
    }

    [TestMethod]
    public async Task MembershipRemovalPreservesDepartedAssignmentsAndShowsWarnings()
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        var future = DateTime.UtcNow.Date.AddDays(7);
        var scheduleUrl = $"/OnCall/GetSchedule?id={id}&startUtc={Uri.EscapeDataString(future.ToString("O", CultureInfo.InvariantCulture))}";
        var draft = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>(scheduleUrl))!;
        Assert.AreEqual(HttpStatusCode.OK, (await Save("GenerateSchedule", draft)).StatusCode);
        var saved = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>(scheduleUrl))!;
        string departed;
        DateTime editedAt;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.Include(item => item.Members).SingleAsync(item => item.Id == id);
            var ordered = group.Members.OrderBy(member => member.RotationOrder).Select(member => member.UserId).ToArray();
            departed = ordered[1];
            var update = new Dictionary<string, string>
            {
                ["id"] = id.ToString(), ["GroupInput.Name"] = group.Name, ["GroupInput.TimeZoneId"] = group.TimeZoneId,
                ["GroupInput.AnchorUtc"] = group.AnchorUtc.ToString("O", CultureInfo.InvariantCulture), ["GroupInput.RuleId"] = group.RuleId.ToString()!,
                ["GroupInput.Version"] = group.ScheduleVersion.ToString()
            };
            var retained = ordered.Where(userId => userId != departed).ToArray();
            for (var index = 0; index < retained.Length; index++) update[$"GroupInput.UserIds[{index}]"] = retained[index];
            editedAt = DateTime.UtcNow;
            AssertRedirect(await PostForm("/OnCall/UpdateGroup", update, $"/OnCall/GroupEdit/{id}"), $"/OnCall/GroupDetails/{id}");
        }
        Assert.AreEqual(HttpStatusCode.Conflict, (await Save("SaveSchedule", saved)).StatusCode);
        var metadata = await Http.GetFromJsonAsync<System.Text.Json.JsonElement>(scheduleUrl);
        var current = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>(scheduleUrl))!;
        Assert.AreNotEqual(saved.Version, current.Version);
        Assert.AreEqual(21, current.Slots.Count);
        Assert.IsTrue(current.Slots.Any(slot => slot.UserIds.Contains(departed)));
        Assert.IsTrue(metadata.GetProperty("warnings").EnumerateArray().Any(warning => warning.GetString()!.Contains("departed")));
        Assert.IsTrue(metadata.GetProperty("members").EnumerateArray()
            .Single(member => member.GetProperty("id").GetString() == departed).GetProperty("departed").GetBoolean());
        var details = WebUtility.HtmlDecode(await Http.GetStringAsync($"/OnCall/ScheduleDetails/{id}?startUtc={Uri.EscapeDataString(future.ToString("O", CultureInfo.InvariantCulture))}"));
        Assert.Contains("Departed", details);
        Assert.Contains("id=\"oncall-schedule\"", details);
        Assert.Contains("id=\"oncall-gantt\"", details);
        Assert.DoesNotContain("class=\"ac-gantt-cell\"", details);
        Assert.Contains("id=\"oncall-shift-rows\"", details);
        using var checkScope = Server!.Services.CreateScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var shifts = await checkDb.OnCallShifts.Include(shift => shift.Members).Where(shift => shift.GroupId == id).ToListAsync();
        Assert.AreEqual(21, shifts.Count);
        Assert.IsTrue(shifts.Where(shift => shift.StartsAtUtc > editedAt).Any(shift => shift.Members.Any(member => member.UserId == departed)));
        CollectionAssert.AreEqual(saved.Slots.SelectMany(slot => slot.UserIds).ToArray(),
            shifts.OrderBy(shift => shift.StartsAtUtc).SelectMany(shift => shift.Members.Select(member => member.UserId)).ToArray());
        Assert.IsTrue(shifts.All(shift => shift.RestHours == 16));
    }

    [TestMethod]
    public async Task FlexibleApiRoundTripsCrossWeekEmptyAndOverlappingShiftsWithoutLegacyEditor()
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        var start = DateTime.UtcNow.Date;
        var url = $"/OnCall/GetSchedule?id={id}&startUtc={Uri.EscapeDataString(start.ToString("O", CultureInfo.InvariantCulture))}";
        var draft = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>(url))!;
        var users = draft.Slots.SelectMany(slot => slot.UserIds).Distinct().Take(2).ToArray();
        draft.Slots = [new() { StartsAtUtc = start.AddDays(-2).AddMinutes(17), EndsAtUtc = start.AddDays(2), UserIds = [users[0]] },
            new() { StartsAtUtc = start.AddMinutes(11), EndsAtUtc = start.AddMinutes(48) },
            new() { StartsAtUtc = start.AddMinutes(11), EndsAtUtc = start.AddHours(12), UserIds = [users[1]] }];
        var response = await Save("SaveSchedule", draft);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var saved = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>(url))!;
        Assert.AreEqual(3, saved.Slots.Count);
        Assert.IsTrue(saved.Slots.All(slot => slot.Id.HasValue && slot.EndsAtUtc.HasValue));
        Assert.IsTrue(saved.Slots.Any(slot => slot.UserIds.Count == 0 && slot.EndsAtUtc - slot.StartsAtUtc == TimeSpan.FromMinutes(37)));
        Assert.IsTrue(saved.Slots.Any(slot => slot.StartsAtUtc < start));
        Assert.AreEqual(HttpStatusCode.OK, (await Save("SaveSchedule", saved)).StatusCode);
        var page = await Http.GetStringAsync($"/OnCall/ScheduleDetails/{id}?startUtc={Uri.EscapeDataString(start.ToString("O", CultureInfo.InvariantCulture))}");
        Assert.DoesNotContain("Flexible shifts are read-only", WebUtility.HtmlDecode(page));
        Assert.Contains("id=\"oncall-schedule\"", page);
        Assert.Contains("id=\"oncall-editor\"", page);
        Assert.Contains("id=\"oncall-gantt\"", page);
        using var scope = Server!.Services.CreateScope();
        Assert.AreEqual(3, await scope.ServiceProvider.GetRequiredService<TemplateDbContext>().OnCallShifts.CountAsync(shift => shift.GroupId == id));
    }

    [TestMethod]
    public async Task FormsRoundTripWeeklyTemplateAndOptionalTeamSettingsIncludingFallbackOutsideTeam()
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        Guid ruleId;
        string fallback;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            ruleId = (await db.OnCallGroups.SingleAsync(group => group.Id == id)).RuleId!.Value;
            fallback = await db.Users.Where(user => !db.OnCallGroupMembers.Any(member => member.GroupId == id && member.UserId == user.Id))
                .Select(user => user.Id).FirstAsync();
        }
        AssertRedirect(await PostForm("/OnCall/SaveRule", new()
        {
            ["RuleInput.Id"] = ruleId.ToString(), ["RuleInput.Name"] = "Weekly template", ["RuleInput.SplitMode"] = "weekly",
            ["RuleInput.StaffPerShift"] = "2", ["RuleInput.SwapAlternateRounds"] = "true",
            ["RuleInput.HandoverPoints[0].DayOfWeek"] = "1", ["RuleInput.HandoverPoints[0].MinuteOfDay"] = "1320",
            ["RuleInput.HandoverPoints[1].DayOfWeek"] = "5", ["RuleInput.HandoverPoints[1].MinuteOfDay"] = "1320"
        }, $"/OnCall/Edit/{ruleId}"), $"/OnCall/Details/{ruleId}");
        var editTemplate = WebUtility.HtmlDecode(await Http.GetStringAsync($"/OnCall/Edit/{ruleId}"));
        var existingPoints = editTemplate[..editTemplate.IndexOf("<template", StringComparison.Ordinal)];
        Assert.AreEqual(2, System.Text.RegularExpressions.Regex.Matches(existingPoints, "value=\"22:00\"").Count);
        var weeklyOption = System.Text.RegularExpressions.Regex.Match(editTemplate, "<option[^>]*value=\"weekly\"[^>]*>").Value;
        Assert.Contains("selected=\"selected\"", weeklyOption);
        Dictionary<string, string> update;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.Include(item => item.Members).SingleAsync(item => item.Id == id);
            update = new()
            {
                ["id"] = id.ToString(), ["GroupInput.Name"] = group.Name, ["GroupInput.TimeZoneId"] = "Asia/Shanghai",
                ["GroupInput.AnchorUtc"] = group.AnchorUtc.ToString("O", CultureInfo.InvariantCulture), ["GroupInput.Version"] = group.ScheduleVersion.ToString(),
                ["GroupInput.RuleId"] = ruleId.ToString(), ["GroupInput.WeekStartsOn"] = "5", ["GroupInput.MinimumRestHours"] = "1.5",
                ["GroupInput.MaximumContinuousHours"] = "96", ["GroupInput.MinimumShiftStaff"] = "2", ["GroupInput.AutoExtend"] = "true",
                ["GroupInput.FallbackSelectionSubmitted"] = "true", ["GroupInput.FallbackUserIds[0]"] = fallback
            };
            foreach (var (member, index) in group.Members.OrderBy(member => member.RotationOrder).Select((member, index) => (member, index)))
                update[$"GroupInput.UserIds[{index}]"] = member.UserId;
        }
        AssertRedirect(await PostForm("/OnCall/UpdateGroup", update, $"/OnCall/GroupEdit/{id}"), $"/OnCall/GroupDetails/{id}");
        var editTeam = WebUtility.HtmlDecode(await Http.GetStringAsync($"/OnCall/GroupEdit/{id}"));
        Assert.Contains($"name=\"GroupInput.FallbackUserIds\" value=\"{fallback}\"", editTeam);
        Assert.Contains("value=\"1.5\"", editTeam);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.Include(item => item.FallbackRecipients).SingleAsync(item => item.Id == id);
            Assert.IsTrue(group.AutoExtend);
            Assert.AreEqual(DayOfWeek.Friday, group.WeekStartsOn);
            Assert.AreEqual(fallback, group.FallbackRecipients.Single().UserId);
            var rule = await db.OnCallRules.Include(item => item.HandoverPoints).SingleAsync(item => item.Id == ruleId);
            Assert.AreEqual(2, rule.HandoverPoints.Count);
            Assert.AreEqual(2, rule.StaffPerShift);
            Assert.IsTrue(rule.SwapAlternateRounds);
        }
        using var culture = await Http.PostAsync("/Culture/Set", new FormUrlEncodedContent(new Dictionary<string, string> { ["culture"] = "zh-CN", ["returnUrl"] = "/OnCall" }));
        Assert.AreEqual(HttpStatusCode.Found, culture.StatusCode);
        var chinese = WebUtility.HtmlDecode(await Http.GetStringAsync($"/OnCall/Edit/{ruleId}"));
        Assert.Contains("切分方式", chinese);
        Assert.Contains("每周交接点", chinese);
    }

    [TestMethod]
    public async Task LocalTimeEditorPreviewsWarningsWithoutWritesAndGenerationRequiresCurrentConfirmation()
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.SingleAsync(item => item.Id == id);
            group.TimeZoneId = "Asia/Shanghai";
            group.AnchorUtc = new DateTime(2026, 11, 8, 16, 0, 0, DateTimeKind.Utc);
            group.MinimumShiftStaff = 2;
            group.MaximumContinuousHours = 24;
            await db.SaveChangesAsync();
        }
        var draft = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>(
            $"/OnCall/GetSchedule?id={id}&startLocal=2026-11-09T00:00&endLocal=2026-11-16T00:00"))!;
        var user = draft.Slots[0].UserIds[0];
        draft.StartLocal = "2026-11-09T00:00";
        draft.EndLocal = "2026-11-16T00:00";
        draft.Slots = [new() { StartLocal = "2026-11-09T22:00", EndLocal = "2026-11-13T22:00", UserIds = [user] },
            new() { StartLocal = "2026-11-13T21:17", EndLocal = "2026-11-16T22:00" }];
        var preview = await Save("PreviewSchedule", draft);
        Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode);
        var data = await preview.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.IsTrue(data.GetProperty("warnings").GetArrayLength() >= 4);
        Assert.IsTrue(data.GetProperty("timelineWarnings").GetArrayLength() >= 4);
        Assert.AreEqual(new DateTime(2026, 11, 9, 14, 0, 0, DateTimeKind.Utc), data.GetProperty("slots")[0].GetProperty("startsAtUtc").GetDateTime());
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.AreEqual(0, await db.OnCallShifts.CountAsync(shift => shift.GroupId == id));
            Assert.AreEqual(draft.Version, (await db.OnCallGroups.SingleAsync(group => group.Id == id)).ScheduleVersion);
        }
        Assert.AreEqual(HttpStatusCode.OK, (await Save("SaveSchedule", draft)).StatusCode);
        var saved = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}&startLocal=2026-11-09T00:00&endLocal=2026-11-16T00:00"))!;
        Assert.AreEqual(2, saved.Slots.Count);
        Assert.IsTrue(saved.Slots.Any(slot => slot.EndsAtUtc > saved.EndUtc));
        var before = System.Text.Json.JsonSerializer.Serialize(saved.Slots);
        var generated = await Save("PreviewSchedule?generate=true", saved);
        Assert.AreEqual(HttpStatusCode.OK, generated.StatusCode);
        var generatedData = await generated.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.AreEqual(2, generatedData.GetProperty("replacedSlots").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Save("GenerateSchedule", saved)).StatusCode);
        Assert.AreEqual(before, System.Text.Json.JsonSerializer.Serialize((await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}&startLocal=2026-11-09T00:00&endLocal=2026-11-16T00:00"))!.Slots));
        saved.ConfirmReplace = true;
        Assert.AreEqual(HttpStatusCode.OK, (await Save("GenerateSchedule", saved)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Save("GenerateSchedule", saved)).StatusCode);
    }

    private async Task<(SaveOnCallScheduleRequest Request, string[] Users)> SeedGenerationGroup(DateTime anchor, bool weekly,
        bool swapAlternateRounds = false, string[]? names = null)
    {
        await LoginAsAdmin();
        var id = await SeedGroup();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var group = await db.OnCallGroups.Include(item => item.Rule).Include(item => item.Members)
            .SingleAsync(item => item.Id == id);
        group.TimeZoneId = "Asia/Shanghai";
        group.AnchorUtc = anchor;
        group.Rule!.SwapAlternateRounds = swapAlternateRounds;
        if (names != null)
        {
            var orderedIds = group.Members.OrderBy(member => member.RotationOrder).Select(member => member.UserId).ToArray();
            foreach (var user in await db.Users.Where(user => orderedIds.Contains(user.Id)).ToListAsync())
                user.DisplayName = names[Array.IndexOf(orderedIds, user.Id)];
        }
        if (weekly)
            db.AddRange(OnCallScheduleGeneratorTests.WeeklyRule().HandoverPoints.Select(point =>
            {
                point.Rule = group.Rule!;
                return point;
            }));
        else
            group.Rule!.ShiftMinutes = 480;
        await db.SaveChangesAsync();
        return (new() { GroupId = id, Version = group.ScheduleVersion },
            group.Members.OrderBy(member => member.RotationOrder).Select(member => member.UserId).ToArray());
    }

    private async Task<SaveOnCallScheduleRequest> ReadGenerationResponse(string action, SaveOnCallScheduleRequest request)
    {
        using var response = await Save(action, request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<SaveOnCallScheduleRequest>())!;
    }

    private async Task<OnCallSlotRequest[]> ReadPersistedSlots(Guid groupId)
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        return await db.OnCallShifts.Where(shift => shift.GroupId == groupId).OrderBy(shift => shift.StartsAtUtc)
            .Select(shift => new OnCallSlotRequest { Id = shift.Id, StartsAtUtc = shift.StartsAtUtc, EndsAtUtc = shift.EndsAtUtc,
                Source = shift.Source, RotationPosition = shift.RotationPosition,
                UserIds = shift.Members.Select(member => member.UserId).ToList() }).ToArrayAsync();
    }

    private static (DateTime Start, DateTime? End, OnCallShiftSource Source, long? Position, string Users)[] SlotDetails(
        IEnumerable<OnCallSlotRequest> slots) => slots.OrderBy(slot => slot.StartsAtUtc)
        .Select(slot => (slot.StartsAtUtc, slot.EndsAtUtc, slot.Source, slot.RotationPosition,
            string.Join(",", slot.UserIds.Order(StringComparer.Ordinal)))).ToArray();

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ShanghaiWeeklyEditorAndGetScheduleUseOneAnchoredRotationAcrossFourWeeks(bool swapAlternateRounds)
    {
        var anchor = new DateTime(2026, 11, 20, 14, 0, 0, DateTimeKind.Utc);
        var (request, users) = await SeedGenerationGroup(anchor, weekly: true, swapAlternateRounds: swapAlternateRounds,
            names: ["Liu", "Zhou", "Xu", "Wang"]);
        int[][] offsets = [[0], [0, 3, 7], [7, 10, 14], [14, 17, 21]];
        int[][] assignments = swapAlternateRounds
            ? [[0], [0, 1, 2], [2, 3, 1], [1, 0, 3]]
            : [[0], [0, 1, 2], [2, 3, 0], [0, 1, 2]];
        string[] weeks = ["2026-11-16", "2026-11-23", "2026-11-30", "2026-12-07", "2026-12-14"];
        for (var week = 0; week < offsets.Length; week++)
        {
            var range = $"startLocal={weeks[week]}T00:00&endLocal={weeks[week + 1]}T00:00";
            var api = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>(
                $"/OnCall/GetSchedule?id={request.GroupId}&{range}"))!;
            var html = await Http.GetStringAsync($"/OnCall/ScheduleDetails/{request.GroupId}?{range}");
            var attribute = System.Text.RegularExpressions.Regex.Match(html, "data-slots=\"([^\"]*)\"");
            Assert.IsTrue(attribute.Success, $"Missing editor draft for {weeks[week]}");
            var editor = System.Text.Json.JsonSerializer.Deserialize<OnCallSlotRequest[]>(WebUtility.HtmlDecode(attribute.Groups[1].Value),
                System.Text.Json.JsonSerializerOptions.Web)!;
            var expected = offsets[week].Select((offset, index) =>
                (anchor.AddDays(offset), (DateTime?)anchor.AddDays(offset + (offset % 7 == 0 ? 3 : 4)),
                    users[assignments[week][index]])).ToArray();
            CollectionAssert.AreEqual(expected, DraftAssignments(api.Slots), $"GetSchedule for {weeks[week]}");
            CollectionAssert.AreEqual(expected, DraftAssignments(editor), $"Editor draft for {weeks[week]}");
        }
        Assert.AreEqual(0, (await ReadPersistedSlots(request.GroupId)).Length);
    }

    private static (DateTime Start, DateTime? End, string User)[] DraftAssignments(IEnumerable<OnCallSlotRequest> slots) =>
        slots.Select(slot => (slot.StartsAtUtc, slot.EndsAtUtc, slot.UserIds.Single())).ToArray();

    [TestMethod]
    public async Task ShanghaiWeeklyGenerationAdvancesAcrossGapAndResumesFromManualReplacement()
    {
        var anchor = new DateTime(2026, 11, 20, 14, 0, 0, DateTimeKind.Utc);
        var (request, users) = await SeedGenerationGroup(anchor, weekly: true);
        request.StartLocal = "2026-11-23T00:00";
        request.EndLocal = "2026-11-30T00:00";
        request.Version = (await ReadGenerationResponse("GenerateSchedule", request)).Version;
        var initial = await ReadPersistedSlots(request.GroupId);
        CollectionAssert.AreEqual(users[..3], initial.Select(slot => slot.UserIds.Single()).ToArray());

        request.StartLocal = "2026-12-07T00:00";
        request.EndLocal = "2026-12-14T00:00";
        request.Version = (await ReadGenerationResponse("GenerateSchedule", request)).Version;
        var afterGap = await ReadPersistedSlots(request.GroupId);
        CollectionAssert.AreEqual(SlotDetails(initial), SlotDetails(afterGap[..3]));
        CollectionAssert.AreEqual(users[..3], afterGap[3..].Select(slot => slot.UserIds.Single()).ToArray());
        CollectionAssert.AreEqual(new long?[] { 4, 5, 6 }, afterGap[3..].Select(slot => slot.RotationPosition).ToArray());

        var manual = afterGap[^1];
        manual.UserIds = [users[0]];
        request.StartLocal = "2026-12-11T22:00";
        request.EndLocal = "2026-12-14T22:00";
        request.Slots = [manual];
        request.Version = (await ReadGenerationResponse("SaveSchedule", request)).Version;
        manual = (await ReadPersistedSlots(request.GroupId))[^1];
        Assert.AreEqual(OnCallShiftSource.Manual, manual.Source);
        Assert.IsNull(manual.RotationPosition);
        Assert.AreEqual(users[0], manual.UserIds.Single());

        const string nextRange = "startLocal=2026-12-14T22:00&endLocal=2026-12-21T22:00";
        var suggestion = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>(
            $"/OnCall/GetSchedule?id={request.GroupId}&{nextRange}"))!;
        CollectionAssert.AreEqual(users[1..3], suggestion.Slots.Select(slot => slot.UserIds.Single()).ToArray());
        request.StartLocal = "2026-12-14T22:00";
        request.EndLocal = "2026-12-21T22:00";
        request.Slots = [];
        await ReadGenerationResponse("GenerateSchedule", request);
        var final = await ReadPersistedSlots(request.GroupId);
        CollectionAssert.AreEqual(SlotDetails(afterGap[..^1].Append(manual)), SlotDetails(final[..6]));
        CollectionAssert.AreEqual(DraftAssignments(suggestion.Slots), DraftAssignments(final[6..]));
        CollectionAssert.AreEqual(new long?[] { 1, 2 }, final[6..].Select(slot => slot.RotationPosition).ToArray());
    }

    [TestMethod]
    [DataRow(false, 32, 1, 4L)]
    [DataRow(true, 8, 3, 3L)]
    public async Task OneClickGenerationUsesElapsedGapOrAnAdjacentManualAssignment(
        bool manual, int startHour, int firstUser, long rotationPosition)
    {
        var anchor = new DateTime(2026, 11, 20, 14, 0, 0, DateTimeKind.Utc);
        var (request, users) = await SeedGenerationGroup(anchor, weekly: false, swapAlternateRounds: true);
        request.StartUtc = anchor;
        request.EndUtc = anchor.AddHours(8);
        if (manual)
            request.Slots = [new() { StartsAtUtc = anchor, EndsAtUtc = anchor.AddHours(8), UserIds = [users[2]] }];
        request.Version = (await ReadGenerationResponse(manual ? "SaveSchedule" : "GenerateSchedule", request)).Version;
        var previous = (await ReadPersistedSlots(request.GroupId)).Single();

        request.StartUtc = anchor.AddHours(startHour);
        request.EndUtc = request.StartUtc.AddHours(8);
        request.Slots = [];
        await ReadGenerationResponse("GenerateSchedule", request);
        var saved = await ReadPersistedSlots(request.GroupId);
        Assert.HasCount(2, saved);
        Assert.AreEqual(previous.Id, saved[0].Id);
        CollectionAssert.AreEqual(SlotDetails([previous]), SlotDetails([saved[0]]));
        Assert.AreEqual(request.StartUtc, saved[1].StartsAtUtc);
        Assert.AreEqual(request.EndUtc, saved[1].EndsAtUtc);
        Assert.AreEqual(OnCallShiftSource.Generated, saved[1].Source);
        Assert.AreEqual(rotationPosition, saved[1].RotationPosition);
        Assert.AreEqual(users[firstUser], saved[1].UserIds.Single());
    }

    [TestMethod]
    public async Task ShanghaiConsecutiveWeeksUseWholeHandoversAndContinueRotation()
    {
        var monday = new DateTime(2026, 11, 9, 14, 0, 0, DateTimeKind.Utc);
        var (request, users) = await SeedGenerationGroup(monday.AddDays(-3), weekly: true);
        request.StartLocal = "2026-11-09T00:00";
        request.EndLocal = "2026-11-16T00:00";
        var first = await ReadGenerationResponse("PreviewSchedule?generate=true", request);
        Assert.AreEqual(monday.AddDays(-3), first.StartUtc);
        Assert.AreEqual(monday.AddDays(7), first.EndUtc);
        CollectionAssert.AreEqual(new[] { monday.AddDays(-3), monday, monday.AddDays(4) },
            first.Slots.Select(slot => slot.StartsAtUtc).ToArray());
        Assert.AreEqual(0, (await ReadPersistedSlots(request.GroupId)).Length);
        request.Version = (await ReadGenerationResponse("GenerateSchedule", request)).Version;

        request.StartLocal = "2026-11-16T00:00";
        request.EndLocal = "2026-11-23T00:00";
        var second = await ReadGenerationResponse("PreviewSchedule?generate=true", request);
        Assert.AreEqual(monday.AddDays(4), second.StartUtc);
        Assert.AreEqual(monday.AddDays(14), second.EndUtc);
        CollectionAssert.AreEqual(new[] { users[2], users[3], users[0] }, second.Slots.Select(slot => slot.UserIds.Single()).ToArray());
        CollectionAssert.AreEqual(SlotDetails(first.Slots), SlotDetails(await ReadPersistedSlots(request.GroupId)));
        request.ConfirmReplace = true;
        var saved = await ReadGenerationResponse("GenerateSchedule", request);
        Assert.AreEqual(second.StartUtc, saved.StartUtc);
        Assert.AreEqual(second.EndUtc, saved.EndUtc);
        CollectionAssert.AreEqual(SlotDetails(first.Slots.Take(2).Concat(second.Slots)), SlotDetails(await ReadPersistedSlots(request.GroupId)));
    }

    [TestMethod]
    public async Task AlignedGenerationRequiresConfirmationAndPreservesBothManualFragments()
    {
        var anchor = new DateTime(2026, 11, 9, 0, 0, 0, DateTimeKind.Utc);
        var (request, users) = await SeedGenerationGroup(anchor, weekly: false);
        request.StartUtc = anchor;
        request.EndUtc = anchor.AddHours(32);
        request.Slots = [new() { StartsAtUtc = anchor, EndsAtUtc = anchor.AddHours(4), UserIds = [users[0]] },
            new() { StartsAtUtc = anchor.AddHours(4), EndsAtUtc = anchor.AddHours(28), UserIds = [users[2]] }];
        request.Version = (await ReadGenerationResponse("SaveSchedule", request)).Version;
        var before = await ReadPersistedSlots(request.GroupId);
        request.Slots = [];
        request.StartUtc = anchor.AddHours(9);
        request.EndUtc = anchor.AddHours(23);
        using var preview = await Save("PreviewSchedule?generate=true", request);
        Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode);
        var data = await preview.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.AreEqual(before[1].Id, data.GetProperty("replacedSlots")[0].GetProperty("id").GetGuid());
        Assert.AreEqual(1, data.GetProperty("replacedSlots").GetArrayLength());
        Assert.AreEqual(anchor.AddHours(8), data.GetProperty("startUtc").GetDateTime());
        Assert.AreEqual(anchor.AddHours(24), data.GetProperty("endUtc").GetDateTime());
        var slots = System.Text.Json.JsonSerializer.Deserialize<OnCallSlotRequest[]>(data.GetProperty("slots"), System.Text.Json.JsonSerializerOptions.Web)!
            .OrderBy(slot => slot.StartsAtUtc).ToArray();
        CollectionAssert.AreEqual(new[] { anchor.AddHours(4), anchor.AddHours(8), anchor.AddHours(16), anchor.AddHours(24) },
            slots.Select(slot => slot.StartsAtUtc).ToArray());
        CollectionAssert.AreEqual(new DateTime?[] { anchor.AddHours(8), anchor.AddHours(16), anchor.AddHours(24), anchor.AddHours(28) },
            slots.Select(slot => slot.EndsAtUtc).ToArray());
        Assert.AreEqual(before[1].Id, slots[0].FragmentOf);
        Assert.AreEqual(before[1].Id, slots[3].FragmentOf);
        CollectionAssert.AreEqual(new[] { users[2], users[3], users[0], users[2] }, slots.Select(slot => slot.UserIds.Single()).ToArray());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Save("GenerateSchedule", request)).StatusCode);
        CollectionAssert.AreEqual(SlotDetails(before), SlotDetails(await ReadPersistedSlots(request.GroupId)));
        request.ConfirmReplace = true;
        await ReadGenerationResponse("GenerateSchedule", request);
        CollectionAssert.AreEqual(SlotDetails(before.Take(1).Concat(slots)), SlotDetails(await ReadPersistedSlots(request.GroupId)));
    }

    [TestMethod]
    public async Task SavingPreviewedGapMergesWithNeighboursAndPersistsGeneratedRotation()
    {
        var anchor = new DateTime(2026, 11, 9, 0, 0, 0, DateTimeKind.Utc);
        var (request, users) = await SeedGenerationGroup(anchor, weekly: false);
        request.StartUtc = anchor;
        request.EndUtc = anchor.AddHours(32);
        request.Slots = [new() { StartsAtUtc = anchor, EndsAtUtc = anchor.AddHours(8), UserIds = [users[0]] },
            new() { StartsAtUtc = anchor.AddHours(24), EndsAtUtc = anchor.AddHours(32), UserIds = [users[3]] }];
        request.Version = (await ReadGenerationResponse("SaveSchedule", request)).Version;
        var neighbours = await ReadPersistedSlots(request.GroupId);
        request.StartUtc = anchor.AddHours(9);
        request.EndUtc = anchor.AddHours(23);
        request.Slots = [];
        var preview = await ReadGenerationResponse("PreviewSchedule?generate=true", request);
        Assert.AreEqual(2, preview.Slots.Count);
        CollectionAssert.AreEqual(new[] { users[1], users[2] }, preview.Slots.Select(slot => slot.UserIds.Single()).ToArray());
        CollectionAssert.AreEqual(SlotDetails(neighbours), SlotDetails(await ReadPersistedSlots(request.GroupId)));

        request.StartUtc = preview.StartUtc;
        request.EndUtc = preview.EndUtc;
        var first = preview.Slots[0];
        var split = first.StartsAtUtc.AddHours(4);
        request.Slots = [new() { StartsAtUtc = first.StartsAtUtc, EndsAtUtc = split, Source = first.Source,
                RotationPosition = first.RotationPosition, UserIds = first.UserIds },
            new() { StartsAtUtc = split, EndsAtUtc = first.EndsAtUtc, Source = first.Source,
                RotationPosition = first.RotationPosition, UserIds = first.UserIds }, preview.Slots[1]];
        await ReadGenerationResponse("SaveSchedule", request);
        var merged = await ReadPersistedSlots(request.GroupId);
        CollectionAssert.AreEqual(SlotDetails(neighbours.Concat(preview.Slots)), SlotDetails(merged));
        Assert.IsTrue(merged.Skip(1).Take(2).All(slot => slot.Source == OnCallShiftSource.Generated && slot.RotationPosition.HasValue));
        Assert.AreEqual(neighbours[0].Id, merged[0].Id);
        Assert.AreEqual(neighbours[1].Id, merged[^1].Id);
    }

    [TestMethod]
    public async Task LocalEditorRejectsSkippedDstTimesAndUsesStandardTimeForRepeatedTimes()
    {
        await LoginAsAdmin();
        var id = await SeedGroup(false);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            (await db.OnCallGroups.SingleAsync(group => group.Id == id)).TimeZoneId = "America/New_York";
            await db.SaveChangesAsync();
        }
        var draft = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}"))!;
        draft.StartLocal = "2026-03-08T00:00"; draft.EndLocal = "2026-03-09T00:00";
        draft.Slots = [new() { StartLocal = "2026-03-08T02:30", EndLocal = "2026-03-08T04:00" }];
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Save("SaveSchedule", draft)).StatusCode);
        draft.StartLocal = "2026-11-01T00:00"; draft.EndLocal = "2026-11-02T00:00";
        draft.Slots[0].StartLocal = "2026-11-01T01:30"; draft.Slots[0].EndLocal = "2026-11-01T02:17";
        Assert.AreEqual(HttpStatusCode.OK, (await Save("SaveSchedule", draft)).StatusCode);
        var saved = (await Http.GetFromJsonAsync<SaveOnCallScheduleRequest>($"/OnCall/GetSchedule?id={id}&startLocal=2026-11-01T00:00&endLocal=2026-11-02T00:00"))!;
        Assert.AreEqual(new DateTime(2026, 11, 1, 6, 30, 0, DateTimeKind.Utc), saved.Slots[0].StartsAtUtc);
        Assert.AreEqual(TimeSpan.FromMinutes(47), saved.Slots[0].EndsAtUtc - saved.Slots[0].StartsAtUtc);
        var page = await Http.GetStringAsync($"/OnCall/ScheduleDetails/{id}?startLocal=2026-11-01T00:00&endLocal=2026-11-02T00:00");
        Assert.Contains("data-duration=\"25\"", page);
    }

    [TestMethod]
    public async Task ExtendedSaveEditsBoth36HourEdgesAndPreservesCrossingAndOutsideShifts()
    {
        await LoginAsAdmin();
        var id = await SeedGroup(withTemplate: false);
        DateTime start;
        Guid version;
        string[] users;
        OnCallShift[] original;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.Include(group => group.Members).SingleAsync(group => group.Id == id);
            start = DateTime.SpecifyKind(group.AnchorUtc, DateTimeKind.Utc);
            version = group.ScheduleVersion;
            users = group.Members.OrderBy(member => member.RotationOrder).Select(member => member.UserId).ToArray();
            original = new (int Start, int End)[] { (-48, -36), (-40, -32), (-30, -22), (0, 8), (194, 202), (202, 208), (204, 212) }
                .Select((range, index) => new OnCallShift
                {
                    GroupId = id, StartsAtUtc = start.AddHours(range.Start), EndsAtUtc = start.AddHours(range.End),
                    Source = index is 1 or 5 ? OnCallShiftSource.Generated : OnCallShiftSource.Manual,
                    RotationPosition = index is 1 or 5 ? index : null,
                    Members = [new OnCallShiftMember { UserId = users[index is 1 or 5 ? 1 : 0] }]
                }).ToArray();
            db.OnCallShifts.AddRange(original);
            await db.SaveChangesAsync();
        }

        var payload = new SaveOnCallScheduleRequest
        {
            GroupId = id, Version = version, StartUtc = start.AddHours(-36), EndUtc = start.AddHours(204),
            Slots = original.Skip(1).Take(5).Select((shift, index) => new OnCallSlotRequest
            {
                Id = shift.Id, StartsAtUtc = shift.StartsAtUtc, EndsAtUtc = shift.EndsAtUtc,
                UserIds = [index is 1 or 3 ? users[2] : shift.Members.Single().UserId]
            }).ToList()
        };
        using var preview = await Save("PreviewSchedule", payload);
        Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode);
        Assert.AreEqual(version, (await preview.Content.ReadFromJsonAsync<SaveOnCallScheduleRequest>())!.Version);
        using var saved = await Save("SaveSchedule", payload);
        Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode, await saved.Content.ReadAsStringAsync());
        var newVersion = (await saved.Content.ReadFromJsonAsync<SaveOnCallScheduleRequest>())!.Version;
        Assert.AreNotEqual(version, newVersion);
        Assert.AreNotEqual(Guid.Empty, newVersion);

        payload.Slots[1].UserIds = [users[3]];
        using var stale = await Save("SaveSchedule", payload);
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);

        using var verification = Server!.Services.CreateScope();
        var persisted = verification.ServiceProvider.GetRequiredService<TemplateDbContext>();
        Assert.AreEqual(newVersion, (await persisted.OnCallGroups.SingleAsync(group => group.Id == id)).ScheduleVersion);
        var shifts = await persisted.OnCallShifts.Include(shift => shift.Members).Where(shift => shift.GroupId == id).ToDictionaryAsync(shift => shift.Id);
        Assert.AreEqual(original.Length, shifts.Count);
        foreach (var (shift, index) in original.Select((shift, index) => (shift, index)))
        {
            var actual = shifts[shift.Id];
            Assert.AreEqual(shift.StartsAtUtc, actual.StartsAtUtc);
            Assert.AreEqual(shift.EndsAtUtc, actual.EndsAtUtc);
            Assert.AreEqual(shift.Source, actual.Source);
            Assert.AreEqual(shift.RotationPosition, actual.RotationPosition);
            Assert.AreEqual(index is 2 or 4 ? users[2] : shift.Members.Single().UserId, actual.Members.Single().UserId);
        }
    }

    [TestMethod]
    public async Task NonAdministratorCanViewButCannotReadOrModifyAdministratorApi()
    {
        var id = await SeedGroup();
        await RegisterAndLoginAsync();
        var details = await Http.GetStringAsync($"/OnCall/ScheduleDetails/{id}");
        Assert.DoesNotContain("id=\"oncall-schedule\"", details);
        Assert.DoesNotContain("class=\"ac-gantt-cell\"", details);
        Assert.DoesNotContain("ac-gantt-week\"", details);
        Assert.DoesNotContain("data-schedule-mode=", details);
        Guid version;
        DateTime weekStart;
        using (var fixture = Server!.Services.CreateScope())
        {
            var db = fixture.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var group = await db.OnCallGroups.SingleAsync(group => group.Id == id);
            version = group.ScheduleVersion;
            weekStart = DateTime.SpecifyKind(group.AnchorUtc, DateTimeKind.Utc);
        }
        var extendedDraft = new SaveOnCallScheduleRequest
        {
            GroupId = id, Version = version,
            StartUtc = weekStart.AddHours(-36), EndUtc = weekStart.AddDays(7).AddHours(36),
            Slots =
            [
                new() { StartsAtUtc = weekStart.AddHours(-24), EndsAtUtc = weekStart.AddHours(-16) },
                new() { StartsAtUtc = weekStart.AddDays(8), EndsAtUtc = weekStart.AddDays(8).AddHours(8) }
            ]
        };
        var endpoints = new[] { "GetSchedule", "GenerateSchedule", "SaveSchedule", "PreviewSchedule" };
        foreach (var endpoint in endpoints)
        {
            var response = endpoint == "GetSchedule" ? await Http.GetAsync($"/OnCall/{endpoint}?id={id}")
                : await Save(endpoint, extendedDraft, "/Manage/ChangePassword");
            Assert.IsTrue(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Found);
            if (response.StatusCode == HttpStatusCode.Found)
                Assert.Contains("/Error/Code403", response.Headers.Location!.OriginalString);
        }
        using var scope = Server!.Services.CreateScope();
        Assert.AreEqual(0, await scope.ServiceProvider.GetRequiredService<TemplateDbContext>().OnCallShifts.CountAsync(shift => shift.GroupId == id));
    }
}
