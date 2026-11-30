
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Claims;
using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using SkyMate.API.Swagger;
using SkyMate.API.ExceptionHandling;
using SkyMate.API.Security;
using SkyMate.Application.Interfaces.Chatbot;
using SkyMate.Infrastructure;
using SkyMate.Infrastructure.AI;
using SkyMate.Infrastructure.Authentication;
using SkyMate.Infrastructure.Identity;
using SkyMate.Infrastructure.Persistence;

namespace SkyMate.API;

/// <summary>Configures and starts the SkyMate API and its middleware pipeline.</summary>
public partial class Program
{
    /// <summary>Builds the web host, configures services, and starts the API.</summary>
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        if (builder.Environment.IsDevelopment() &&
            string.IsNullOrWhiteSpace(builder.Configuration["Jwt:SigningKey"]))
        {
            // Load local secrets when no signing key is configured, keeping it out of source control.
            builder.Configuration.AddUserSecrets<Program>(optional: true);
        }

        var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>()
            ?? throw new InvalidOperationException("JWT configuration section 'Jwt' is missing.");
        try
        {
            jwtOptions.Validate();
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException(
                $"{exception.Message} Current environment: '{builder.Environment.EnvironmentName}'. " +
                "For local development, run with the 'http' or 'https' launch profile so User Secrets are loaded. " +
                "For other environments, set Jwt__SigningKey as an environment variable.",
                exception);
        }

        var rateLimitOptions = builder.Configuration.GetSection(SensitiveRateLimitOptions.SectionName)
            .Get<SensitiveRateLimitOptions>() ?? new SensitiveRateLimitOptions();
        if (!rateLimitOptions.IsValid)
            throw new InvalidOperationException("RateLimiting:Auth permit counts and window minutes must be positive and within supported limits.");

