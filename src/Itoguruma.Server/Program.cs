using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using Itoguruma.Core;
using Itoguruma.Server;
using ModelContextProtocol.Server;

StartupExceptionReporter.Register();
try
{
    return await RunServerAsync(args);
}
catch (Exception exception)
{
    StartupExceptionReporter.Report(exception);
    return 1;
}

static async Task<int> RunServerAsync(string[] args)
{
    AppLocalization.ConfigureFromEnvironment();

    var configDirectory = GetOption(args, "--config-dir") ?? AppContext.BaseDirectory;
    var logDirectory = GetOption(args, "--log-dir") ?? Path.Combine(AppContext.BaseDirectory, "logs");
    Directory.CreateDirectory(logDirectory);
    StartupExceptionReporter.UseLogDirectory(logDirectory);
    var logPath = Path.Combine(logDirectory, $"itoguruma-server-{DateTimeOffset.Now:yyyyMMdd}.log");
    using var logStream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
    using var logWriter = new StreamWriter(logStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
    {
        AutoFlush = true
    };
    var synchronizedLogWriter = TextWriter.Synchronized(logWriter);
    Console.SetOut(synchronizedLogWriter);
    Console.SetError(synchronizedLogWriter);
    // Do not wait for the temporary folder: every agent depends on this server, and it can start without the folder.
    var temp = TempDirectory.EnsureAvailable(TimeSpan.Zero);
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = configDirectory
    });
    builder.Logging.ClearProviders();
    builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
    var serverUrl = builder.Configuration["Itoguruma:ServerUrl"]
        ?? throw new InvalidOperationException("Itoguruma:ServerUrl is required.");
    if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var serverUri)
        || !serverUri.IsLoopback
        || serverUri.Scheme != Uri.UriSchemeHttp
        || serverUri.AbsolutePath != "/")
    {
        throw new InvalidOperationException("Itoguruma:ServerUrl must be an HTTP loopback origin without a path.");
    }
    var databasePath = builder.Configuration["Itoguruma:DatabasePath"]
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Itoguruma", "messages.db");
    var singleInstanceWaitSecondsText = builder.Configuration["Itoguruma:SingleInstanceWaitSeconds"]
        ?? "5";
    if (!int.TryParse(singleInstanceWaitSecondsText, out var singleInstanceWaitSeconds)
        || singleInstanceWaitSeconds is < 0 or > 60)
    {
        throw new InvalidOperationException("Itoguruma:SingleInstanceWaitSeconds must be between 0 and 60.");
    }
    var tokenStore = new WindowsCredentialTokenStore(GetOption(args, "--credential-target"));
    var authenticationCredential = tokenStore.Read();
    if (authenticationCredential is null)
    {
        throw new InvalidOperationException("Itoguruma:AuthenticationToken is required.");
    }

    var singleInstanceWait = TimeSpan.FromSeconds(singleInstanceWaitSeconds);
    using var endpointInstance = await AcquireMutexAsync(
        ServerSingleInstance.ForEndpoint(serverUrl), singleInstanceWait);
    if (endpointInstance is null) return 1;

    using var databaseInstance = await AcquireMutexAsync(
        ServerSingleInstance.ForDatabase(databasePath), singleInstanceWait);
    if (databaseInstance is null) return 1;

    builder.WebHost.UseUrls(serverUrl);
    var crRoot = builder.Configuration["Itoguruma:CrRoot"];
    var changeRequestValidator = string.IsNullOrWhiteSpace(crRoot) ? null : new ChangeRequestValidator(crRoot);
    var hataoriUri = ReadHataoriUri(builder.Configuration["Itoguruma:HataoriMcpUrl"]);
    builder.Services.AddHttpClient(nameof(HataoriTaskRegistry));
    builder.Services.AddSingleton(provider => new MessagingService(
        new SqliteMessageStore(databasePath, logger: provider.GetRequiredService<ILogger<SqliteMessageStore>>()),
        changeRequestValidator,
        hataoriUri is null ? null : new HataoriTaskRegistry(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(HataoriTaskRegistry)),
            hataoriUri, provider.GetRequiredService<ILogger<HataoriTaskRegistry>>())));
    builder.Services.AddSingleton<IUserTokenStore>(tokenStore);
    builder.Services.AddSingleton<AuthenticationTokenService>();
    builder.Services
        .AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = "itoguruma", Version = ProductInfo.Version };
            options.ServerInstructions = ItogurumaPrompts.ServerInstructions;
        })
        .WithHttpTransport(options => options.Stateless = true)
        .WithTools<ItogurumaTools>()
        .WithPrompts<ItogurumaPrompts>();

    var app = builder.Build();
    await app.Services.GetRequiredService<MessagingService>().InitializeAsync();
    app.Logger.LogInformation(AppLocalization.Text("[Startup] Itoguruma server starting at {ServerUrl}", "[起動] Itogurumaサーバーを開始します: {ServerUrl}"), serverUrl);
    if (temp.UsedFallback)
    {
        app.Logger.LogWarning(AppLocalization.Text(
            "[Startup] The temporary folder is not available; using the Windows default folder for this run",
            "[起動] 一時フォルダーを使えないため、今回はWindows標準の一時フォルダーを使います"));
    }
    app.Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments("/mcp"))
        {
            await next(context);
            return;
        }

        if (!IsAllowedOrigin(context.Request.Headers.Origin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var correlationId = Guid.NewGuid().ToString("N");
        context.Response.Headers["X-Itoguruma-Correlation-ID"] = correlationId;
        var remote = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var agent = SanitizeLogValue(context.Request.Headers.UserAgent.ToString(), 96);
        var generation = ReadRequestGeneration(context.Request.Headers);
        var generationMatches = generation.Id is not null && string.Equals(
            generation.Id, authenticationCredential.GenerationId, StringComparison.Ordinal);
        var authHeader = context.Request.Headers.Authorization;
        var (suppliedToken, authReason) = ParseBearer(authHeader);
        var authorized = suppliedToken is not null && FixedTimeTokenEquals(suppliedToken, authenticationCredential.Token);
        app.Logger.LogInformation(
            "AuthResult timestamp={Timestamp} correlationId={CorrelationId} remote={Remote} userAgent={UserAgent} expectedGeneration={ExpectedGeneration} requestGeneration={RequestGeneration} generationMatches={GenerationMatches} generationReason={GenerationReason} authorized={Authorized} authReason={AuthReason}",
            DateTimeOffset.UtcNow.ToString("O"), correlationId, remote, agent,
            authenticationCredential.GenerationId, generation.Id ?? "unavailable", generationMatches,
            generation.Reason, authorized, authReason);
        if (!authorized)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await next(context);
    });
    app.MapGet("/health", () => Results.Ok(new { status = "ok", version = ProductInfo.Version }));
    app.MapMcp("/mcp");
    await app.RunAsync();
    return 0;
}

