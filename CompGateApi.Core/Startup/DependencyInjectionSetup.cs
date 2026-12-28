using CompanyGateway.Security;
using Microsoft.AspNetCore.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CompGateApi.Data.Context;
using CompGateApi.Core.Dtos;

using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Microsoft.Extensions.DependencyInjection;
using CompGateApi.Core.Filters;
using CompGateApi.Core.Repositories;
using Microsoft.AspNetCore.Builder;
using CompGateApi.Core.Abstractions;
using Microsoft.Extensions.Hosting;
using CompGateApi.Data.Seeding;
using CompGateApi.Data.Repositories;
using CompGateApi.Data.Abstractions;
using CompGateApi.Validators;
using CompGateApi.Core.Validators;
using System.Net.Http.Headers;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using CompGateApi.Core.OnePay;
using CompGateApi.Core.LyPay;
using CompGateApi.Core.Authentication;
using CompGateApi.Core.Notifications;
using Microsoft.AspNetCore.Authentication;




namespace CompGateApi.Core.Startup
{
  public static class DependencyInjectionSetup
  {
    public static WebApplicationBuilder RegisterServices(this WebApplicationBuilder builder)
    {
      var issuer = builder.Configuration["Jwt:Issuer"] ?? throw new ArgumentNullException("Jwt:Issuer is missing in configuration.");
      var audience = builder.Configuration["Jwt:Audience"] ?? throw new ArgumentNullException("Jwt:Audience is missing in configuration.");
      var jwtKey = builder.Configuration["Jwt:PublicKeyPem"] ?? throw new ArgumentNullException("Jwt:PublicKeyPem is missing in configuration.");

      builder.Services.RegisterCors();
      builder.Services.RegisterSwagger();
      builder.Services.RegisterAuths(issuer, audience, jwtKey);
      builder.Services.RegisterMobileServiceAuthentication(builder.Configuration);
      if (builder.Environment.IsDevelopment())
      {
        builder.Services.AddDbContext<CompGateApiDbContext>(opt => opt.UseSqlServer(builder.Configuration["ConnectionStrings:DevConnection"]));
      }
      else if (builder.Environment.IsStaging())
      {
        builder.Services.AddDbContext<CompGateApiDbContext>(opt => opt.UseSqlServer(builder.Configuration["ConnectionStrings:StagingConnection"]));
      }
      else
      {
        builder.Services.AddDbContext<CompGateApiDbContext>(opt =>
        {
          opt.UseSqlServer(builder.Configuration["ConnectionStrings:ProdConnection"]);
        });
      }
      builder.Services.AddHttpContextAccessor();
      builder.Services.AddTransient<DataSeeder>();
      builder.Services.AddAutoMapper(typeof(MappingConfig));
      builder.Services.Configure<JsonOptions>(options =>
      {
        options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.SerializerOptions.WriteIndented = true;
        options.SerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
        options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
      });

      builder.Services.RegisterValidators();
      builder.Services.AddSignalR();
      builder.Services
        .AddOptions<NotificationDeliveryOptions>()
        .Bind(builder.Configuration.GetSection(NotificationDeliveryOptions.SectionName));
      builder.Services.AddSingleton(TimeProvider.System);
      builder.Services.AddScoped<CompanyNotificationService>();
      builder.Services.AddScoped<ICompanyNotificationService>(services =>
        services.GetRequiredService<CompanyNotificationService>());
      builder.Services.AddScoped<INotificationEventWriter>(services =>
        services.GetRequiredService<CompanyNotificationService>());

      // Optionally, add your NotificationService to DI:

      builder.Services.RegisterRepos(builder.Configuration, builder.Environment);
      return builder;
    }

    public static IServiceCollection RegisterCors(this IServiceCollection cors)
    {
      cors.AddCors(options =>
            {
              options.AddPolicy("AllowSpecificOrigins",
                    builder =>
                    {
                      builder.WithOrigins("http://localhost:3000",
                                          "http://localhost:3012",
                                          "http://10.3.3.11:3012",
                                          "http://10.3.3.11:3013",
                                          "http://localhost:3012",
                                          "http://10.3.3.11:3012",
                                          "http://localhost:5000",
                                          "http://10.1.1.205:3012",
                                         "http://192.168.0.245:3012",
                                         "http://192.168.0.245:3013",
                                          "http://localhost:3013",
                                          "https://webanking.bcd.ly/Companygw",
                                          "http://192.168.113.10",
                                          "http://192.168.113.10:3012",
                                          "http://192.168.113.11",
                                          "http://192.168.113.11:3012",
                                          "http://10.1.1.205:3013")
                             .AllowAnyHeader()
                             .AllowAnyMethod()
                             .AllowCredentials();
                    });
            });
      return cors;
    }

