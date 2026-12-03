using System.Net;
using Aiursoft.AlertCenter.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.AlertCenter.Tests.IntegrationTests;

public partial class IncidentPagesTests
{
    [TestMethod]
    public async Task SeverityMatrixSavesAllChannelsAndRejectsIncompleteOrDuplicateRows()
    {
        await LoginAsAdmin();
        var html = await Http.GetStringAsync("/SeverityPolicy");
        Assert.DoesNotContain("SMS policy can be saved", html);
        Assert.DoesNotContain("Phone call policy can be saved", html);
        Assert.Contains("Rules[4].ShowInLists", html);
        Assert.Contains("SmsEvents.NewIncident", html);
        Assert.Contains("SmsEvents.Escalated", html);
        Assert.Contains("SmsEvents.Mitigated", html);
        Assert.Contains("SmsEvents.Resolved", html);
        Assert.Contains("SmsEvents.Reopened", html);
        Assert.Contains("VoiceEvents.NewIncident", html);
        Assert.Contains("VoiceEvents.Escalated", html);
        Assert.Contains("VoiceEvents.Reopened", html);
        var values = new Dictionary<string, string>();
        for (var i = 0; i < 5; i++)
        {
            values[$"Rules[{i}].Level"] = $"sev{i}";
            values[$"Rules[{i}].Email"] = (i == 4).ToString();
            values[$"Rules[{i}].Sms"] = (i == 3).ToString();
            values[$"Rules[{i}].Voice"] = (i == 0).ToString();
            values[$"Rules[{i}].Webhook"] = (i == 2).ToString();
            values[$"Rules[{i}].InApp"] = (i == 1).ToString();
            values[$"Rules[{i}].ShowInLists"] = (i == 0).ToString();
        }
        values["SmsEvents.NewIncident"] = "true";
        values["SmsEvents.Escalated"] = "true";
        values["SmsEvents.Reopened"] = "true";
        values["SmsEvents.Mitigated"] = "false";
        values["SmsEvents.Resolved"] = "false";
        values["VoiceEvents.NewIncident"] = "true";
        values["VoiceEvents.Escalated"] = "false";
        values["VoiceEvents.Reopened"] = "true";
        using var noToken = await PostForm("/SeverityPolicy/Save", values, "/SeverityPolicy", includeToken: false);
        Assert.AreEqual(HttpStatusCode.BadRequest, noToken.StatusCode);
        using var saved = await PostForm("/SeverityPolicy/Save", values, "/SeverityPolicy");
        Assert.AreEqual(HttpStatusCode.Redirect, saved.StatusCode);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var rows = await db.SeverityRules.OrderBy(rule => rule.Level).ToListAsync();
            Assert.AreEqual(5, rows.Count);
            for (var i = 0; i < 5; i++)
            {
                Assert.AreEqual(i == 4, rows[i].Email);
                Assert.AreEqual(i == 3, rows[i].Sms);
                Assert.AreEqual(i == 0, rows[i].Voice);
                Assert.AreEqual(i == 2, rows[i].Webhook);
                Assert.AreEqual(i == 1, rows[i].InApp);
                Assert.AreEqual(i == 0, rows[i].ShowInLists);
            }
            var store = new Services.SeverityPolicyStore(db);
            var smsEvents = await store.LoadSmsEventsAsync();
            Assert.IsTrue(smsEvents.NewIncident);
            Assert.IsTrue(smsEvents.Escalated);
            Assert.IsTrue(smsEvents.Reopened);
            Assert.IsFalse(smsEvents.Mitigated);
            Assert.IsFalse(smsEvents.Resolved);
            var voiceEvents = await store.LoadVoiceEventsAsync();
            Assert.IsTrue(voiceEvents.NewIncident);
            Assert.IsFalse(voiceEvents.Escalated);
            Assert.IsTrue(voiceEvents.Reopened);
        }
        values["Rules[4].Level"] = "sev3";
        using var duplicate = await PostForm("/SeverityPolicy/Save", values, "/SeverityPolicy");
        Assert.AreEqual(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.Contains("Submit exactly one rule", await duplicate.Content.ReadAsStringAsync());
        using var incomplete = await PostForm("/SeverityPolicy/Save", new(), "/SeverityPolicy");
        Assert.Contains("Submit exactly one rule", await incomplete.Content.ReadAsStringAsync());
        using var finalScope = Server!.Services.CreateScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        Assert.IsTrue((await finalDb.SeverityRules.SingleAsync(rule => rule.Level == "sev4")).Email);
    }