static (string? Token, string Reason) ParseBearer(Microsoft.Extensions.Primitives.StringValues values)
{
    if (values.Count != 1) return (null, values.Count == 0 ? "missing" : "multiple");
    var value = values[0];
    if (string.IsNullOrEmpty(value)) return (null, "missing");
    if (value.Length > 263) return (null, "overlong");
    if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return (null, "scheme_invalid");
    var token = value[7..];
    if (token.Length is < 32 or > 256 || token.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        return (null, "format_invalid");
    return (token, "validated");
}

static bool FixedTimeTokenEquals(string supplied, string expected)
{
    var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
    var expectedBytes = Encoding.UTF8.GetBytes(expected);
    try { return suppliedBytes.Length == expectedBytes.Length && CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedBytes); }
    finally { CryptographicOperations.ZeroMemory(suppliedBytes); CryptographicOperations.ZeroMemory(expectedBytes); }
}

static (string? Id, string Reason) ReadRequestGeneration(Microsoft.AspNetCore.Http.IHeaderDictionary headers)
{
    const string name = "X-Itoguruma-Token-Generation";
    var values = headers[name];
    if (values.Count == 0) return (null, "missing");
    if (values.Count != 1) return (null, "multiple");
    var value = values[0];
    if (value is null || value.Length > 32) return (null, "overlong");
    if (value.Length != 32 || !Guid.TryParseExact(value, "N", out var id)) return (null, "format_invalid");
    return (id.ToString("N"), "validated");
}

