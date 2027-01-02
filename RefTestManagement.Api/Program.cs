using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Api.Configurations;
using Handball.Belgium.RefTestManagement.Api;
using Handball.Belgium.RefTestManagement.Security;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.Azure;
using Handball.Belgium.RefTestManagement.Hosting.Configurations;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Api.Identity;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.HttpsPolicy;
using Handball.Belgium.RefTestManagement.Api.Graphql;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using System.Threading.RateLimiting;
using System.Net;
using StackExchange.Redis;

// The operator reviews a packaged edition against one primary. Do not start HTTP,
// background jobs, identity clients or automatic migrations in these modes.
if (PrivacyNoticePublicationCommand.IsRequested(args))
{
    Environment.ExitCode = await PrivacyNoticePublicationCommand.RunAsync(args);
    return;
}

await OperationalLogging.RunAsync(HostRole.Api, async signals =>
{
    var builder = OperationalLogging.CreateApiBuilder(args);

    var services = builder.Services;
    var configuration = builder.Configuration;
    var hostingMode = HostingModeConfiguration.GetApiMode(configuration);
    var hostingProvider = HostingProviderConfiguration.Create(
        configuration,
        builder.Environment,
        [
            new AzureHostingProviderAdapter()
        ]);

    services.AddSecurityConfiguration(configuration);
    services.AddStaffSessionBinding();
    services.AddTaskBasedAuthorization();
    services.AddControllersWithViews();
    services.Configure<HstsOptions>(options => options.MaxAge = TimeSpan.FromDays(365));

    // Add CORS for development (allows WebSocket connections from Angular dev server)
    services.AddCors(options =>
    {
        options.AddPolicy("DevelopmentCors", policy =>
        {
            policy.WithOrigins("http://localhost:4200", "https://localhost:4200")
                .AllowAnyMethod()
                .AllowAnyHeader()
                .AllowCredentials();
        });
    });

    var dataProtectionKeyProtection = hostingProvider.CreateDataProtectionKeyProtection();
    var stateConfiguration = services.AddRefTestManagementHosting(
        configuration,
        hostingMode,
        dataProtectionKeyProtection, builder.Environment, hostingProvider.Provider);
    await hostingProvider.ConfigureRedisConnectionAsync(services);
    services.AddSingleton<IPrivacyChallengeRateLimiter, PrivacyChallengeRateLimiter>();

    var graphQlLimitsConfig = services.AddValidatedConfiguration<GraphQlLimitsConfiguration>(
        configuration, "GraphQlLimitsConfiguration");
    var forwardedHeadersConfig = services.AddValidatedConfiguration<ForwardedHeadersConfiguration>(
        configuration,
        "ForwardedHeadersConfiguration",
        ConfigurableHeaderClientIpResolver.ValidateConfiguration);
    services.Configure<ForwardedHeadersConfiguration>(configuration.GetSection("ForwardedHeadersConfiguration"));
    services.AddSingleton<IClientIpResolver, ConfigurableHeaderClientIpResolver>();

    const string graphQlRateLimiterPolicy = "graphql";

    if (graphQlLimitsConfig.EnableRateLimiting)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            // Partitioned by client address: the participant flow is anonymous, so there is no user
            // to key on, and a single shared bucket would let one abusive client lock out everyone.
            options.AddPolicy(graphQlRateLimiterPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    httpContext.RequestServices.GetRequiredService<IClientIpResolver>().Resolve(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = graphQlLimitsConfig.RateLimitPermitLimit,
                        Window = TimeSpan.FromSeconds(graphQlLimitsConfig.RateLimitWindowSeconds),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = graphQlLimitsConfig.RateLimitQueueLimit
                    }));
        });
    }

    services.AddSingleton<IPermissionSnapshotService, PermissionSnapshotService>();

    services.AddIhfRulesQuestionsHttpClient(configuration["RulesQuestions:Url"]);

    // With Redis configured the API may run as several replicas, so subscription events must reach
    // subscribers connected to any of them; without it, in-process delivery is enough.
    var graphQlBuilder = services.AddGraphQLServer();
    if (stateConfiguration.Mode == StateMode.Shared)
        graphQlBuilder.AddRedisSubscriptions(sp => sp.GetRequiredService<IConnectionMultiplexer>());
    else
        graphQlBuilder.AddInMemorySubscriptions();

    graphQlBuilder
        .AddQueryType()
        .AddMutationType()
        .AddSubscriptionType()
        .AddApiTypes()
        .AddQueryConventions()
        .AddMutationConventions()
        .AddApplicationService<IHttpContextAccessor>()
        .AddApplicationService<ILogger<UnhandledExceptionLoggingErrorFilter>>()
        .AddApplicationService<ILogger<ConcurrencyErrorFilter>>()
        .ModifyPagingOptions(options =>
        {
            options.DefaultPageSize = 20;
            options.IncludeTotalCount = true;
            options.MaxPageSize = 100;
            options.AllowBackwardPagination = true;
        })
        .ModifyCostOptions(o =>
        {
            o.EnforceCostLimits = graphQlLimitsConfig.EnforceCostLimits;
            o.MaxFieldCost = graphQlLimitsConfig.MaxFieldCost;
            o.MaxTypeCost = graphQlLimitsConfig.MaxTypeCost;
        })
        .AddMaxExecutionDepthRule(graphQlLimitsConfig.MaxExecutionDepth, skipIntrospectionFields: true)
        .DisableIntrospection(!graphQlLimitsConfig.AllowIntrospection && !builder.Environment.IsDevelopment())
        .RegisterDbContextFactory<RefTestManagementContext>()
        .AddProjections()
        .AddFiltering()
        .AddSorting()
        .AddCacheControl()
        .AddDefaultNodeIdSerializer(useUrlSafeBase64: true)
        .AddGlobalObjectIdentification(false)
        .AddAuthorization()
        .AddJsonTypeConverter();

    // Handle concurrency first so the logging filter never treats contention as an unhandled fault.
    UnhandledExceptionLoggingErrorFilter.Register(graphQlBuilder);

    var app = builder.Build();
    signals.Observe(app);

    if (hostingMode == HostingMode.All)
        await app.Services.MigrateRefTestManagementDatabase();
    await app.Services.EnsureMailboxReviewReadyAsync(app.Lifetime.ApplicationStopping);
    await app.Services.EnsureScoringReadyAsync();
    await app.Services.EnsurePublicationReadyAsync();
    await app.Services.GetRequiredService<SettingsStartup>().InitializeAsync(app.Lifetime.ApplicationStopping);

    var hasUnsafeForwardedHeadersRateLimitConfig =
        graphQlLimitsConfig.EnableRateLimiting &&
        forwardedHeadersConfig.KnownProxies.Length == 0 &&
        forwardedHeadersConfig.KnownNetworks.Length == 0;

    if (hasUnsafeForwardedHeadersRateLimitConfig &&
        !app.Environment.IsDevelopment() &&
        !forwardedHeadersConfig.AllowUnsafeRateLimitingWithoutTrustedForwarders)
    {
        throw new InvalidOperationException(
            "GraphQL rate limiting requires a trusted proxy address or network in non-development environments. Configure ForwardedHeadersConfiguration.KnownProxies or KnownNetworks for the actual ingress, disable rate limiting, or explicitly allow unsafe rate limiting. TrustedClientIpHeaders alone is not sufficient.");
    }

    if (hasUnsafeForwardedHeadersRateLimitConfig)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
        logger.LogWarning(
            "GraphQL rate limiting is enabled without trusted forwarded-header peers. This is only safe for direct/local access and should not be used behind a reverse proxy.");
    }

    var forwardedHeadersOptions = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
        ForwardLimit = forwardedHeadersConfig.ForwardLimit
    };
    forwardedHeadersOptions.KnownProxies.Clear();
    forwardedHeadersOptions.KnownIPNetworks.Clear();

    foreach (var value in forwardedHeadersConfig.KnownProxies)
    {
        if (!IPAddress.TryParse(value, out var address))
            throw new FormatException("Invalid forwarded-header proxy address.");

        forwardedHeadersOptions.KnownProxies.Add(address);
    }

    foreach (var value in forwardedHeadersConfig.KnownNetworks)
    {
        var parts = value.Split('/', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 ||
            !IPAddress.TryParse(parts[0], out var address) ||
            !int.TryParse(parts[1], out var prefixLength) ||
            prefixLength < 0 ||
            prefixLength > address.GetAddressBytes().Length * 8)
            throw new FormatException("Invalid forwarded-header network.");

        forwardedHeadersOptions.KnownIPNetworks.Add(new System.Net.IPNetwork(address, prefixLength));
    }

    // Security headers are enforced through response headers rather than meta tags. CSP stays
    // response-only to avoid a second policy; browsers ignore X-Content-Type-Options in markup, and
    // meta Referrer-Policy applies only after the parser reaches it.
    //
    // no-referrer also avoids leaking URL data to other origins.
    // Keep the SPA index byte-for-byte stable because Angular's service worker verifies its precache hash.

    app.Use((context, next) =>
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers["Content-Security-Policy"] =
                "default-src 'self'; " +
                "script-src 'self'; " +
                "worker-src 'self' blob:; " +
                "style-src 'self'; " +
                "style-src-elem 'self' 'unsafe-inline'; " +
                "style-src-attr 'unsafe-inline'; " +
                "connect-src 'self'; " +
                "img-src 'self' data:; " +
                "font-src 'self' data:; " +
                "object-src 'none'; " +
                "frame-src 'none'; " +
                "base-uri 'self'; " +
                "form-action 'self';";

            headers["Referrer-Policy"] = "no-referrer";
            headers["X-Content-Type-Options"] = "nosniff";
            headers["X-Frame-Options"] = "DENY";
            return Task.CompletedTask;
        });
        return next(context);
    });

    OperationalLogging.UseRequestBoundary(app);

    // Preserve the transport peer; forwarded-header middleware replaces RemoteIpAddress.
    app.Use((context, next) =>
    {
        context.Items[ConfigurableHeaderClientIpResolver.TransportPeerAddressItemKey] =
            context.Connection.RemoteIpAddress;
        return next(context);
    });

    app.UseForwardedHeaders(forwardedHeadersOptions);

    if (!app.Environment.IsDevelopment())
    {
        app.UseHsts();
    }

    app.UseHttpsRedirection();

    app.UseStaticFiles();

    app.UseRouting();

    // Account checks and sign-out are same-origin even in development.
    if (app.Environment.IsDevelopment())
    {
        app.UseWhen(context => !StaffSessionBinding.IsAccount(context),
            branch => branch.UseCors("DevelopmentCors"));
    }

    app.UseStaffSessionBinding(graphQlLimitsConfig.EnableRateLimiting);
    app.UseAuthorization();

    app.MapControllerRoute(
        "default",
        "{controller}/{action=Index}/{id?}"
    );

    var graphQlEndpoint = app.MapGraphQL().WithMetadata(StaffSessionBinding.GraphQL);

    if (graphQlLimitsConfig.EnableRateLimiting)
    {
        graphQlEndpoint.RequireRateLimiting(graphQlRateLimiterPolicy);
    }

    app.MapFallbackToFile("index.html");

    if (args is not ["schema", ..])
    {
        await app.RunAsync();
        return;
    }

    // This offline command parser writes bad arguments and exception details directly to
    // the console. Only successful schema, list and help output is intended for the operator.
    var output = Console.Out;
    var error = Console.Error;
    using var commandOutput = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
    try
    {
        Console.SetOut(commandOutput);
        Console.SetError(TextWriter.Null);
        Environment.ExitCode = app.RunWithGraphQLCommands(args);
    }
    finally
    {
        Console.SetOut(output);
        Console.SetError(error);
    }

    if (Environment.ExitCode != 0)
        OperationalDiagnostic.Write(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup"),
            DiagnosticCode.RequestFailed, DiagnosticOperation.GraphQL);
    else if (args is [_, "print" or "list", ..] or [_, "--help" or "-h"]
             or [_, "export", "--help" or "-h"])
        await output.WriteAsync(commandOutput.ToString());
});