    [TestMethod]
    public async Task SeverityPolicyRequiresManagePushPermission()
    {
        await RegisterAndLoginAsync();
        using var get = await Http.GetAsync("/SeverityPolicy");
        Assert.AreEqual(HttpStatusCode.Redirect, get.StatusCode);
        Assert.Contains("/Error/Code403", get.Headers.Location!.ToString());
        using var post = await PostForm("/SeverityPolicy/Save", new(), "/");
        Assert.AreEqual(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Contains("/Error/Code403", post.Headers.Location!.ToString());
    }

    [TestMethod]
    public async Task HiddenSeverityCanBeExplicitlyBrowsedWithoutChangingResponseCounts()
    {
        var key = await CreateApplication();
        using var report = await Report(key, Guid.NewGuid(), level: "sev4");
        Assert.AreEqual(HttpStatusCode.Created, report.StatusCode);
        string title;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var incident = await db.Incidents.SingleAsync();
            incident.Title = "Quiet incident deliberately hidden";
            title = incident.Title;
            (await db.SeverityRules.SingleAsync(rule => rule.Level == "sev4")).ShowInLists = false;
            await db.SaveChangesAsync();
        }
        Assert.DoesNotContain(title, await Http.GetStringAsync("/Incidents"));
        Assert.DoesNotContain(title, await Http.GetStringAsync("/Dashboard"));
        Assert.Contains(title, await Http.GetStringAsync("/Incidents?level=sev4"));
        Assert.Contains(title, await Http.GetStringAsync("/Incidents?level=lte-sev4"));
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            (await db.SeverityRules.SingleAsync(rule => rule.Level == "sev4")).ShowInLists = true;
            await db.SaveChangesAsync();
        }
        Assert.Contains(title, await Http.GetStringAsync("/Incidents"));
        Assert.Contains(title, await Http.GetStringAsync("/Dashboard"));
    }

    [TestMethod]
    public async Task SmsChannelCanBeCreatedAndAppearsInPushIndex()
    {
        await LoginAsAdmin();

        var indexHtml = await Http.GetStringAsync("/Push");
        Assert.Contains("SMS (Tencent Cloud)", indexHtml);

        var createHtml = await Http.GetStringAsync("/Push/Create?type=sms");
        Assert.Contains("Tencent Cloud SMS service", createHtml);
        Assert.Contains("/Manage/ChangePhoneNumber", createHtml);
        Assert.Contains("/SeverityPolicy", createHtml);

        string adminId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            adminId = (await db.Users.FirstAsync()).Id;
        }

        using var saveResponse = await PostForm("/Push/Save", new Dictionary<string, string>
        {
            ["Name"] = "Ops SMS Channel",
            ["Type"] = "sms",
            ["RecipientUserIds"] = adminId,
            ["IsEnabled"] = "true"
        }, "/Push/Create?type=sms");
        Assert.AreEqual(HttpStatusCode.Redirect, saveResponse.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var channel = await db.PushChannels.SingleAsync(c => c.Name == "Ops SMS Channel");
            Assert.AreEqual("sms", channel.Type);
            Assert.IsTrue(await db.PushChannelUsers.AnyAsync(u => u.ChannelId == channel.Id && u.UserId == adminId));
        }
    }

    [TestMethod]
    public async Task VoiceChannelCanBeCreatedAndAppearsInPushIndex()
    {
        await LoginAsAdmin();

        var indexHtml = await Http.GetStringAsync("/Push");
        Assert.Contains("Phone Call (Tencent Cloud)", indexHtml);

        var createHtml = await Http.GetStringAsync("/Push/Create?type=voice");
        Assert.Contains("Tencent Cloud Voice service", createHtml);
        Assert.Contains("/Manage/ChangePhoneNumber", createHtml);
        Assert.Contains("/SeverityPolicy", createHtml);

        string adminId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            adminId = (await db.Users.FirstAsync()).Id;
        }

        using var saveResponse = await PostForm("/Push/Save", new Dictionary<string, string>
        {
            ["Name"] = "Ops Voice Channel",
            ["Type"] = "voice",
            ["RecipientUserIds"] = adminId,
            ["IsEnabled"] = "true"
        }, "/Push/Create?type=voice");
        Assert.AreEqual(HttpStatusCode.Redirect, saveResponse.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var channel = await db.PushChannels.SingleAsync(c => c.Name == "Ops Voice Channel");
            Assert.AreEqual("voice", channel.Type);
            Assert.IsTrue(await db.PushChannelUsers.AnyAsync(u => u.ChannelId == channel.Id && u.UserId == adminId));
        }
    }
}