static string SanitizeLogValue(string value, int maximumLength)
{
    if (value.Length > maximumLength) value = value[..maximumLength];
    return new string(value.Select(character => char.IsControl(character) ? '?' : character).ToArray());
}

// Hataori MCPのURLはHTTPのloopbackに限定します（ADR 0009）。未設定ならnullで、schema version 2のCRは拒否されます。
static Uri? ReadHataoriUri(string? value)
{
    if (string.IsNullOrWhiteSpace(value)) return null;
    if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsLoopback || uri.Scheme != Uri.UriSchemeHttp)
        throw new InvalidOperationException("Itoguruma:HataoriMcpUrl must be an HTTP loopback URL.");
    return uri;
}

static string? GetOption(string[] arguments, string name)
{
    var index = Array.IndexOf(arguments, name);
    return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
}

static bool IsAllowedOrigin(string? origin)
{
    if (string.IsNullOrWhiteSpace(origin)) return true;
    return Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback;
}

static async Task<Mutex?> AcquireMutexAsync(string name, TimeSpan timeout)
{
    var stopwatch = Stopwatch.StartNew();
    while (true)
    {
        var instance = new Mutex(initiallyOwned: true, name, out var createdNew);
        if (createdNew) return instance;
        instance.Dispose();
        if (stopwatch.Elapsed >= timeout) return null;
        await Task.Delay(TimeSpan.FromMilliseconds(250));
    }
}

internal static class StartupExceptionReporter
{
    private static readonly TextWriter StandardError = Console.Error;
    private static readonly object SyncRoot = new();
    private static string? _logDirectory;

    public static void Register()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            if (eventArgs.ExceptionObject is Exception exception) Report(exception);
        };
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            Report(eventArgs.Exception);
            eventArgs.SetObserved();
        };
    }

    /// <summary>
    /// Also records failures in the configured log directory. The user profile copy alone is lost
    /// when Windows signs the user in with a temporary profile.
    /// </summary>
    public static void UseLogDirectory(string logDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        lock (SyncRoot)
        {
            _logDirectory = logDirectory;
        }
    }

    public static void Report(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var message = $"{DateTimeOffset.Now:O} [E] [FatalStartup] {exception} Program.cs（{exception.TargetSite?.Name ?? "unknown"}）";

        lock (SyncRoot)
        {
            TryWriteStandardError(message);
            if (_logDirectory is not null) TryWriteFatalLog(() => _logDirectory, message);
            TryWriteFatalLog(GetProfileLogDirectory, message);
        }
    }

    private static void TryWriteStandardError(string message)
    {
        try
        {
            StandardError.WriteLine(message);
            StandardError.Flush();
        }
        catch (Exception)
        {
            // The fallback file remains available when standard error cannot be written.
        }
    }

    private static string GetProfileLogDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Itoguruma",
        "logs");

    private static void TryWriteFatalLog(Func<string> getDirectory, string message)
    {
        try
        {
            var directory = getDirectory();
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"itoguruma-server-fatal-{DateTimeOffset.Now:yyyyMMdd}.log");
            File.AppendAllText(path, message + Environment.NewLine, new UTF8Encoding(false));
        }
        catch (Exception)
        {
            // Reporting must not replace the original startup failure with another exception.
        }
    }
}
