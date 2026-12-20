using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OzonAnalytics.Application.Cache;
using OzonAnalytics.Application.Interfaces.Analytic;
using OzonAnalytics.Application.Interfaces.Auth;
using OzonAnalytics.Application.Interfaces.Cache;
using OzonAnalytics.Application.Interfaces.Orders;
using OzonAnalytics.Application.Interfaces.Ozon;
using OzonAnalytics.Application.Interfaces.Repositories;
using OzonAnalytics.Application.Interfaces.Security;
using OzonAnalytics.Application.Interfaces.Shops;
using OzonAnalytics.Application.Interfaces.Sync;
using OzonAnalytics.Application.Interfaces.Transaction;
using OzonAnalytics.Application.Options;
using OzonAnalytics.Application.Services.AnalyticsService;
using OzonAnalytics.Application.Services.ShopService;
using OzonAnalytics.Application.Services.Sync;
using OzonAnalytics.Application.Services.UserService;
using OzonAnalytics.Domain.Entities;
using OzonAnalytics.Infrastructure.Auth;
using OzonAnalytics.Infrastructure.Database;
using OzonAnalytics.Infrastructure.Ozon;
using OzonAnalytics.Infrastructure.Ozon.Fake;
using OzonAnalytics.Infrastructure.Redis;
using OzonAnalytics.Infrastructure.Repositories.AnalyticsRepository;
using OzonAnalytics.Infrastructure.Repositories.OrderItemRepository;
using OzonAnalytics.Infrastructure.Repositories.OrderRepositrory;
using OzonAnalytics.Infrastructure.Repositories.ProductRepository;
using OzonAnalytics.Infrastructure.Repositories.ShopRepository;
using OzonAnalytics.Infrastructure.Repositories.SyncLogRepository;
using OzonAnalytics.Infrastructure.Repositories.UserRepository;
using OzonAnalytics.Infrastructure.Services.Cache;
using OzonAnalytics.Infrastructure.Services.EncryptedService;
using OzonAnalytics.Infrastructure.Transaction;
using Polly;
using StackExchange.Redis;
using System.Text;