    public static IServiceCollection RegisterAuths(
           this IServiceCollection services,
           string issuer,
           string audience,
           string jwtKey)
    {
      if (!jwtKey.StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal))
        throw new InvalidOperationException("Expected the CompAuth public verification key.");
      var rsa = System.Security.Cryptography.RSA.Create();
      rsa.ImportFromPem(jwtKey);
      if (rsa.KeySize < 2048) throw new InvalidOperationException("Invalid verification key length.");
      var verificationKey = new RsaSecurityKey(rsa) {
        KeyId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()))
      };
      // keep "nameid" and "role" as-is
      JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.Clear();
      JwtSecurityTokenHandler.DefaultMapInboundClaims = false;

      services.AddAuthentication(options =>
      {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
      })
      .AddJwtBearer(options =>
      {
        options.RequireHttpsMetadata = false;
        options.SaveToken = true;

        // use System.IdentityModel handler only
        options.TokenHandlers.Clear();
        options.TokenHandlers.Add(new JwtSecurityTokenHandler());

        options.TokenValidationParameters = new TokenValidationParameters
        {
          NameClaimType = "nameid",
          RoleClaimType = "role",
          ValidateIssuer = true,
          ValidIssuer = issuer,
          ValidateAudience = true,
          ValidAudience = audience,
          ValidateIssuerSigningKey = true,
          IssuerSigningKey = verificationKey,
          ValidateLifetime = true,
          ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256 },
          ValidTypes = new[] { "at+jwt" },
          ClockSkew = TimeSpan.Zero
        };

        options.Events = new JwtBearerEvents
        {
          OnMessageReceived = ctx =>
                {
                  var hdr = ctx.Request.Headers["Authorization"].FirstOrDefault();
                  if (!string.IsNullOrEmpty(hdr) && hdr.StartsWith("Bearer "))
                    ctx.Token = hdr.Substring("Bearer ".Length).Trim();
                  return Task.CompletedTask;
                },
          OnChallenge = async ctx =>
          {
            if (ctx.HttpContext.Items.ContainsKey("SessionCheckUnavailable"))
            {
              ctx.HandleResponse();
              ctx.Response.StatusCode = 503;
              await ctx.Response.WriteAsJsonAsync(new { message = "Session validation unavailable. Please retry." });
            }
          },
          OnAuthenticationFailed = ctx =>
                {
                  var logger = ctx.HttpContext.RequestServices
                                       .GetRequiredService<ILoggerFactory>()
                                       .CreateLogger("JwtBearer");
                  logger.LogWarning("Access token rejected ({Reason})", ctx.Exception.GetType().Name);
                  return Task.CompletedTask;
          },
          OnTokenValidated = async ctx =>
          {
            var principal = ctx.Principal!;
            var http = ctx.HttpContext;
            var channel = principal.FindFirst("client_type")?.Value;
            if (channel == "web")
            {
              var key = principal.FindFirst("browser_key")?.Value;
              if (string.IsNullOrEmpty(key) || await BrowserRelay.VerifyAsync(http, "gate", key) is not { } browser)
              {
                http.Items["BrowserProofRejected"] = true;
                ctx.Fail("Browser proof required.");
                return;
              }
              http.Items[BrowserRelay.Verified] = browser;
            }
            if (channel is not ("admin" or "web" or "mobile") ||
                !int.TryParse(principal.FindFirst("nameid")?.Value, out var id) ||
                !Guid.TryParseExact(principal.FindFirst("sessionId")?.Value, "N", out _) ||
                !Guid.TryParseExact(principal.FindFirst("jti")?.Value, "N", out _) ||
                !principal.HasClaim("mfa", "totp") || !principal.HasClaim("token_use", "access") ||
                !await CompAuthSessionValidation.CheckAsync(http))
            {
              ctx.Fail("Invalid or unavailable session.");
              return;
            }
            http.Items["BrowserValidated"] = true;
            var db = http.RequestServices.GetRequiredService<CompGateApiDbContext>();
            var user = await db.Users.AsNoTracking().Where(u => u.AuthUserId == id && u.IsActive &&
                (channel == "admin" ? u.CompanyId == null && u.Role.IsGlobal :
                 u.Company != null && u.Company.IsActive &&
                 u.Company.RegistrationStatus == CompGateApi.Data.Models.RegistrationStatus.Approved))
              .Select(u => new { u.Id, u.CompanyId, u.IsCompanyAdmin }).SingleOrDefaultAsync(http.RequestAborted);
            if (user == null || (http.Request.Path.StartsWithSegments("/api/admin") && channel != "admin"))
            {
              ctx.Fail("Account unavailable.");
              return;
            }
            var required = http.GetEndpoint()?.Metadata.GetMetadata<FinancialPermission>();
            if (required != null && user.CompanyId.HasValue && (user.IsCompanyAdmin ||
                await (from assignment in db.UserRolePermissions
                       join permission in db.Permissions on assignment.PermissionId equals permission.Id
                       where assignment.UserId == user.Id && permission.NameAr.ToLower() == required.Name.ToLower()
                       select assignment).AnyAsync(http.RequestAborted)))
                http.Items["FinancialPermission"] = required.Name;
            http.Items["AppUserId"] = user.Id;
            http.Items["CompanyId"] = user.CompanyId;
          }
        };
      })
      .AddJwtBearer(CompanyWebAccessAuthentication.Scheme, options =>
      {
        options.MapInboundClaims = false;
        options.Events = new JwtBearerEvents
        {
          OnTokenValidated = async ctx =>
          {
            var principal = ctx.Principal!;
            var scope = principal.FindFirst("company_access")?.Value;
            if (scope is "sign-in" or "admin-sign-in") return;
            var key = principal.FindFirst("browser_key")?.Value;
            var http = ctx.HttpContext;
            if (string.IsNullOrEmpty(key) || await BrowserRelay.VerifyAsync(http, "gate", key) is not { } browser)
            {
              http.Items["BrowserProofRejected"] = true;
              ctx.Fail("Completion requires the original browser.");
              return;
            }
            http.Items[BrowserRelay.Verified] = browser;
            if (!await CompAuthSessionValidation.CheckAsync(http, completion: true))
              ctx.Fail("Invalid or repeated completion request.");
            else http.Items["BrowserValidated"] = true;
          }
        };
        options.TokenValidationParameters = new TokenValidationParameters
        {
          ValidIssuer = issuer,
          ValidateIssuer = true,
          ValidAudience = CompanyWebAccessAuthentication.Audience,
          ValidateAudience = true,
          IssuerSigningKey = verificationKey,
          ValidateIssuerSigningKey = true,
          ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256 },
          ValidateLifetime = true,
          ClockSkew = TimeSpan.Zero
        };
      });

      services.AddAuthorization(opts =>
      {
        opts.AddPolicy("VerifiedUser", p => p.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().RequireClaim("client_type", "admin", "web", "mobile"));
        opts.AddPolicy("FinancialPermission", p => p.RequireAuthenticatedUser().RequireAssertion(ctx =>
            ctx.Resource is Microsoft.AspNetCore.Http.HttpContext http &&
            http.GetEndpoint()?.Metadata.GetMetadata<FinancialPermission>() is { } permission &&
            http.Items["FinancialPermission"] as string == permission.Name));
        // company-level
        opts.AddPolicy("RequireCompanyUser", p =>
                  p.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                   .RequireAuthenticatedUser().RequireClaim("client_type", "web", "mobile"));

        // Only COMPANY-ADMIN (CompanyManager) may manage employees
        opts.AddPolicy("RequireCompanyAdmin", p =>
        p.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                        .RequireAuthenticatedUser()
                        .RequireRole("CompanyManager"));

        opts.AddPolicy("CanRequestCheckBook", p =>
                  p.RequireRole("CompanyManager", "Accountant", "Maker"));

        opts.AddPolicy("CanRequestRTGS", p =>
                  p.RequireRole("CompanyManager", "Accountant", "Maker"));
        opts.AddPolicy("CanRequestCBL", p =>
                  p.RequireRole("CompanyManager", "Accountant", "Maker"));
        opts.AddPolicy("CanRequestCheck", p =>
                  p.RequireRole("CompanyManager", "Accountant", "Maker"));



        // admin-level
        opts.AddPolicy("RequireAdminUser", p =>
                  p.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                   .RequireAuthenticatedUser().RequireClaim("client_type", "admin"));

        opts.AddPolicy("AdminAccess", p =>
                  p.RequireClaim("client_type", "admin").RequireRole("SuperAdmin", "Admin", "Support", "Auditor"));
      });

      return services;
    }

    public static IServiceCollection RegisterMobileServiceAuthentication(
      this IServiceCollection services,
      IConfiguration configuration)
    {
      services
        .AddOptions<MobileServiceTokenOptions>()
        .Bind(configuration.GetSection(MobileServiceTokenOptions.SectionName));
      services.AddSingleton<IMobileServiceTokenValidator, MobileServiceTokenValidator>();

      services.AddAuthentication()
        .AddScheme<AuthenticationSchemeOptions, MobileServiceAuthenticationHandler>(
          MobileServiceAuthenticationDefaults.Scheme,
          _ => { });

      services.AddAuthorization(options =>
      {
        options.AddPolicy(
          MobileServiceAuthenticationDefaults.RequireMobileBffServicePolicy,
          policy => policy
            .AddAuthenticationSchemes(MobileServiceAuthenticationDefaults.Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim("token_type", "service"));

        options.AddPolicy(
          MobileServiceAuthenticationDefaults.RequireCompanyUserAndMobileBffServicePolicy,
          policy => policy
            .AddAuthenticationSchemes(
              JwtBearerDefaults.AuthenticationScheme,
              MobileServiceAuthenticationDefaults.Scheme)
            .RequireAssertion(context =>
              context.User.HasClaim("token_type", "service") &&
              context.User.HasClaim(claim =>
                (claim.Type == "nameid" ||
                 claim.Type == System.Security.Claims.ClaimTypes.NameIdentifier) &&
                !string.IsNullOrWhiteSpace(claim.Value))));
      });

      return services;
    }


    public static IServiceCollection RegisterValidators(this IServiceCollection validators)
    {

      validators.AddScoped<IValidator<DefinitionCreateDto>, DefinitionCreateDtoValidator>();
      validators.AddScoped<IValidator<DefinitionUpdateDto>, DefinitionUpdateDtoValidator>();
      // validators.AddScoped<IValidator<TransactionCreateDto>, TransactionCreateDtoValidator>();
      // validators.AddScoped<IValidator<TransactionUpdateDto>, TransactionUpdateDtoValidator>();
      validators.AddScoped<IValidator<CurrencyCreateDto>, CurrencyCreateDtoValidator>();
      validators.AddScoped<IValidator<CurrencyUpdateDto>, CurrencyUpdateDtoValidator>();
      validators.AddScoped<IValidator<CheckBookRequestCreateDto>, CheckBookRequestCreateDtoValidator>();
      validators.AddScoped<IValidator<CheckBookRequestStatusUpdateDto>, CheckBookRequestStatusUpdateDtoValidator>();
      validators.AddScoped<IValidator<CheckRequestCreateDto>, CheckRequestCreateDtoValidator>();
      validators.AddScoped<IValidator<CheckRequestStatusUpdateDto>, CheckRequestStatusUpdateDtoValidator>();
      validators.AddScoped<IValidator<RtgsRequestCreateDto>, RtgsRequestCreateDtoValidator>();
      validators.AddScoped<IValidator<RtgsRequestStatusUpdateDto>, RtgsRequestStatusUpdateDtoValidator>();
      validators.AddScoped<IValidator<CblRequestCreateDto>, CblRequestCreateDtoValidator>();
      validators.AddScoped<IValidator<CblRequestStatusUpdateDto>, CblRequestStatusUpdateDtoValidator>();
      validators.AddScoped<IValidator<TransferRequestCreateDto>,
                        TransferRequestCreateDtoValidator>();
      validators.AddScoped<IValidator<TransferRequestStatusUpdateDto>,
                           TransferRequestStatusUpdateDtoValidator>();
      validators.AddScoped<IValidator<ServicePackageCreateDto>, ServicePackageCreateDtoValidator>();
      validators.AddScoped<IValidator<ServicePackageUpdateDto>, ServicePackageUpdateDtoValidator>();
      validators.AddScoped<IValidator<ForeignTransferCreateDto>, ForeignTransferCreateDtoValidator>();
      validators.AddScoped<IValidator<ForeignTransferStatusUpdateDto>, ForeignTransferStatusUpdateDtoValidator>();
      validators.AddScoped<IValidator<VisaRequestCreateDto>, VisaRequestCreateDtoValidator>();
      validators.AddScoped<IValidator<VisaRequestStatusUpdateDto>, VisaRequestStatusUpdateDtoValidator>();
      validators.AddScoped<IValidator<CompanyEmployeeRegistrationDto>, CompanyEmployeeRegistrationDtoValidator>();
      validators.AddScoped<IValidator<CreditFacilitiesOrLetterOfGuaranteeRequestCreateDto>, CreditFacilitiesOrLetterOfGuaranteeRequestCreateDtoValidator>();
      validators.AddScoped<IValidator<CreditFacilitiesOrLetterOfGuaranteeRequestStatusUpdateDto>, CreditFacilitiesOrLetterOfGuaranteeRequestStatusUpdateDtoValidator>();
      validators.AddScoped<IValidator<CertifiedBankStatementRequestCreateDto>, CertifiedBankStatementRequestCreateDtoValidator>();
      validators.AddScoped<IValidator<CertifiedBankStatementRequestStatusUpdateDto>, CertifiedBankStatementRequestStatusUpdateDtoValidator>();
      validators.AddScoped<IValidator<EdfaaliRequestCreateDto>, EdfaaliRequestCreateDtoValidator>();
      validators.AddScoped<IValidator<EdfaaliRequestStatusUpdateDto>, EdfaaliRequestStatusUpdateDtoValidator>();


      return validators;
    }

    public static IServiceCollection RegisterRepos(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
      services.AddEndpointsApiExplorer();
      services.AddMemoryCache();

      services.Configure<OnePayOptions>(config.GetSection(OnePayOptions.SectionName));
      services.Configure<OnePayReconciliationOptions>(config.GetSection(OnePayReconciliationOptions.SectionName));
      services.AddHttpClient<IOnePayProviderClient, OnePayProviderClient>((provider, client) =>
      {
        var options = provider.GetRequiredService<IOptions<OnePayOptions>>().Value;
        client.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 5, 120));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
      });
      services.AddScoped<OnePayTransferService>();
      services.AddHostedService<OnePayReconciliationWorker>();

      // LYPay shares the OnePay environment settings and provider credentials.
      services.Configure<LyPayReconciliationOptions>(config.GetSection(LyPayReconciliationOptions.SectionName));
      services.AddHttpClient<ILyPayProviderClient, LyPayProviderClient>((provider, client) =>
      {
        var options = provider.GetRequiredService<IOptions<OnePayOptions>>().Value;
        client.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 5, 120));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
      });
      services.AddScoped<LyPayTransferService>();
      services.AddHostedService<LyPayReconciliationWorker>();

      // Generic
      services.AddScoped(typeof(IRepository<>), typeof(Repository<>));

      // --- Add this typed‐client registration back in FIRST ---
      services.AddHttpClient<IUserRepository, UserRepository>();

      var apisSection = env.IsDevelopment() ? "ExternalApisDev"
                       : env.IsStaging() ? "ExternalApisStaging"
                       : "ExternalApisProd";
      var authBase = config[$"{apisSection}:AuthApiBase"] ?? throw new InvalidOperationException("Missing CompAuth API base URL.");
      services.AddHttpClient("AuthApi", c =>
      {
        c.BaseAddress = new Uri(authBase);
        // (optional) c.DefaultRequestHeaders.Add("Accept", "application/json");
      }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        .AddHttpMessageHandler(sp => new BrowserRelayHandler(sp.GetRequiredService<IHttpContextAccessor>(),
            sp.GetRequiredService<IConfiguration>(), "auth"));

      var bankBase = config[$"{apisSection}:BankApiBase"] ?? "http://10.3.3.11:7070";
      services.AddHttpClient("BankApi", client =>
      {
        client.BaseAddress = new Uri(bankBase);
        client.DefaultRequestHeaders.Accept.Add(
              new MediaTypeWithQualityHeaderValue("application/json"));
      });

      var kycBase = config[$"{apisSection}:KycApiBase"] ?? "http://10.3.3.11";
      services.AddHttpClient("KycApi", c =>
      {
        c.BaseAddress = new Uri(kycBase);
        c.DefaultRequestHeaders.Accept.Add(
          new MediaTypeWithQualityHeaderValue("application/json"));
      });

      // Core
      services.AddScoped<IUserRepository, UserRepository>();
      services.AddScoped<IRoleRepository, RoleRepository>();
      services.AddScoped<IAuditLogRepository, AuditLogRepository>();

      // Settings & Definitions
      services.AddScoped<ISettingsRepository, SettingsRepository>();
      // services.AddScoped<IDefinitionRepository, DefinitionRepository>();
      // services.AddScoped<ITransactionRepository, TransactionRepository>();
      services.AddScoped<ITransferRequestRepository, TransferRequestRepository>();
      services.AddScoped<ICurrencyRepository, CurrencyRepository>();
      // services.AddScoped<IReasonRepository, ReasonRepository>();

      // Bank Accounts
      services.AddScoped<IBankAccountRepository, BankAccountRepository>();

      //attachments
      services.AddScoped<IAttachmentRepository, AttachmentRepository>();

      // Service Packages
      services.AddScoped<IServicePackageRepository, ServicePackageRepository>();
      // services.AddScoped<IServicePackageDetailRepository, ServicePackageDetailRepository>();
      services.AddScoped<ITransactionCategoryRepository, TransactionCategoryRepository>();
      // services.AddScoped<ITransferLimitRepository, TransferLimitRepository>();


      // CBL Request
      services.AddScoped<ICblRequestRepository, CblRequestRepository>();

      // Check-Book Request
      services.AddScoped<ICheckBookRequestRepository, CheckBookRequestRepository>();

      // Check Request
      services.AddScoped<ICheckRequestRepository, CheckRequestRepository>();

      // RTGS Request
      services.AddScoped<IRtgsRequestRepository, RtgsRequestRepository>();

      // Notifications
      //services.AddScoped<INotificationRepository, NotificationRepository>();

      // Unit of Work
      services.AddScoped<IUnitOfWork, UnitOfWork>();

      services.AddScoped<ICompanyRepository, CompanyRepository>();

      services.AddScoped<IVisaRequestRepository, VisaRequestRepository>();

      services.AddScoped<IForeignTransferRepository, ForeignTransferRepository>();

      services.AddScoped<ICreditFacilitiesOrLetterOfGuaranteeRequestRepository, CreditFacilitiesOrLetterOfGuaranteeRequestRepository>();

      services.AddScoped<ICertifiedBankStatementRequestRepository, CertifiedBankStatementRequestRepository>();
      services.AddScoped<IEdfaaliRequestRepository, EdfaaliRequestRepository>();
      //economic sector
      services.AddScoped<IEconomicSectorRepository, EconomicSectorRepository>();
      //representatives
      services.AddScoped<IRepresentativeRepository, RepresentativeRepository>();
      // FormStatus
      services.AddScoped<IFormStatusRepository, FormStatusRepository>();
      // Beneficiaries
      services.AddScoped<IBeneficiaryRepository, BeneficiaryRepository>();
      //EmployeeSalary
      services.AddScoped<IEmployeeSalaryRepository, EmployeeSalaryRepository>();

      services.AddScoped<IPricingRepository, PricingRepository>();

      services.AddScoped<IVisaRepository, VisaRepository>();

      services.AddScoped<IGenericTransferRepository, GenericTransferRepository>();

      // Dashboard
      services.AddScoped<IDashboardRepository, DashboardRepository>();

      return services;
    }


    public static IHostBuilder CreateHostBuilder(string[] args) =>
    Host.CreateDefaultBuilder(args)
        .ConfigureServices((hostContext, services) =>
        {
          //services.AddHostedService<EscalationTimeoutService>();
          // Add other services, repositories, etc.
        });


    public static IServiceCollection RegisterSwagger(this IServiceCollection services)
    {
      services.AddSwaggerGen(options =>
          {
            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
              Scheme = "Bearer",
              BearerFormat = "JWT",
              In = ParameterLocation.Header,
              Name = "Authorization",
              Description = "Bearer Authentication with JWT Token",
              Type = SecuritySchemeType.Http
            });
            options.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
              {
                new OpenApiSecurityScheme
                {
                  Reference = new OpenApiReference
                  {
                    Id = "Bearer",
                    Type = ReferenceType.SecurityScheme
                  }
                },
                new List<string>()
              }
            });
            options.OperationFilter<FileUploadOperationFilter>();
          });

      return services;
    }
  }
}
