using System.Security.Claims;
using System.Threading.RateLimiting;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Ai;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

namespace CompreiNoTopo.Api.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddCompreiNoTopoCore(this IServiceCollection services, IConfiguration config)
    {
        services.AddMemoryCache();
        services.AddHostedService<PortfolioMaintenanceWorker>();
        services.AddSingleton<MarketEnrichment>();
        services.AddSingleton<OfficialMarketCollector>();
        services.AddSingleton<BrazilDisclosures>();
        services.AddSingleton<EdgarDisclosures>();
        services.AddHttpClient("OfficialDisclosures", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
            client.Timeout = TimeSpan.FromSeconds(45);
            client.MaxResponseContentBufferSize = 64_000_000;
        });
        services.AddSingleton<PortfolioFundamentalsWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<PortfolioFundamentalsWorker>());
        services.AddHttpClient("MarketPages", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(6);
            client.MaxResponseContentBufferSize = 6_000_000;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
        });
        services.AddSingleton<FundamentalsWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<FundamentalsWorker>());
        services.AddHttpClient("Fundamentus", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 8_000_000;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
        });
        services.AddHttpContextAccessor();

        var oauthService = new OAuthPkceService(config);
        services.AddSingleton(oauthService);
        services.AddSingleton<B3OfficialMarketDataService>();
        services.AddSingleton<CvmFiiDividendsService>();
        services.AddSingleton<MarketProxyService>();
        services.AddSingleton<BenchmarkHistory>();
        services.AddSingleton<IDividendMarketProbe, DividendMarketProbe>();
        services.AddSingleton<IDividendSourceReconciliationService, DividendSourceReconciliationService>();
        services.AddSingleton<IOfficialDividendCacheSyncService, OfficialDividendCacheSyncService>();
        services.AddSingleton<ILiveQuoteProvider>(sp => sp.GetRequiredService<MarketProxyService>());
        services.AddSingleton<NewsAndLogoService>();
        services.AddSingleton<MarketCalendarService>();
        services.AddSingleton<GeminiAiService>();
        services.AddSingleton<FirestoreInvestorFlowStore>();
        if (config.GetValue<bool>("Market:BdiEnabled"))
            services.AddSingleton<B3InvestorFlow>();
        services.AddHttpClient("B3InvestorFlow", client =>
        {
            client.BaseAddress = new Uri("https://arquivos.b3.com.br/bdi/table/");
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 512_000;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
        });
        services.AddSingleton<DadosDeMercadoService>();
        services.AddSingleton<ITreasuryPriceProvider, TreasuryPriceService>();

        // Firestore Persistence (Named Database via ADC)
        services.AddSingleton<FirestoreDbFactory>();
        services.AddSingleton<IPortfolioRepository, FirestorePortfolioRepository>();
        services.AddSingleton<ISharedMarketRepository, FirestoreSharedMarketRepository>();

        // Application UseCases (Portfolio)
        services.AddScoped<GetPortfolioUseCase>();
        services.AddScoped<AddTransactionUseCase>();
        services.AddScoped<DeleteTransactionUseCase>();
        services.AddScoped<UpdateClassTargetsUseCase>();
        services.AddScoped<ImportPortfolioUseCase>();
        services.AddScoped<ImportBatchUseCase>();
        services.AddScoped<ExportPortfolioUseCase>();
        services.AddScoped<ResetPortfolioUseCase>();
        services.AddScoped<ReconcilePortfolioUseCase>();
        services.AddScoped<UpdateAssetValuationUseCase>();

        // Upstream HTTP Clients
        services.AddHttpClient("MarketUpstream", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
        }).AddStandardResilienceHandler();

        services.AddHttpClient("B3OfficialUpstream", client =>
        {
            client.Timeout = TimeSpan.FromMinutes(5);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
        });

        services.AddHttpClient("DadosDeMercadoUpstream", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(6);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo-DotNet10/3.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        });

        services.AddHttpClient("BcbCalendarUpstream", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        });

        services.AddHttpClient("FedCalendarUpstream", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
            client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        });

        services.AddHttpClient("LogoUpstream", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(4);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
        });

        services.AddHttpClient("GeminiUpstream", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo-DotNet10/3.0");
        });

        services.AddCompreiNoTopoAuth(oauthService);
        services.AddCompreiNoTopoCors();
        services.AddCompreiNoTopoRateLimiting();
        services.AddCompreiNoTopoOpenApi();

        return services;
    }

    private static void AddCompreiNoTopoAuth(this IServiceCollection services, OAuthPkceService oauthService)
    {
        services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "MultiBearer";
                options.DefaultChallengeScheme = "MultiBearer";
            })
            .AddPolicyScheme("MultiBearer", "Firebase OIDC or OAuth 2.0 PKCE Bearer", options =>
            {
                options.ForwardDefaultSelector = context =>
                {
                    var authHeader = context.Request.Headers.Authorization.ToString();
                    if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        var rawJwt = authHeader["Bearer ".Length..].Trim();
                        var dotIdx = rawJwt.IndexOf('.');
                        if (dotIdx > 0)
                        {
                            try
                            {
                                var headerJson = Base64UrlEncoder.Decode(rawJwt[..dotIdx]);
                                if (headerJson.Contains("HS256", StringComparison.OrdinalIgnoreCase))
                                {
                                    return "OAuthPkce";
                                }
                            }
                            catch
                            {
                                // Let default handler reject malformed token
                            }
                        }
                    }
                    return "FirebaseOidc";
                };
            })
            .AddJwtBearer("FirebaseOidc", options =>
            {
                var projectId = oauthService.FirebaseProjectId;
                options.Authority = $"https://securetoken.google.com/{projectId}";
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = $"https://securetoken.google.com/{projectId}",
                    ValidateAudience = true,
                    ValidAudience = projectId,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(1)
                };
            })
            .AddJwtBearer("OAuthPkce", options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = oauthService.SigningKey,
                    ValidateIssuer = true,
                    ValidIssuer = "comprei-no-topo-oauth",
                    ValidateAudience = true,
                    ValidAudience = "comprei-no-topo-api",
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(1)
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy("AllowlistedInvestor", policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(ctx =>
                {
                    var email = ctx.User.FindFirstValue(ClaimTypes.Email) ?? ctx.User.FindFirstValue("email");
                    var verified = ctx.User.FindFirstValue("email_verified");
                    return string.Equals(verified, "true", StringComparison.OrdinalIgnoreCase) &&
                           oauthService.IsEmailAllowed(email);
                });
            })
            .AddPolicy("AdminInvestor", policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(ctx =>
                {
                    var email = ctx.User.FindFirstValue(ClaimTypes.Email) ?? ctx.User.FindFirstValue("email");
                    var verified = ctx.User.FindFirstValue("email_verified");
                    return string.Equals(verified, "true", StringComparison.OrdinalIgnoreCase) &&
                           oauthService.IsEmailAllowed(email) &&
                           oauthService.IsAdmin(ctx.User);
                });
            });
    }

    private static void AddCompreiNoTopoCors(this IServiceCollection services)
    {
        services.AddCors(options =>
        {
            options.AddPolicy("StrictInvestorCors", policy =>
            {
                var configured = (Environment.GetEnvironmentVariable("CORS_ALLOWED_ORIGINS") ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(o => o != "*" && Uri.TryCreate(o, UriKind.Absolute, out _))
                    .ToArray();

                policy.SetIsOriginAllowed(origin =>
                {
                    if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
                    if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1")
                        return true;
                    return configured.Contains(uri.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase);
                })
                .WithMethods("GET", "POST", "PUT", "DELETE", "OPTIONS")
                .WithHeaders("Content-Type", "Authorization", "Idempotency-Key", "If-Match", "X-Expected-Revision", "X-File-Name", "X-Dataset-Type")
                .SetPreflightMaxAge(TimeSpan.FromHours(24));
            });
        });
    }

    private static void AddCompreiNoTopoRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddFixedWindowLimiter("api", limiter =>
            {
                limiter.PermitLimit = 240;
                limiter.Window = TimeSpan.FromMinutes(1);
                limiter.QueueLimit = 0;
            });
            options.AddFixedWindowLimiter("oauth", limiter =>
            {
                limiter.PermitLimit = 30;
                limiter.Window = TimeSpan.FromMinutes(1);
                limiter.QueueLimit = 0;
            });
            options.AddFixedWindowLimiter("ai", limiter =>
            {
                limiter.PermitLimit = 30;
                limiter.Window = TimeSpan.FromMinutes(1);
                limiter.QueueLimit = 0;
            });
        });
    }

    private static void AddCompreiNoTopoOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi("v1", options =>
        {
            options.AddSchemaTransformer((schema, context, _) =>
            {
                // These subtypes are identified by shape. JSON v1 never writes a $type tag.
                if (context.JsonTypeInfo.Type == typeof(Contracts.TickerFundamentalsResponse))
                    schema.Discriminator = null;
                return Task.CompletedTask;
            });
            options.AddDocumentTransformer((document, context, _) =>
            {
                var httpContext = context.ApplicationServices.GetService<IHttpContextAccessor>()?.HttpContext;
                var req = httpContext?.Request;
                var scheme = "https";
                if (req is not null)
                {
                    scheme = req.Headers.TryGetValue("X-Forwarded-Proto", out var fp) && !string.IsNullOrWhiteSpace(fp)
                        ? fp.ToString().Split(',')[0].Trim()
                        : req.Scheme;
                }
                var host = req is not null && req.Host.HasValue ? req.Host.Value : "localhost:5080";
                var publicBaseUrl = $"{scheme}://{host}";

                document.Servers = [new OpenApiServer { Url = publicBaseUrl }];
                document.Info = new OpenApiInfo
                {
                    Title = "Comprei no Topo — .NET 10 Clean Architecture API",
                    Version = "3.0.0",
                    Description = "API .NET 10 Minimal APIs (Clean Architecture) com persistência server-side de carteira no Firestore nomeado, dados compartilhados de mercado/sistema e RBAC (investor/admin)."
                };

                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                document.Components.SecuritySchemes["oauth2Pkce"] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.OAuth2,
                    Description = "OAuth 2.0 Authorization Code + PKCE (S256) validado via Firebase Auth + Allowlist.",
                    Flows = new OpenApiOAuthFlows
                    {
                        AuthorizationCode = new OpenApiOAuthFlow
                        {
                            AuthorizationUrl = new Uri($"{publicBaseUrl}/api/oauth/authorize", UriKind.Absolute),
                            TokenUrl = new Uri($"{publicBaseUrl}/api/oauth/token", UriKind.Absolute),
                            Scopes = new Dictionary<string, string>
                            {
                                ["market:read"] = "Consultar cotações, velas, catálogo, eventos, logos e notícias",
                                ["portfolio:read"] = "Consultar identidade autenticada e carteira",
                                ["portfolio:write"] = "Sincronizar, importar e gerenciar carteira",
                                ["ai:analyze"] = "Executar análises com Gemini",
                                ["admin:write"] = "Gerenciar dados compartilhados de mercado e sistema (admin)"
                            }
                        }
                    }
                };
                document.Components.SecuritySchemes["bearerAuth"] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    Description = "Firebase Auth ID Token (RS256) ou Access Token OAuth 2.0 PKCE (HS256)."
                };

                document.Security ??= [];
                document.Security.Add(new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference("oauth2Pkce", document)] = ["market:read", "portfolio:read", "ai:analyze"]
                });
                document.Security.Add(new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference("bearerAuth", document)] = []
                });

                return Task.CompletedTask;
            });
        });
    }
}