namespace OzonAnalytics.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        AddOptions(services, configuration);
        AddDatabase(services, configuration);
        AddRedis(services, configuration);
        AddIdentity(services);
        AddAuthentication(services, configuration);
        AddCore(services, configuration);
        AddProtectionData(services);
        AddRepositories(services);

        return services;
    }

    public static void AddOptions(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<AnalyticsCacheOptions>()
            .Bind(configuration.GetSection(AnalyticsCacheOptions.Name))
            .ValidateDataAnnotations()
            .Validate(o => o.AnalyticsTtlMinutes >= 1 && o.AnalyticsTtlMinutes < 60, "AnalyticsTtlMinutes должен быть >= 1 и < 60")
            .ValidateOnStart();

        services.AddOptions<SyncLockOptions>()
            .Bind(configuration.GetSection(SyncLockOptions.Name))
            .ValidateDataAnnotations()
            .Validate(o => o.LockTtlMinutes >= 1 && o.LockTtlMinutes < 60, "LockTtlMinutes должен быть >= 1 и < 60")
            .ValidateOnStart();

        services.Configure<OzonFakeOptions>(
            configuration.GetSection(OzonFakeOptions.Name));

        services.AddOptions<WorkerOptions>()
            .Bind(configuration.GetSection(WorkerOptions.Name))
            .ValidateDataAnnotations()
            .Validate(o => o.SyncIntervalMinutes >= 1 && o.SyncIntervalMinutes <= 1440, "SyncIntervalMinutes должен быть >= 1 и <= 1440")
            .ValidateOnStart();

        services.AddOptions<OzonResilienceOptions>()
            .Bind(configuration.GetSection(OzonResilienceOptions.Name))
            .ValidateDataAnnotations()
            .Validate(o => o.AttemptTimeoutSec < o.TotalRequestTimeoutSec, "AttemptTimeoutSec должен быть меньше чем TotalRequestTimeoutSec")
            .Validate(o => o.Retry.MaxDelaySec >= o.Retry.DelaySec, "MaxDelaySec должен быть >= чем DelaySec")
            .ValidateOnStart();

        services.AddOptions<SyncOptions>()
            .Bind(configuration.GetSection(SyncOptions.Name))
            .ValidateDataAnnotations()
            .Validate(o => o.MaxPages >= 1 && o.MaxPages <= 10000, "MaxePage должен быть >= 1, и <= 10000")
            .ValidateOnStart();
    }

    public static void AddDatabase(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString =
            configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException(
                "DefaultConnection was not found.");

        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseNpgsql(connectionString));
    }

    public static void AddRedis(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString = configuration["Redis:ConnectionStrings"] ?? throw new InvalidOperationException("Redis: Connecting string is not configured");
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 2000;
        options.AsyncTimeout = 2000;
        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(options));
    }

    private static void AddIdentity(
        IServiceCollection services)
    {
        services
            .AddIdentityCore<ApplicationUser>(options =>
            {
                options.User.RequireUniqueEmail = true;

                options.Password.RequiredLength = 6;
                options.Password.RequireDigit = true;
                options.Password.RequireUppercase = false;
                options.Password.RequireLowercase = true;
                options.Password.RequireNonAlphanumeric = false;
            })
            .AddEntityFrameworkStores<ApplicationDbContext>();
    }

    private static void AddAuthentication(
        IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<JwtOptions>(
            configuration.GetSection("JwtOptions"));

        var jwtOptions = configuration
            .GetSection("JwtOptions")
            .Get<JwtOptions>()
            ?? throw new InvalidOperationException(
                "JWT configuration was not found.");

        if (string.IsNullOrWhiteSpace(jwtOptions.SecretKey))
        {
            throw new InvalidOperationException(
                "JWT SecretKey is not configured.");
        }

        services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme =
                    JwtBearerDefaults.AuthenticationScheme;

                options.DefaultChallengeScheme =
                    JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters =
                    new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = jwtOptions.Issuer,

                        ValidateAudience = true,
                        ValidAudience = jwtOptions.Audience,

                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey =
                            new SymmetricSecurityKey(
                                Encoding.UTF8.GetBytes(
                                    jwtOptions.SecretKey)),

                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.Zero
                    };
            });

        services.AddAuthorization();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IJwtTokenGenerator, JwtTokenGenerator>();
        services.AddHttpContextAccessor();
        services.AddScoped<IFindCurrentUser, FindCurrentUser>();
    }

    public static void AddCore(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var fakeOzon = configuration.GetSection(OzonFakeOptions.Name).Get<OzonFakeOptions>() ?? new OzonFakeOptions();
        services.AddScoped<IShopService, ShopService>();
        services.AddScoped<ISyncOrchestrationService, SyncOrchestrationService>();
        services.AddScoped<IAnalyticsService, AnalyticsService>();
        if (fakeOzon.UseFake)
        {
            services.AddScoped<IOzonClient, FakeOzonClient>();
        }
        else
        {
            AddOzonClient(services, configuration.GetSection(OzonResilienceOptions.Name).Get<OzonResilienceOptions>() ?? new OzonResilienceOptions());
        }
        services.AddScoped<ITransactionManager, TransactionManager>();
        services.AddScoped<IEncryptionService, EncryptionService>();
        services.AddScoped<ISyncLock, RedisSyncLock>();
        services.AddScoped<ICacheService, RedisCacheService>();
        services.AddScoped<IAnalyticsCache, AnalyticsCache>();
        services.AddScoped<IStaleSyncReaper, StaleSyncReaper>();
    }
    public static IHttpClientBuilder AddOzonClient(this IServiceCollection services, OzonResilienceOptions ozonResilienceOptions)
    {
        var clientBuilder = services.AddHttpClient<IOzonClient, OzonClient>(client =>
        {
            client.BaseAddress = new Uri("https://api-seller.ozon.ru");
        });

        clientBuilder.AddStandardResilienceHandler(options =>
        {
            options.Retry.MaxRetryAttempts = ozonResilienceOptions.Retry.MaxRetryAttempts;
            options.Retry.Delay = TimeSpan.FromSeconds(ozonResilienceOptions.Retry.DelaySec);
            options.Retry.MaxDelay = TimeSpan.FromSeconds(ozonResilienceOptions.Retry.MaxDelaySec);
            options.Retry.BackoffType = DelayBackoffType.Exponential;
            options.Retry.UseJitter = ozonResilienceOptions.Retry.UseJitter;
            options.Retry.ShouldRetryAfterHeader = ozonResilienceOptions.Retry.ShouldRetryAfterHeader;

            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(ozonResilienceOptions.AttemptTimeoutSec);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(ozonResilienceOptions.TotalRequestTimeoutSec);

            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(ozonResilienceOptions.AttemptTimeoutSec * 2 + 10);
            options.CircuitBreaker.MinimumThroughput = 1000;
        });
        return clientBuilder;
    }
    public static void AddProtectionData(
        this IServiceCollection services)
    {
        services.AddDataProtection()
            .SetApplicationName("OzonAnalytics")
            .PersistKeysToDbContext<ApplicationDbContext>();
    }
    public static void AddRepositories(
        this IServiceCollection services)
    {
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IShopRepository, ShopRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<IOrderItemRepository, OrderItemRepository>();
        services.AddScoped<ISyncLogRepository, SyncLogRepository>();
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IAnalyticsRepository, AnalyticsRepository>();
    }
}