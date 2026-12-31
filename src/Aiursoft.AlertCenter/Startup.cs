using Aiursoft.AiurProtocol.Server;
using Aiursoft.AlertCenter.Filters;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Aiursoft.CSTools.Tools;
using Aiursoft.Canon.TaskQueue;
using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.Canon.ScheduledTasks;
using Aiursoft.DbTools.Switchable;
using Aiursoft.Scanner;
using Aiursoft.AlertCenter.Configuration;
using Aiursoft.WebTools.Abstractions.Models;
using Aiursoft.AlertCenter.InMemory;
using Aiursoft.AlertCenter.MySql;
using Aiursoft.AlertCenter.Services.Authentication;
using Aiursoft.AlertCenter.Services.BackgroundJobs;
using Aiursoft.AlertCenter.Sqlite;
using Aiursoft.AlertCenter.Services;
using Aiursoft.UiStack.Layout;
using Aiursoft.UiStack.Navigation;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.Extensions.Options;
using Aiursoft.ClickhouseLoggerProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using System.Diagnostics.CodeAnalysis;

namespace Aiursoft.AlertCenter;

[ExcludeFromCodeCoverage]
public class Startup : IWebStartup
{
    public void ConfigureServices(IConfiguration configuration, IWebHostEnvironment environment, IServiceCollection services)
    {
        // AppSettings.
        services.Configure<AppSettings>(configuration.GetSection("AppSettings"));

        // Relational database
        var (connectionString, dbType, allowCache) = configuration.GetDbSettings();
        services.AddSwitchableRelationalDatabase(
            dbType: EntryExtends.IsInUnitTests() ? "InMemory" : dbType,
            connectionString: connectionString,
            supportedDbs:
            [
                new MySqlSupportedDb(allowCache: allowCache, splitQuery: false),
                new SqliteSupportedDb(allowCache: allowCache, splitQuery: true),
                new InMemorySupportedDb()
            ]);

        services.AddLogging(builder =>
        {
            builder.AddClickhouse(options => configuration.GetSection("Logging:Clickhouse").Bind(options));
        });

        // Authentication and Authorization
        services.AddTemplateAuth(configuration);

        // Services
        services.AddMemoryCache();
        services.AddHttpClient();
        services.AddSingleton<WebhookConfigurationProtector>();
        services.Configure<EmailSettings>(configuration.GetSection("Email"));
        services.AddScoped<IEmailSender, SmtpEmailSender>();
        services.Configure<SmsSettings>(configuration.GetSection("Sms"));
        services.AddSingleton<ISmsSender, TencentCloudSmsSender>();
        services.Configure<VoiceSettings>(configuration.GetSection("Voice"));
        services.AddSingleton<CustomDialerRegistry>();
        services.AddSingleton<TencentCloudVoiceSender>();
        services.AddSingleton<CustomDialerVoiceSender>();
        services.AddSingleton<IVoiceSender>(provider =>
        {
            var voiceSettings = provider.GetRequiredService<IOptions<VoiceSettings>>().Value;
            return voiceSettings.UseCustomDialer
                ? provider.GetRequiredService<CustomDialerVoiceSender>()
                : provider.GetRequiredService<TencentCloudVoiceSender>();
        });
        services.AddSingleton<IOnCallScheduleGenerator, OnCallScheduleGenerator>();
        services.AddScoped<IApplicationAccessService, ApplicationAccessService>();
        services.AddScoped<IPushChannelAccessService, PushChannelAccessService>();
        services.AddScoped<IIncidentDispatcher, QueuedIncidentDispatcher>();
        services.AddScoped<INotificationChannelAdapter, EmailChannelAdapter>();
        services.AddScoped<INotificationChannelAdapter, SmsChannelAdapter>();
        services.AddScoped<INotificationChannelAdapter, VoiceChannelAdapter>();
        services.AddScoped<INotificationChannelAdapter, WebhookChannelAdapter>();
        services.AddScoped<INotificationChannelAdapter, InAppChannelAdapter>();
        services.AddScoped<PushDeliveryProcessor>();
        services.AddHttpClient("PushWebhook", client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectCallback = WebhookChannelAdapter.ConnectToPublicEndpointAsync
            });
        services.AddHostedService<PushDeliveryWorker>();
        services.AddHostedService<OnCallMaintenanceWorker>();
        services.AddAssemblyDependencies(typeof(Startup).Assembly);
        services.AddSingleton<NavigationState<Startup>>();
        services.AddSingleton<IncidentEmbeddingCache>();
        services.AddScoped<IncidentVectorSearchService>();

        // Background job infrastructure
        services.AddTaskQueueEngine();
        services.AddScheduledTaskEngine();

        // Background jobs
        services.RegisterBackgroundJob<DummyJob>();
        var orphanAvatarCleanupJob = services.RegisterBackgroundJob<OrphanAvatarCleanupJob>();

        var generateEmbeddingsJob = services.RegisterBackgroundJob<GenerateEmbeddingsJob>();
        var refreshEmbeddingCacheJob = services.RegisterBackgroundJob<RefreshEmbeddingCacheJob>();

        // Scheduled tasks (attach a schedule to any registered background job)
        services.RegisterScheduledTask(
            registration: orphanAvatarCleanupJob,
            period:     TimeSpan.FromHours(6),
            startDelay: TimeSpan.FromMinutes(5));

        // 告警持续产生，生成和刷新各自每五分钟运行。
        services.RegisterScheduledTask(
            registration: generateEmbeddingsJob,
            period:     TimeSpan.FromMinutes(5),
            startDelay: TimeSpan.FromMinutes(2));
        services.RegisterScheduledTask(
            registration: refreshEmbeddingCacheJob,
            period:     TimeSpan.FromMinutes(5),
            startDelay: TimeSpan.FromMinutes(3));

        // Controllers and localization
        services.AddControllersWithViews(options => options.Filters.Add<ActionFeedbackFilter>())
            .AddAiurProtocol()
            .AddNewtonsoftJson(options =>
            {
                options.SerializerSettings.DateTimeZoneHandling = DateTimeZoneHandling.Utc;
                options.SerializerSettings.ContractResolver = new DefaultContractResolver();
            })
            .AddApplicationPart(typeof(Startup).Assembly)
            .AddApplicationPart(typeof(UiStackLayoutViewModel).Assembly)
            .AddViewLocalization(LanguageViewLocationExpanderFormat.Suffix)
            .AddDataAnnotationsLocalization();
    }

    public void Configure(WebApplication app)
    {
        app.UseExceptionHandler("/Error/Code500");
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (BadHttpRequestException exception) when (
                exception.StatusCode == StatusCodes.Status413PayloadTooLarge &&
                context.Request.Path.StartsWithSegments("/api/v1/incidents", StringComparison.OrdinalIgnoreCase))
            {
                await IncidentReportExceptionHandlerAttribute.PayloadTooLarge(context).ExecuteResultAsync(
                    new ActionContext(context, new RouteData(), new ActionDescriptor()));
            }
        });
        app.UseStatusCodePagesWithReExecute("/Error/Code{0}");
        app.UseWebSockets();
        app.UseMiddleware<CustomDialerWebSocketMiddleware>();
        app.UseStaticFiles();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDefaultControllerRoute();
    }
}
