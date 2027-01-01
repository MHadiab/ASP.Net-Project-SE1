using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Events;
using Ledger_and_Inventory_Service.Services;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Ledger_and_Inventory_Service.Validators;
using FluentValidation;
using Ledger_and_Inventory_Service.BackgroundServices;
using Ledger_and_Inventory_Service.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Ledger_and_Inventory_Service.Security;
using Microsoft.AspNetCore.Cors.Infrastructure;

//import .env file
try { DotNetEnv.Env.TraversePath().Load(); }
catch (FileNotFoundException) { }

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddServiceAuthentication(builder.Configuration, builder.Environment);

//overrides the default logs and displays the log as JSON in the console.
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();

var fundingRequested = builder.Configuration.GetValue<bool>("StagingFunding:Run");
if (fundingRequested && !builder.Environment.IsStaging())
    throw new InvalidOperationException("Staging funding is only available in the Staging environment.");
var connectionString =
    (fundingRequested ? builder.Configuration["STAGING_FUNDING_CONNECTION_STRING"]
        : builder.Configuration.GetConnectionString("Default"))
    ?? throw new InvalidOperationException(
        fundingRequested ? "STAGING_FUNDING_CONNECTION_STRING is not set" : "ConnectionStrings__Default is not set");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("The database connection string must not be empty.");
//postgres
builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseNpgsql(connectionString));

//JSON
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy =
            JsonNamingPolicy.SnakeCaseLower;
        options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
    })
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = ctx =>
        {
            var problem = new ProblemDetails
            {
                Type = "https://errors.labbank.example/error-validation",
                Title = "Validation failed",
                Status = 400,
                Detail = "The request body or parameters are invalid."
            };
            problem.Extensions["code"] = "ERROR_VALIDATION";
            problem.Extensions["correlation_id"] = ctx.HttpContext.TraceIdentifier;
            problem.Extensions["errors"] = ctx.ModelState
                .Where(kv => kv.Value?.Errors.Count > 0)
                .Select(kv => new { field = kv.Key, message = kv.Value!.Errors[0].ErrorMessage });

            return new ObjectResult(problem)
            {
                StatusCode = 400,
                ContentTypes = { "application/problem+json" }
            };
        };
    });



builder.Services.AddScoped<IHoldService, HoldService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IPostingService, PostingService>();
builder.Services.AddScoped<IdempotencyService>();
builder.Services.AddHostedService<IdempotencyRetentionWorker>();
builder.Services.AddScoped<StagingFundingService>();
builder.Services.AddScoped<ReverseService>();
builder.Services.AddScoped<ReversalApprovalService>();
builder.Services.AddHttpClient<IApprovalClient, ApprovalClient>();
builder.Services.AddScoped<OperationInquiryService>();
builder.Services.AddScoped<IHoldQueryService, HoldQueryService>();
builder.Services.AddOptions<OutboxOptions>()
    .Bind(builder.Configuration.GetSection("Outbox"))
    .Configure(options =>
    {
        options.RabbitMqUrl = builder.Configuration["RABBITMQ_URL"] ?? "";
        options.Enabled = builder.Configuration.GetValue<bool?>("Outbox:Enabled")
            ?? !string.IsNullOrWhiteSpace(options.RabbitMqUrl);
    })
    .Validate(options => options.PollIntervalMs > 0 && options.PublishTimeoutMs > 0,
        "Outbox polling interval and publish timeout must be positive.")
    .Validate(options => !options.Enabled || Uri.TryCreate(options.RabbitMqUrl, UriKind.Absolute, out var uri)
        && uri.Scheme is "amqp" or "amqps", "RABBITMQ_URL must be an AMQP URL when the relay is enabled.")
    .ValidateOnStart();
builder.Services.AddSingleton<IEventPublisher, RabbitMqEventPublisher>();
builder.Services.AddScoped<OutboxDispatcher>();
builder.Services.AddHostedService<OutboxRelay>();
builder.Services.AddScoped<ICaptureService, CaptureService>();
builder.Services.AddScoped<IJournalEntriesService, JournalEntriesService>();
builder.Services.AddScoped<IJournalService, JournalService>();
builder.Services.AddScoped<TrialBalanceService>();
builder.Services.AddScoped<IBalanceService, BalanceService>();
builder.Services.AddScoped<ILedgerAccountService, LedgerAccountService>();
builder.Services.AddScoped<IStatementService, StatementService>();



