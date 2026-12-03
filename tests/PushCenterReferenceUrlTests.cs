using Aiursoft.AlertCenter.Configuration;
using Aiursoft.AlertCenter.Entities;
using Aiursoft.AlertCenter.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aiursoft.AlertCenter.Tests;

public partial class PushCenterTests
{
    [TestMethod]
    [DataRow("https://docs.example.com/runbooks/disk", null, "https://docs.example.com/runbooks/disk")]
    [DataRow(null, "https://docs.example.com/runbooks/app-default", "https://docs.example.com/runbooks/app-default")]
    [DataRow("https://docs.example.com/runbooks/override", "https://docs.example.com/runbooks/app-default", "https://docs.example.com/runbooks/override")]
    [DataRow(null, null, null)]
    public async Task EmailRendersReferenceButtonFromExplicitOrApplicationDefault(
        string? incidentReferenceUrl,
        string? applicationDefaultReferenceUrl,
        string? expectedUrl)
    {
        var application = new SourceApplication
        {
            Name = "StorageMonitor",
            DefaultReferenceUrl = applicationDefaultReferenceUrl
        };
        _db.SourceApplications.Add(application);
        var incident = new Incident
        {
            Application = application,
            Title = "Disk usage high",
            Content = "Root filesystem above 90%",
            Level = "sev2",
            ReferenceUrl = incidentReferenceUrl
        };
        var delivery = new PushDelivery
        {
            Channel = new PushChannel { EmailRecipient = "oncall@example.com" },
            Incident = incident
        };
        var adapter = new EmailChannelAdapter(_email, TestLocalization.For<EmailChannelAdapter>(),
            Options.Create(new EmailSettings { PublicBaseUrl = "https://alerts.example.com/portal/" }));

        var result = await adapter.DeliverAsync(delivery);
        Assert.IsTrue(result.Succeeded, result.ErrorMessage);
        var mail = _email.Messages.Single();
        Assert.IsNotNull(mail.HtmlBody);

        if (expectedUrl != null)
        {
            Assert.Contains("Reference", mail.Body);
            Assert.Contains(expectedUrl, mail.Body);
            Assert.Contains($"href=\"{expectedUrl}\"", mail.HtmlBody);
            Assert.Contains("Reference link:", mail.HtmlBody);
            if (incidentReferenceUrl != null && applicationDefaultReferenceUrl != null)
            {
                Assert.DoesNotContain(applicationDefaultReferenceUrl, mail.Body);
                Assert.DoesNotContain(applicationDefaultReferenceUrl, mail.HtmlBody);
            }
        }
        else
        {
            Assert.DoesNotContain("Reference link:", mail.HtmlBody);
            Assert.DoesNotContain("\nReference\n", mail.Body);
        }
    }

    [TestMethod]
    public async Task PushDeliveryProcessorIncludesApplicationDefaultReferenceUrlForEmailDeliveries()
    {
        var application = await Application();
        application.DefaultReferenceUrl = "https://docs.example.com/runbooks/pipeline";
        await _db.SaveChangesAsync();

        var emailChannel = await Channel("email");
        await BindAllLevels(application.Id, emailChannel.Id);
        await Report(application, Guid.NewGuid(), "sev2");

        var deliveryId = await _db.PushDeliveries.Select(item => item.Id).SingleAsync();
        _db.ChangeTracker.Clear();
        await _processor.ProcessAsync(deliveryId, CancellationToken.None);

        var mail = _email.Messages.Single();
        Assert.IsNotNull(mail.HtmlBody);
        Assert.Contains("https://docs.example.com/runbooks/pipeline", mail.Body);
        Assert.Contains("href=\"https://docs.example.com/runbooks/pipeline\"", mail.HtmlBody);
    }
}
