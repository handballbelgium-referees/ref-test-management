using System.Diagnostics;
using System.Net;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ApiDiagnosticBoundaryTests
{
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task ServerProjectsUnexpectedFaultsAndPreservesOrdinaryResponses(string environment)
    {
        var ct = TestContext.Current.CancellationToken;
        using var capture = new DiagnosticCapture();
        var builder = OperationalLogging.CreateApiBuilder(["--environment=" + environment], capture.Stdout, capture.Stderr);
        Assert.Equal(environment, builder.Environment.EnvironmentName);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        new OperationalLogging().Observe(app);
        app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.XContentTypeOptions = "nosniff";
                return Task.CompletedTask;
            });
            return next(context);
        });
        OperationalLogging.UseRequestBoundary(app);
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Request");
        app.Run(context =>
        {
            switch (context.Request.Path.Value)
            {
                case "/conflict":
                    context.Response.StatusCode = 409;
                    return context.Response.WriteAsync("CONCURRENT_MODIFICATION");
                case "/limit":
                    context.Response.StatusCode = 429;
                    return Task.CompletedTask;
                case "/redirect":
                    context.Response.Redirect("/welcome");
                    return Task.CompletedTask;
                case "/bad":
                    throw new BadHttpRequestException(DiagnosticCapture.Marker, 400);
            }
            using var scope = logger.BeginScope("Request {Input}", DiagnosticCapture.Marker);
            using var activity = new Activity(DiagnosticCapture.Marker).Start();
            activity.AddBaggage("input", DiagnosticCapture.Marker);
            activity.SetTag("url", DiagnosticCapture.Marker);
            context.TraceIdentifier = DiagnosticCapture.Marker;
            context.Response.Headers.Location = DiagnosticCapture.Marker;
            logger.LogWarning(new Exception(DiagnosticCapture.Mailbox), "Unreviewed {Input}", DiagnosticCapture.Marker);
            throw new InvalidOperationException(DiagnosticCapture.Marker);
        });
        await app.StartAsync(ct);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Input", DiagnosticCapture.Mailbox);
        var path = "/" + DiagnosticCapture.Marker + "?returnUrl=" + DiagnosticCapture.Marker;
        using var failed = await client.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Empty(await failed.Content.ReadAsByteArrayAsync(ct));
        Assert.Null(failed.Headers.Location);
        Assert.True(failed.Headers.CacheControl?.NoStore == true);
        Assert.True(failed.Headers.Contains("X-Content-Type-Options"));
        Assert.True(capture.Error.Contains("code=REQUEST_FAILED", StringComparison.Ordinal));

        using var bad = await client.GetAsync("/bad", ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Empty(await bad.Content.ReadAsByteArrayAsync(ct));
        Assert.True(capture.Output.Contains("code=VALIDATION_REFUSED", StringComparison.Ordinal));
        using var conflict = await client.GetAsync("/conflict", ct);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("CONCURRENT_MODIFICATION", await conflict.Content.ReadAsStringAsync(ct));
        using var limited = await client.GetAsync("/limit", ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        using var redirect = await client.GetAsync("/redirect", ct);
        Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
        Assert.Equal("/welcome", redirect.Headers.Location?.OriginalString);
        await app.StopAsync(ct);
        Assert.True(capture.Output.Contains("event=HOST_READY", StringComparison.Ordinal));
        Assert.True(capture.Output.Contains("event=HOST_STOPPING", StringComparison.Ordinal));
        Assert.False(capture.Leaked);
    }

    [Fact]
    public async Task StartedStreamIsAbortedWithoutWritingAndTheRequestReferenceIsRestored()
    {
        using var capture = new DiagnosticCapture();
        using var outer = DiagnosticReference.Begin();
        var previous = DiagnosticReference.Current;
        var context = new DefaultHttpContext();
        var lifetime = new Lifetime();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Features.Set<IHttpResponseFeature>(new StartedResponse());
        using var stream = new MemoryStream();
        context.Response.Body = stream;
        DiagnosticReference? inside = null;
        await OperationalLogging.ExecuteAsync(context, async _ =>
        {
            inside = DiagnosticReference.Current;
            await Task.Yield();
            throw new Exception(DiagnosticCapture.Mailbox);
        }, capture);
        Assert.True(lifetime.Aborted);
        Assert.Equal(0, stream.Length);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.NotNull(inside);
        Assert.NotSame(previous, inside);
        Assert.Same(previous, DiagnosticReference.Current);
        Assert.False(capture.Leaked);
        Assert.True(Equals(inside.Value, Assert.Single(capture.Entries).Fields["Reference"]));
    }

    [Fact]
    public async Task ClientDisconnectDoesNotProduceAFalseFailure()
    {
        using var capture = new DiagnosticCapture();
        var context = new DefaultHttpContext();
        var lifetime = new Lifetime { RequestAborted = new CancellationToken(true) };
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        await OperationalLogging.ExecuteAsync(context, _ => Task.FromCanceled(lifetime.RequestAborted), capture);
        Assert.True(lifetime.Aborted);
        Assert.Empty(capture.Entries);
    }

    [Fact]
    public async Task DetailedStartupErrorsCannotReplaceTheApplicationWithAnExceptionPage()
    {
        using var capture = new DiagnosticCapture();
        var builder = OperationalLogging.CreateApiBuilder(
            ["--environment=Development", "--captureStartupErrors=true", "--detailedErrors=true", "--flag"],
            capture.Stdout, capture.Stderr);
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IStartupFilter>(new FailingStartup());
        await using var app = builder.Build();
        var failure = await Record.ExceptionAsync(() => app.StartAsync(TestContext.Current.CancellationToken));
        Assert.NotNull(failure);
        Assert.True(failure is InvalidOperationException);
        Assert.False(capture.Leaked);
    }

    private sealed class FailingStartup : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            _ => throw new InvalidOperationException(DiagnosticCapture.Marker);
    }

    private sealed class StartedResponse : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private sealed class Lifetime : IHttpRequestLifetimeFeature
    {
        public bool Aborted { get; private set; }
        public CancellationToken RequestAborted { get; set; }
        public void Abort() => Aborted = true;
    }
}