        // Optionally share Identity token keys across deployments or instances using a private writable directory.
        var dataProtection = builder.Services.AddDataProtection();
        var dataProtectionApplicationName = builder.Configuration["DataProtection:ApplicationName"];
        if (!string.IsNullOrWhiteSpace(dataProtectionApplicationName))
            dataProtection.SetApplicationName(dataProtectionApplicationName);
        var configuredKeyPath = builder.Configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(configuredKeyPath))
        {
            var keyPath = Path.GetFullPath(Path.IsPathRooted(configuredKeyPath)
                ? configuredKeyPath
                : Path.Combine(builder.Environment.ContentRootPath, configuredKeyPath));
            Directory.CreateDirectory(keyPath);
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keyPath));
        }

        builder.Services
            .AddControllers()
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
            });

        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<AssistantExceptionHandler>();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                var policyName = context.HttpContext.GetEndpoint()?.Metadata
                    .GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new { code = policyName == "assistant-message" ? "assistant_rate_limited" : "auth_rate_limited" },
                    cancellationToken);
            };
            options.AddPolicy("assistant-message", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.User.FindFirstValue("sub") ??
                    context.Connection.RemoteIpAddress?.ToString() ??
                    "anonymous",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
            AddSensitivePolicy(options, "auth-register", rateLimitOptions.RegisterPermits, TimeSpan.FromMinutes(rateLimitOptions.RegisterWindowMinutes));
            AddSensitivePolicy(options, "auth-login", rateLimitOptions.LoginPermits, TimeSpan.FromMinutes(rateLimitOptions.LoginWindowMinutes));
            AddSensitivePolicy(options, "auth-google", rateLimitOptions.GooglePermits, TimeSpan.FromMinutes(rateLimitOptions.GoogleWindowMinutes));
            AddSensitivePolicy(options, "auth-email", rateLimitOptions.EmailPermits, TimeSpan.FromMinutes(rateLimitOptions.EmailWindowMinutes));
            AddSensitivePolicy(options, "auth-password", rateLimitOptions.PasswordPermits, TimeSpan.FromMinutes(rateLimitOptions.PasswordWindowMinutes));
            AddSensitivePolicy(options, "auth-refresh", rateLimitOptions.RefreshPermits, TimeSpan.FromMinutes(rateLimitOptions.RefreshWindowMinutes));
        });
        builder.Services.AddCors(options => options.AddPolicy("ConfiguredCors", policy =>
        {
            var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
            if (allowedOrigins.Length > 0)
            {
                policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod();
            }
        }));

        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddOptions<EmailSenderOptions>()
            .Validate(options => !builder.Environment.IsProduction() || options.IsProductionConfigured,
                "Production email requires authenticated SMTP credentials, TLS, an authorized sender, and an HTTPS non-local Email:PublicBaseUrl.")
            .ValidateOnStart();
        builder.Services.AddOptions<GoogleAuthOptions>()
            .Validate(options => !builder.Environment.IsProduction() || !string.IsNullOrWhiteSpace(options.ClientId),
                "Production Google authentication requires the Google Web/server ID in Google:ClientId.")
            .ValidateOnStart();
        builder.Services.AddHttpClient<IAssistantLlmClient, GeminiAssistantLlmClient>(client =>
        {
            client.BaseAddress = new Uri("https://generativelanguage.googleapis.com/");
            // GeminiAssistantLlmClient applies a per-request timeout that can distinguish
            // provider timeouts from caller cancellation.
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        // Bearer middleware validates the token before a controller handles the request.
        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.SaveToken = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtOptions.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwtOptions.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(
                        System.Text.Encoding.UTF8.GetBytes(jwtOptions.SigningKey)),
                    ValidateLifetime = true,
                    // Allow a small clock difference while still rejecting expired tokens.
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = "sub",
                    RoleClaimType = "role"
                };
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = async context =>
                    {
                        // JWTs are stateless until expiry. Reject tokens whose account was deleted so
                        // account deletion also invalidates already-issued access tokens immediately.
                        var rawUserId = context.Principal?.FindFirst("sub")?.Value;
                        if (!int.TryParse(rawUserId, NumberStyles.None, CultureInfo.InvariantCulture, out var userId))
                        {
                            context.Fail("The account is unavailable.");
                            return;
                        }

                        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                        if (!await db.Users.AnyAsync(user => user.Id == userId, context.HttpContext.RequestAborted))
                            context.Fail("The account is unavailable.");
                    }
                };
            });
        builder.Services.AddAuthorization();

        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "SkyMate API", Version = "v1" });
            var xmlDocumentation = Path.ChangeExtension(typeof(Program).Assembly.Location, ".xml");
            if (File.Exists(xmlDocumentation)) options.IncludeXmlComments(xmlDocumentation, includeControllerXmlComments: true);
            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Name = "Authorization",
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                In = ParameterLocation.Header,
                Description = "Enter a JWT access token. Swagger adds the Bearer prefix automatically."
            });
            options.OperationFilter<AuthorizeOperationFilter>();
        });

        var app = builder.Build();

        app.UseExceptionHandler();
        app.UseHttpsRedirection();
        app.UseCors("ConfiguredCors");
        // Authentication must run before authorization so policies can inspect the user.
        app.UseRouting();
        app.UseAuthentication();
        app.UseRateLimiter();
        app.UseAuthorization();

        if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Swagger:Enabled"))
        {
            app.UseSwagger();
            app.UseSwaggerUI(options => options.RoutePrefix = "swagger");
            app.MapGet("/", () => Results.Redirect("/swagger"))
                .ExcludeFromDescription();
        }

        app.MapControllers();
        app.MapEmailActionPages(app.Services.GetRequiredService<IOptions<EmailSenderOptions>>().Value);
        // Seed required roles before accepting requests and starting hosted services.
        await IdentityRoleSeeder.SeedAsync(app.Services);

        // Seed the embedded AI-team knowledge base once, preserving any existing/admin-edited rows.
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var knowledgeBaseSeeder = scope.ServiceProvider.GetRequiredService<KnowledgeBaseSeeder>();
            var seedResult = await knowledgeBaseSeeder.SeedDefaultsAsync();
            app.Logger.LogInformation(
                "Assistant knowledge-base seed check completed: added {Added} defaults; {AlreadyPresent} were already present.",
                seedResult.Added,
                seedResult.AlreadyPresent);
        }

        await app.RunAsync();
    }

    private static void AddSensitivePolicy(RateLimiterOptions options, string name, int permits, TimeSpan window) =>
        options.AddPolicy(name, context => RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirstValue("sub") ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = window,
                QueueLimit = 0,
                AutoReplenishment = true
            }));
}
