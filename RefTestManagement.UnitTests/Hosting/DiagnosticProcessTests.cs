using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the published entry points and both OS streams with the real provider installed.</summary>
public sealed class DiagnosticProcessTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rtm-process-");
    private string Database => Path.Combine(_root.FullName, DiagnosticCapture.Marker + ".sqlite");

    [Theory]
    [InlineData("Api", "Production")]
    [InlineData("Worker", "Development")]
    public async Task InvalidModeIsContainedBeforeHostConstruction(string role, string environment)
    {
        var command = Command(role);
        command.Environment["DOTNET_ENVIRONMENT"] = environment;
        command.Environment["Hosting__Mode"] = DiagnosticCapture.Marker;

        var result = await RunAsync(command);

        result.AssertStartupFailure(role, "STARTUP_FAILED");
        Assert.False(File.Exists(Database));
    }

    [Fact]
    public async Task MigrationRejectsAnUnavailableDatabaseWithoutPrintingTheConnection()
    {
        var command = Command("Worker", "--migrate");
        command.Environment["ConnectionStrings__RefTestManagement"] =
            new SqliteConnectionStringBuilder { DataSource = Database, Mode = SqliteOpenMode.ReadOnly }.ToString();

        var result = await RunAsync(command);

        result.AssertStartupFailure("Worker", "PERSISTENCE_FAILED");
        Assert.False(result.Signal("MIGRATION_COMPLETED"));
        Assert.False(File.Exists(Database));
    }

    [Fact]
    public async Task OfflineNoticeCommandKeepsItsOwnUsageAndFailureExitCodes()
    {
        var command = Command("Api", "--check-privacy-notice", DiagnosticCapture.Marker);
        command.Environment.Remove("EmailTrust__ApplicationOrigin");
        var usage = await RunAsync(command);
        Assert.Equal(2, usage.ExitCode);
        Assert.True(usage.ErrorStartsWith("Use --check-privacy-notice"));

        // This isolated working directory intentionally contains no packaged translations.
        var missing = await RunAsync(Command("Api", "--check-privacy-notice"));
        Assert.Equal(1, missing.ExitCode);
        Assert.True(missing.ErrorStartsWith("Notice verification failed."));
        Assert.False(File.Exists(Database));
    }

    [Fact]
    public async Task RepeatedMigrationSupportsProxyValidationAndStartupOfTheSplitApi()
    {
        for (var pass = 0; pass < 2; pass++)
        {
            var command = Command("Worker", "--migrate");
            command.Environment.Remove("EmailTrust__ApplicationOrigin");
            var migration = await RunAsync(command);
            Assert.Equal(0, migration.ExitCode);
            Assert.True(migration.Signal("MIGRATION_COMPLETED"));
            Assert.False(migration.Signal("HOST_READY"));
            Assert.True(File.Exists(Database));
        }

        // Exercise the late forwarded-header checks after the database readiness gates.
        foreach (var list in new[] { "KnownProxies", "KnownNetworks" })
        {
            var invalid = Command("Api");
            invalid.Environment[$"ForwardedHeadersConfiguration__{list}__0"] = DiagnosticCapture.Marker;
            var refused = await RunAsync(invalid);
            refused.AssertStartupFailure("Api", "CONFIG_INVALID");
        }

        var malformed = await RunAsync(Command("Api", "schema", "export", "--" + DiagnosticCapture.Marker));
        Assert.NotEqual(0, malformed.ExitCode);
        Assert.True(malformed.ErrorCode("REQUEST_FAILED"));
        var usage = await RunAsync(Command("Api", "schema", "--help"));
        Assert.Equal(0, usage.ExitCode);
        Assert.True(usage.HasSchemaHelp);

        var api = await RunAsync(Command("Api"), stopWhenReady: true);
        Assert.True(api.Signal("HOST_READY"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(0, api.ExitCode);
            Assert.True(api.Signal("HOST_STOPPING"));
        }
    }

    [Theory]
    [InlineData("Api", "All", "EmailConfiguration__BaseUrl", "MailBaseUrl")]
    [InlineData("Worker", "Worker", "EmailConfiguration__BaseUrl", "MailBaseUrl")]
    [InlineData("Api", "Api", "EmailConfiguration__LogoBaseUrl", "MailLogoBaseUrl")]
    [InlineData("Worker", "Worker", "EmailConfiguration__LogoBaseUrl", "MailLogoBaseUrl")]
    [InlineData("Api", "Api", "EmailConfiguration__BrevoApiUrl", "MailBrevoApiUrl")]
    [InlineData("Api", "All", "EmailConfiguration__BrevoApiUrl", "MailBrevoApiUrl")]
    [InlineData("Api", "Api", "EmailConfiguration__BaseUrl", "MailBaseUrl")]
    [InlineData("Api", "All", "EmailConfiguration__LogoBaseUrl", "MailLogoBaseUrl")]
    [InlineData("Worker", "Worker", "EmailConfiguration__BrevoApiUrl", "MailBrevoApiUrl")]
    [InlineData("Worker", "Worker", "EmailTrust__ApplicationOrigin", "MailApplicationOrigin")]
    [InlineData("Api", "All", "EmailTrust__LogoOrigin", "MailLogoOrigin")]
    [InlineData("Api", "Api", "EmailTrust__Unexpected", "MailTrust")]
    public async Task UnsafeDestinationStopsBeforeReadinessOrMigration(
        string role, string mode, string key, string operation)
    {
        var command = Command(role);
        command.Environment["Hosting__Mode"] = mode;
        if (role == "Worker")
        {
            // Pass the split-mode prerequisites. A rejected destination must stop before Redis connection.
            command.Environment["State__Mode"] = "Shared";
            command.Environment["RedisConfiguration__Endpoint"] = "rediss://:test@127.0.0.1:1";
            command.Environment["PrivacyChallengeConfiguration__RateLimitBackend"] = "Redis";
            command.Environment["PrivacyChallengeConfiguration__HmacSecret"] = new string('x', 32);
        }
        command.Environment[key] = "http://" + DiagnosticCapture.Domain + "/" + DiagnosticCapture.Marker;
        var result = await RunAsync(command);
        result.AssertStartupFailure(role, "CONFIG_INVALID", operation);
        Assert.False(result.Signal("JOBS_FOUND"));
        Assert.False(result.Signal("MAIL_SENT"));
        Assert.False(File.Exists(Database));
    }

    [Theory]
    [InlineData("Api")]
    [InlineData("All")]
    public async Task MissingStaleOrReplacedApprovalRequiresACorrectedRestart(string mode)
    {
        const string replacement = "https://localhost:7039";
        var missing = Command("Api");
        missing.Environment["Hosting__Mode"] = mode;
        missing.Environment.Remove("EmailTrust__ApplicationOrigin");
        (await RunAsync(missing)).AssertStartupFailure("Api", "CONFIG_INVALID", "MailApplicationOrigin");

        var stale = Command("Api");
        stale.Environment["Hosting__Mode"] = mode;
        stale.Environment["EmailConfiguration__BaseUrl"] = replacement;
        (await RunAsync(stale)).AssertStartupFailure("Api", "CONFIG_INVALID", "MailBaseUrl");

        var conflict = Command("Api", "--EmailTrust:ApplicationOrigin=" + replacement);
        conflict.Environment["Hosting__Mode"] = mode;
        conflict.Environment["EmailConfiguration__BaseUrl"] = replacement;
        (await RunAsync(conflict)).AssertStartupFailure("Api", "CONFIG_INVALID", "MailApplicationOrigin");
        Assert.False(File.Exists(Database));

        var migration = await RunAsync(Command("Worker", "--migrate"));
        Assert.Equal(0, migration.ExitCode);
        var corrected = Command("Api");
        corrected.Environment["Hosting__Mode"] = mode;
        corrected.Environment["EmailConfiguration__BaseUrl"] = replacement;
        corrected.Environment["EmailTrust__ApplicationOrigin"] = replacement;
        var ready = await RunAsync(corrected, stopWhenReady: true);
        Assert.True(ready.Signal("HOST_READY"));
        Assert.False(ready.ErrorCode("CONFIG_INVALID"));
    }

    private ProcessStartInfo Command(string role, params string[] arguments)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var root = output;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "RefTestManagement.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var project = "RefTestManagement." + role;
        var assembly = Path.Combine(root.FullName, project, "bin", output.Parent!.Name, output.Name, project + ".dll");
        Assert.True(File.Exists(assembly), "Build the solution before running process tests.");
        var command = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = _root.FullName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        command.ArgumentList.Add(assembly);
        foreach (var argument in arguments)
            command.ArgumentList.Add(argument);

        // Never inherit a developer connection, user-secrets location, startup hook or live service.
        var env = command.Environment;
        env.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "DOTNET_ROOT", "ProgramFiles" })
            if (Environment.GetEnvironmentVariable(key) is { } value)
                env[key] = value;
        foreach (var key in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TMP", "TEMP", "TMPDIR" })
            env[key] = _root.FullName;
        env["DOTNET_ENVIRONMENT"] = "Development";
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        env["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        env["Hosting__Mode"] = role;
        env["DatabaseProvider"] = "SQLite";
        env["ConnectionStrings__RefTestManagement"] =
            new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString();
        env["Logging__LogLevel__Default"] = "Trace";
        env["Identity__Auth0__Domain"] = "127.0.0.1";
        env["Identity__Auth0__Audience"] = DiagnosticCapture.Marker;
        env["Identity__Auth0__ClientId"] = DiagnosticCapture.Marker;
        env["Identity__Auth0__ClientSecret"] = DiagnosticCapture.Marker;
        env["RulesQuestions__Url"] = "http://127.0.0.1:1/" + DiagnosticCapture.Marker;
        env["EmailConfiguration__BaseUrl"] = "https://exam.example.invalid";
        env["EmailTrust__ApplicationOrigin"] = "https://exam.example.invalid";
        env["PrivacyConfiguration__ControllerName"] = DiagnosticCapture.Marker;
        env["PrivacyConfiguration__ControllerAddress"] = DiagnosticCapture.Marker;
        env["PrivacyConfiguration__ContactEmail"] = DiagnosticCapture.Mailbox;
        return command;
    }

    private static async Task<Result> RunAsync(ProcessStartInfo command, bool stopWhenReady = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        using var child = Process.Start(command)!;
        using var capture = new DiagnosticCapture();
        try
        {
            // Drain both pipes concurrently. A verbose migration can fill a pipe before exit.
            var error = child.StandardError.ReadToEndAsync(ct);
            while (await child.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                capture.Stdout.WriteLine(line);
                if (!stopWhenReady || !line.Contains("event=HOST_READY", StringComparison.Ordinal))
                    continue;

                stopWhenReady = false;
                if (OperatingSystem.IsWindows())
                {
                    // A headless Windows child has no isolated console to receive Ctrl+C.
                    child.Kill();
                }
                else
                {
                    using var signal = Process.Start(new ProcessStartInfo("/bin/kill")
                    {
                        UseShellExecute = false,
                        ArgumentList = { "-TERM", child.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                    })!;
                    await signal.WaitForExitAsync(ct);
                    Assert.Equal(0, signal.ExitCode);
                }
            }
            await child.WaitForExitAsync(ct);
            capture.Stderr.Write(await error);
            Assert.False(capture.Leaked);
            return new Result(child.ExitCode, capture.Output, capture.Error);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    // Keep captured strings out of assertion arguments, including on regressions.
    private sealed class Result(int exitCode, string output, string error)
    {
        public int ExitCode => exitCode;
        public bool Signal(string name) => output.Contains("event=" + name, StringComparison.Ordinal);
        public bool ErrorCode(string code) => error.Contains("code=" + code, StringComparison.Ordinal);
        public bool HasSchemaHelp => output.Contains("export", StringComparison.OrdinalIgnoreCase);
        public bool ErrorStartsWith(string text) => error.StartsWith(text, StringComparison.Ordinal);

        public void AssertStartupFailure(string role, string code, string operation = "Startup")
        {
            Assert.Equal(1, ExitCode);
            Assert.True(error.Contains("host=" + role, StringComparison.Ordinal));
            Assert.True(error.Contains("code=" + code, StringComparison.Ordinal));
            Assert.True(error.Contains("operation=" + operation + " ", StringComparison.Ordinal));
            Assert.False(Signal("HOST_READY"));
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