builder.Services.Configure<HoldExpiryOptions>(
    builder.Configuration.GetSection("HoldExpiry"));
builder.Services.AddScoped<IHoldExpiryService, HoldExpiryService>();
builder.Services.AddHostedService<HoldExpiryWorker>();

//Validators
builder.Services.AddValidatorsFromAssemblyContaining<CreateHoldValidator>();
builder.Services.AddValidatorsFromAssemblyContaining<ReleaseHoldValidator>();

//Global Exception Handler
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

//swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.OpenApiInfo
    {
        Title = "LabBank S2 Ledger and Balance", Version = "3.0.0"
    });
    options.AddSecurityDefinition("ServiceToken", new Microsoft.OpenApi.OpenApiSecurityScheme
    {
        Type = Microsoft.OpenApi.SecuritySchemeType.Http, Scheme = "bearer",
        Description = "Opaque service token issued by S2. Never enter tokens into public Swagger instances."
    });
    options.AddSecurityRequirement(document => new Microsoft.OpenApi.OpenApiSecurityRequirement
    {
        [new Microsoft.OpenApi.OpenApiSecuritySchemeReference("ServiceToken", document)] = []
    });
});

//CORS: only the Blazor frontend (src/Frontend), never "*". Its origin comes from configuration, for example
//Cors__AllowedOrigins__0=http://localhost:5200 (use the port your Blazor app really runs on). Empty = nobody.
builder.Services.AddCors();
builder.Services.AddOptions<CorsOptions>()
    .Configure<IConfiguration, IHostEnvironment>((options, configuration, environment) =>
    {
        var allowedOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()?.ToList()
                             ?? new List<string>();
        if (allowedOrigins.Any(origin => origin.Trim() == "*"))
        {
            throw new InvalidOperationException("Cors:AllowedOrigins must list exact origins, not \"*\".");
        }

        if (environment.IsDevelopment())
        {
            allowedOrigins.Add("http://localhost:8088");
        }

        options.AddPolicy("Frontend", policy => policy
            .WithOrigins(allowedOrigins.ToArray())
            .AllowAnyHeader()
            .AllowAnyMethod()
            .WithExposedHeaders("X-Correlation-ID"));
    })
    .ValidateOnStart();


var app = builder.Build();
// Create/upgrade the schema before anything else touches the database.
if (app.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    await DatabaseMigrator.MigrateAsync(app.Services, app.Logger);
}
await using (var scope = app.Services.CreateAsyncScope())
{
    await SystemAccountSeed.EnsureAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>());
}
if (fundingRequested)
{
    var accountId = app.Configuration.GetValue<Guid>("StagingFunding:AccountId");
    var operationId = app.Configuration.GetValue<Guid>("StagingFunding:OperationId");
    var amount = app.Configuration.GetValue<long>("StagingFunding:Amount");
    await using var scope = app.Services.CreateAsyncScope();
    var result = await scope.ServiceProvider.GetRequiredService<StagingFundingService>()
        .FundAsync(new StagingFundingRequest(accountId, amount, operationId));
    Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    }));
    return;
}
if (app.Configuration.GetValue<bool>("SeedDemo"))
{
    if (!app.Environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            "Demo seeding is only available in Development.");
    }

    await using var scope = app.Services.CreateAsyncScope();

    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var postingService =
        scope.ServiceProvider.GetRequiredService<IPostingService>();

    await LedgerDemoSeed.RunAsync(db, postingService);
}

if (app.Configuration.GetValue<bool>("Monitoring:Enabled"))
{
    app.UseRouting();
    Ledger_and_Inventory_Service.Monitoring.RedMetrics.Install(app);
}
app.UseCors("Frontend");
app.UseExceptionHandler();
app.Use(async (context, next) =>
{
    var header = context.Request.Headers["X-Correlation-ID"];
    if (header.Count > 1 || header.Count == 1 && (string.IsNullOrWhiteSpace(header[0]) || header[0]!.Length > 64))
        throw new AppException("ERROR_VALIDATION", 400, "Invalid X-Correlation-ID");
    if (header.Count == 1) context.TraceIdentifier = header[0]!;
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Correlation-ID"] = context.TraceIdentifier;
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Task.CompletedTask;
    });
    await next(context);
});
app.UseBodySizeLimit();
app.UseAuthentication();
app.UseAuthorization();
if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Swagger:Enabled"))
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
app.MapControllers();
app.Run();

public partial class Program { }
