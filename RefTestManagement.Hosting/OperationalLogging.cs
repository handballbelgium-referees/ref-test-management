using System.ComponentModel.DataAnnotations;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Handball.Belgium.RefTestManagement.Hosting;

public enum HostRole { Api, Worker }

/// <summary>Mandatory before reading deployment settings, including in the migration host.</summary>
public sealed class OperationalLogging
{
    private CancellationToken _stopping;

    internal OperationalLogging() { }

    public static WebApplicationBuilder CreateApiBuilder(string[] args, TextWriter? output = null, TextWriter? error = null)
    {
        // The generic web host snapshots these options during CreateBuilder. A failure page
        // runs outside application middleware, so applying policy after construction is too late.
        // A trailing option without a value may consume the next token. Keep the mandatory
        // capture override last, even for command-line help and malformed arguments.
        var builder = WebApplication.CreateBuilder([.. args, "--detailedErrors=false", "--captureStartupErrors=false"]);
        Configure(builder.Logging, HostRole.Api, output, error);
        return builder;
    }

    public static void Configure(ILoggingBuilder logging, HostRole role, TextWriter? output = null, TextWriter? error = null)
    {
        // Keep configured level filters and reload, but remove every default state/exception renderer.
        logging.ClearProviders();
        logging.AddProvider(new OperationalConsoleProvider(role, output ?? Console.Out, error ?? Console.Error));
    }

    /// <summary>Even builder/configuration failures happen inside this boundary, before DI is available.</summary>
    public static async Task RunAsync(HostRole role, Func<OperationalLogging, Task> run)
    {
        var signals = new OperationalLogging();
        try
        {
            await run(signals);
        }
        catch (HostAbortedException)
        {
            // EF tools terminate discovery at HostBuilt. The tooling owns that exception.
            throw;
        }
        catch (OperationCanceledException) when (signals._stopping.IsCancellationRequested)
        {
            // Normal cancellation during shutdown is not a failed startup.
        }
        catch (Exception failure)
        {
            Environment.ExitCode = 1;
            var code = failure is OptionsValidationException or ValidationException or FormatException or ArgumentException
                ? DiagnosticCode.ConfigInvalid
                : OperationalDiagnostic.Classify(failure, DiagnosticCode.StartupFailed);
            using var provider = new OperationalConsoleProvider(role, Console.Out, Console.Error);
            var operation = failure is MailConfigurationException mail ? mail.Field switch
            {
                MailField.BaseUrl => DiagnosticOperation.MailBaseUrl,
                MailField.LogoBaseUrl => DiagnosticOperation.MailLogoBaseUrl,
                MailField.BrevoApiUrl => DiagnosticOperation.MailBrevoApiUrl,
                MailField.ApplicationOrigin => DiagnosticOperation.MailApplicationOrigin,
                MailField.LogoOrigin => DiagnosticOperation.MailLogoOrigin,
                _ => DiagnosticOperation.MailTrust
            } : DiagnosticOperation.Startup;
            OperationalDiagnostic.Write(provider.CreateLogger("Startup"), code, operation,
                level: LogLevel.Critical);
        }
    }

    public void Observe(IHost host)
    {
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
        _stopping = lifetime.ApplicationStopping;
        lifetime.ApplicationStarted.Register(() => logger.LogInformation("Host ready"));
        lifetime.ApplicationStopping.Register(() => logger.LogInformation("Host stopping"));
    }

    /// <summary>Register before forwarded headers, authentication and routing in every environment.</summary>
    public static void UseRequestBoundary(IApplicationBuilder app)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Request");
        app.Use((HttpContext context, RequestDelegate next) => ExecuteAsync(context, next, logger));
    }

    internal static async Task ExecuteAsync(HttpContext context, RequestDelegate next, ILogger logger)
    {
        using var scope = DiagnosticReference.Begin();
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (Exception failure)
        {
            var refused = failure is BadHttpRequestException { StatusCode: >= 400 and < 500 };
            var status = refused ? ((BadHttpRequestException)failure).StatusCode : StatusCodes.Status500InternalServerError;
            var code = refused ? DiagnosticCode.ValidationRefused :
                OperationalDiagnostic.Classify(failure, DiagnosticCode.RequestFailed);
            OperationalDiagnostic.Write(logger, code, DiagnosticOperation.Request,
                refused ? DiagnosticOutcome.Refused : DiagnosticOutcome.Failed,
                refused ? LogLevel.Warning : LogLevel.Error, status: status);

            if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested)
            {
                // In particular, never append an error or debug page to an active event stream.
                context.Abort();
                return;
            }

            var hsts = context.Response.Headers.StrictTransportSecurity;
            context.Response.Clear();
            if (context.Request.IsHttps && hsts.Count != 0)
                context.Response.Headers.StrictTransportSecurity = hsts;
            context.Response.StatusCode = status;
            context.Response.ContentLength = 0;
            context.Response.Headers.CacheControl = "no-store";
        }
    }
}
