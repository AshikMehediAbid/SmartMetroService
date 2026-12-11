using Microsoft.EntityFrameworkCore;
using QuestPDF.Infrastructure;
using SmartMetroService.Application.Interfaces.IManagers;
using SmartMetroService.Application.Interfaces.IRepositories;
using SmartMetroService.Application.Managers;
using SmartMetroService.Application.Mapping;
using SmartMetroService.Application.Models;
using SmartMetroService.Storage.Repositories;
using SmartMetroService.Storage.Seeding;
using SmartMetroService.Storage.Sql;
using StackExchange.Redis;
using System.Text.Json.Serialization;

namespace SmartMetroService.Api.Configurations;

public static class DependencyConfig
{
    public static void AddDependencies(this IServiceCollection services, IConfiguration configuration)
    {
        // Service Registration
        services.AddScoped<IAccountService, AccountService>();
        services.AddScoped<IOTPService, OTPService>();
        services.AddScoped<IEmailService, EmailService>();
        services.AddScoped<IStationService, StationService>();
        services.AddScoped<IProfileService, ProfileService>();
        services.AddScoped<IAdminService, AdminService>();
        services.AddScoped<IWalletService, WalletService>();
        services.AddScoped<IPaymentService, PaymentService>();
        services.AddScoped<ITicketService, TicketService>();
        services.AddScoped<IJourneyService, JourneyService>();
        services.AddScoped<IEncryptionService, EncryptionService>();
        services.AddScoped<IQrCodeService, QrCodeService>();
        services.AddScoped<IPdfService, PdfService>();
        services.AddScoped<IScannerService, ScannerService>();
        services.AddScoped<IAamarPayService, AamarPayService>();


        // Repository Registration
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped(typeof(IRepository<>), typeof(Repository<>));
        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<IUserOTPRepository, UserOTPRepository>();
        services.AddScoped<IStationRepository, StationRepository>();
        services.AddScoped<IStationDistanceRepository, StationDistanceRepository>();
        services.AddScoped<ITokenRepository, TokenRepository>();
        services.AddScoped<IAdminRepository, AdminRepository>();
        services.AddScoped<IWalletRepository, WalletRepository>();
        services.AddScoped<ITicketRepository, TicketRepository>();
        services.AddScoped<IPaymentRepository, PaymentRepository>();
        services.AddScoped<IRapidPassRepository, RapidPassRepository>();
        services.AddScoped<IJourneyRepository, JourneyRepository>();

        // Startup seeding
        services.AddScoped<DatabaseSeeder>();

        // AutoMapper
        services.AddAutoMapper(cfg => cfg.AddProfile<MappingProfile>());

        services.AddControllers()
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.Converters.Add(
                    new JsonStringEnumConverter()
                );
            });


        var connectionString = configuration["ConnectionStrings:DefaultConnection"];
        services.AddDbContext<MyApplicationDbContext>(options =>
        options.UseSqlServer(connectionString)
        );

        services.AddStackExchangeRedisCache(options =>
        {
            // Redis is advisory (ADR 0004), so it must fail fast.
            var redisOptions = ConfigurationOptions.Parse(configuration.GetConnectionString("Redis") ?? "localhost:6379");
            redisOptions.AbortOnConnectFail = false;
            redisOptions.ConnectTimeout = 1000;
            redisOptions.SyncTimeout = 500;
            redisOptions.AsyncTimeout = 500;
            redisOptions.ConnectRetry = 0;
            options.ConfigurationOptions = redisOptions;
        });

        // Add CORS policy. The Angular app's origins come from Cors:AllowedOrigins, per environment.
        // A browser's Origin header never ends in '/', and origins are compared as exact strings, so a trailing
        // slash in config would silently block every request: strip it.
        var allowedOrigins = (configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [])
            .Select(origin => origin.Trim().TrimEnd('/'))
            .Where(origin => origin.Length > 0)
            .ToArray();

        services.AddCors(options =>
        {
            options.AddPolicy("AllowNgFrontend",
                builder =>
                {
                    builder
                        .WithOrigins(allowedOrigins)
                        .AllowAnyHeader()
                        .AllowAnyMethod()
                        .AllowCredentials();
                });
        });


        services.Configure<EncryptionSettings>(
            configuration.GetSection("EncryptionKey"));

        // QuestPDF license
        QuestPDF.Settings.License = LicenseType.Community;

        // Register HttpClient
        services.AddHttpClient();
    }
}
