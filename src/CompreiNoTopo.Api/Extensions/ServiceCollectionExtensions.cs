using CompreiNoTopo.Api.Configuration;
using CompreiNoTopo.Infrastructure.Jobs;
using Microsoft.AspNetCore.HttpOverrides;
using System.Net;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Api.Security;
using Microsoft.AspNetCore.Authorization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Threading.RateLimiting;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Insights;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Application.UseCases.Settings;
using CompreiNoTopo.Infrastructure.Ai;
using CompreiNoTopo.Infrastructure.Analytics;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Notifications;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Infrastructure.Settings;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Polly;

namespace CompreiNoTopo.Api.Extensions;

public static class ServiceCollectionExtensions
{
    private static IHttpClientBuilder AddUpstreamResilience(this IHttpClientBuilder client, int seconds)
    {
        var timeout = TimeSpan.FromSeconds(seconds);
        client.AddStandardResilienceHandler(options =>
        {
            options.TotalRequestTimeout.Timeout = timeout;
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(Math.Max(2, seconds * 0.7));
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(Math.Max(30, seconds * 2));
            var transient = options.Retry.ShouldHandle;
            options.Retry.ShouldHandle = args =>
                args.Context.GetRequestMessage() is { Method.Method: "GET" or "HEAD" or "OPTIONS" } request &&
                !SpendsQuota(request, args.Outcome.Result)
                    ? transient(args) : ValueTask.FromResult(false);
            options.Retry.MaxRetryAttempts = 1;
            options.Retry.Delay = TimeSpan.FromMilliseconds(150);
            options.Retry.UseJitter = true;
        });
        // The standard handler sets an infinite HttpClient timeout. Bound body buffering too.
        return client.ConfigureHttpClient(http => http.Timeout = timeout);
    }

    // This provider has a monthly quota. A retry with the key spends it twice, and a retry on 429 waits for
    // Retry-After in here until the caller gives up, so the refusal never reaches the code that pauses it.
    private static bool SpendsQuota(HttpRequestMessage request, HttpResponseMessage? response) =>
        request.RequestUri?.Host == "brapi.dev" &&
        (request.Headers.Authorization != null || response?.StatusCode == HttpStatusCode.TooManyRequests);

    // Authorization services are also constructed on anonymous probes. Only a job needs the store.
    private sealed class JobReceipts(Func<IJobReceipts> resolve) : IJobReceipts
    {
        public Task<bool> TryBeginAsync(string run, CancellationToken ct) => resolve().TryBeginAsync(run, ct);
    }

    public static IServiceCollection AddCompreiNoTopoCore(this IServiceCollection services, IConfiguration config)
    {
        services.AddMemoryCache(options => options.SizeLimit = 512);
        services.AddHealthChecks().AddCheck("process", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy());
        services.AddProblemDetails();
        services.AddExceptionHandler<SafeExceptionHandler>();
        services.PostConfigure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            // Exact peers only. A whole private subnet cannot identify the immediate proxy.
            options.KnownProxies.Clear();
            options.KnownProxies.Add(IPAddress.Loopback);
            options.KnownProxies.Add(IPAddress.IPv6Loopback);
            options.KnownIPNetworks.Clear();
            foreach (var ip in (config["Proxy:KnownProxies"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var address = IPAddress.Parse(ip);
                if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
                    address.Equals(IPAddress.Broadcast) || address.IsIPv6Multicast ||
                    address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && address.GetAddressBytes()[0] >= 224)
                    throw new InvalidOperationException("Proxy:KnownProxies requires individual unicast addresses");
                if (!options.KnownProxies.Contains(address)) options.KnownProxies.Add(address);
            }
        });
        services.AddSingleton<JobReservations>();
        services.AddScoped<PortfolioMaintenanceWorker>();
        services.AddScoped<WealthHistoryBackfill>();
        services.AddScoped<IMarketRoutines, MarketRoutines>();
        services.AddSingleton<MarketEnrichment>();
        services.AddSingleton<OfficialMarketCollector>();
        services.AddSingleton<IPortfolioIndicators>(sp => sp.GetRequiredService<OfficialMarketCollector>());
        services.AddSingleton<BrazilDisclosures>();
        services.AddSingleton<EdgarDisclosures>();
        services.AddHttpClient("OfficialDisclosures", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
            client.MaxResponseContentBufferSize = 64_000_000;
        }).AddUpstreamResilience(45);
        services.AddScoped<PortfolioFundamentalsWorker>();
        services.AddHttpClient("MarketPages", client =>
        {
            client.MaxResponseContentBufferSize = 6_000_000;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
        }).AddUpstreamResilience(6);
        services.AddSingleton<FundamentalsWorker>();
        services.AddHttpClient("Fundamentus", client =>
        {
            client.MaxResponseContentBufferSize = 8_000_000;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
        }).AddUpstreamResilience(15);
        services.AddHttpContextAccessor();

        var oauthService = new OAuthPkceService(config);
        services.AddSingleton(oauthService);
        services.AddSingleton<IInvestorSignIn>(sp => sp.GetRequiredService<OAuthPkceService>());
        services.AddScoped<IAuthorizationCodes, AuthorizationCodes>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISettingsStore, FirestoreSettingsStore>();
        services.AddSingleton<ISettings, PlatformSettings>();
        services.AddSingleton<IMarketSessions, MarketSessions>();
        services.AddSingleton<IAiUsageReader, FirestoreAiUsage>();
        services.AddSingleton<IAccessDirectory, AccessDirectory>();
        services.AddScoped<ManageSettings>();
        services.AddScoped<QueryBrapiUsage>();
        services.AddScoped<QueryAiUsage>();
        services.AddSingleton<IInsightStore, FirestoreInsightStore>();
        services.AddSingleton<IAiBudget, FirestoreAiBudget>();
        services.AddSingleton<ISharedNotes, FirestoreSharedNotes>();
        services.AddScoped<QueryAiBudget>();
        services.AddScoped<ReadLetters>();
        services.AddScoped<ManageTheses>();
        services.AddScoped<TrackSeenFindings>();
        services.AddScoped<WriteLetter>();
        services.AddScoped<ExplainAnswer>();
        services.AddScoped<CheckThesis>();
        services.AddScoped<ReadEarningsNote>();
        services.AddSingleton(sp => PortfolioReportOptions.Read(
            sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILogger<PortfolioReportOptions>>()));
        services.AddSingleton<IPortfolioProducts>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddScoped<CreateProductHandler>();
        services.AddSingleton<FirestoreAccessStore>();
        services.AddSingleton<ICodeStore>(sp => sp.GetRequiredService<FirestoreAccessStore>());
        services.AddSingleton<IJobReceipts>(sp => new JobReceipts(() => sp.GetRequiredService<FirestoreAccessStore>()));
        services.AddHttpClient<IAccountStatus, FirebaseAccountStatus>().AddUpstreamResilience(5);
        services.AddScoped<IAuthorizationHandler, OperationHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, AccessResultHandler>();
        services.AddSingleton<B3OfficialMarketDataService>();
        services.AddSingleton<CvmFiiDividendsService>();
        services.AddSingleton<BrapiBudget>();
        services.AddSingleton<BrapiClient>();
        services.AddSingleton<IBrapiUsageReader>(sp => sp.GetRequiredService<BrapiClient>());
        services.AddSingleton<BrapiCatalog>();
        services.AddSingleton<IFinancialStatementsReader, BrapiFinancialsReader>();
        services.AddSingleton<IRealEstateFundReader, BrapiFiiReader>();
        services.AddSingleton<IScreenerReader, BrapiScreenerReader>();
        services.AddSingleton<IFundHoldingsReader, BrapiHoldingsReader>();
        services.AddSingleton<IListedSectorReader, BrapiSectorReader>();
        services.AddSingleton<IFundamentalsComparisonReader, FundamentalsComparisonReader>();
        services.AddSingleton<IClosesComparisonReader, ClosesComparisonReader>();
        services.AddSingleton<BrapiNewsReader>();
        services.AddSingleton<IOwnershipReader, BrapiOwnershipReader>();
        services.AddSingleton<IOptionsReader, BrapiOptionsReader>();
        services.AddSingleton<NamedAlertStore>();
        services.AddSingleton<IStreetModeReader, NamedStreetModeReader>();
        services.AddSingleton<IPushSender, PushSender>();
        services.AddScoped<IAlertsEvaluator, AlertsWorker>();
        services.AddSingleton<AnalyticsConsent>();
        // Without the stream and the secret nothing is sent.
        services.AddSingleton<IProductEvents>(sp => GaMeasurementSender.Configured(sp.GetRequiredService<IConfiguration>())
            ? ActivatorUtilities.CreateInstance<GaMeasurementSender>(sp) : NoProductEvents.Instance);
        services.AddSingleton<ITickerRenameReader>(sp => sp.GetRequiredService<BrapiCatalog>());
        services.AddSingleton<IListedFundKindReader>(sp => sp.GetRequiredService<BrapiCatalog>());
        services.AddSingleton(RuntimeSwitches.MarketSources);
        services.AddSingleton<MarketProxyService>();
        services.AddSingleton<IBenchmarkHistory, BenchmarkHistory>();
        services.AddSingleton<IDividendMarketProbe, DividendMarketProbe>();
        services.AddSingleton<IDividendSourceReconciliationService, DividendSourceReconciliationService>();
        services.AddSingleton<IOfficialDividendCacheSyncService, OfficialDividendCacheSyncService>();
        services.AddSingleton<ILiveQuoteProvider>(sp => sp.GetRequiredService<MarketProxyService>());
        services.AddSingleton<NewsAndLogoService>();
        services.AddSingleton<MarketCalendarService>();
        services.AddSingleton<GeminiAiService>();
        services.AddSingleton<FirestoreInvestorFlowStore>();
        services.AddSingleton(RuntimeSwitches.InvestorFlow);
        services.AddHttpClient("B3InvestorFlow", client =>
        {
            client.BaseAddress = new Uri("https://arquivos.b3.com.br/bdi/table/");
            client.MaxResponseContentBufferSize = 512_000;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
        }).AddUpstreamResilience(15);
        services.AddSingleton<DadosDeMercadoService>();
        // Reuse each provider's cache, locks and cooldown state across the read ports and workers.
        services.AddSingleton<IMarketDiscovery>(sp => sp.GetRequiredService<MarketProxyService>());
        services.AddSingleton<IMarketIntelligence>(sp => sp.GetRequiredService<DadosDeMercadoService>());
        services.AddSingleton<IMarketMedia>(sp => sp.GetRequiredService<NewsAndLogoService>());
        services.AddSingleton<IMarketCalendar>(sp => sp.GetRequiredService<MarketCalendarService>());
        services.AddSingleton<IInvestorAnalysis>(sp => sp.GetRequiredService<GeminiAiService>());
        services.AddSingleton<IInsightWriter>(sp => sp.GetRequiredService<GeminiAiService>());
        services.AddSingleton<IOfficialIndicatorsReader>(sp => sp.GetRequiredService<OfficialMarketCollector>());
        services.AddSingleton<IConsolidatedMarketReader>(sp => sp.GetRequiredService<MarketEnrichment>());
        services.AddScoped<QueryMarketQuotes>();
        services.AddScoped<QueryCorporateEvents>();
        services.AddScoped<QueryAssetProfile>();
        services.AddScoped<AnalyzeAsset>();
        services.AddSingleton<TreasuryPriceService>();
        services.AddSingleton<ITreasuryPriceProvider>(sp => sp.GetRequiredService<TreasuryPriceService>());
        services.AddSingleton<ITreasuryIndicatorReader>(sp => sp.GetRequiredService<TreasuryPriceService>());

        // Firestore Persistence (Named Database via ADC)
        services.AddSingleton<FirestoreDbFactory>();
        services.AddSingleton<IPortfolioReleaseSource, FilePortfolioReleaseSource>();
        services.AddSingleton<PortfolioReleases>();
        services.AddSingleton<FirestorePortfolioRepository>();
        services.AddSingleton<IPortfolioReader>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddSingleton<IPortfolioCommitter>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddSingleton<IPortfolioProjection>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddSingleton<IPlanLedger>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddSingleton<IOperationReceipts>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddSingleton<IImportProgress>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddSingleton<IPortfolioRecovery>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddSingleton<IClassTargets>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddSingleton<ITaxInputsStore>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddSingleton<IPortfolioMaintenance>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddSingleton<ISharedMarketRepository, FirestoreSharedMarketRepository>();

        // Application UseCases (Portfolio)
        if (config.GetValue<bool>("Portfolio:NamedAlerts"))
            services.AddSingleton<IPortfolioAlerts>(_ => new NamedPortfolioAlerts());
        services.AddSingleton<IPortfolioOverview>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddScoped<QueryPortfolioOverview>();
        services.AddSingleton<ITradingCalendar, BrapiTradingCalendar>();
        services.AddScoped<QueryPortfolioWidget>();
        services.AddScoped<IPortfolioExposure, PortfolioExposure>();
        services.AddSingleton<ISourceNoticeReader, SourceNoticeReader>();
        services.AddScoped<GetPortfolioUseCase>();
        services.AddScoped(sp => new ProjectIncomeEvidence(
            () => sp.GetRequiredService<PortfolioReleases>().Archive,
            ct => sp.GetRequiredService<ITreasuryPriceProvider>().GetDailyPtaxSalesAsync(ct),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<PortfolioReleases>()));
        services.AddSingleton<ITransactionPageReader>(sp => sp.GetRequiredService<FirestorePortfolioRepository>());
        services.AddScoped<ILedgerReader, LedgerReader>();
        services.AddScoped<IMarketEvidenceReader, MarketEvidenceReader>();
        services.AddScoped<QueryLedgerHandler>();
        services.AddScoped<TaxPortfolioHandler>();
        services.AddScoped<AddTransactionUseCase>();
        services.AddScoped<EditTransactionUseCase>();
        services.AddScoped<DeleteTransactionUseCase>();
        services.AddScoped<UpdateClassTargetsUseCase>();
        services.AddScoped<ImportPortfolioUseCase>();
        services.AddScoped<ImportBatchUseCase>();
        services.AddSingleton<IStatementReader, CompreiNoTopo.Infrastructure.Statements.PdfStatementReader>();
        // One line per issuer layout. Routes, contract and storage do not change with a new one.
        services.AddSingleton<IStatementSource, IfmStatementSource>();
        services.AddSingleton<StatementSources>();
        services.AddScoped<PreviewStatementHandler>();
        services.AddScoped<ImportStatementUseCase>();
        services.AddScoped<ExportPortfolioUseCase>();
        services.AddScoped<ResetPortfolioUseCase>();
        services.AddScoped<ReconcilePortfolioUseCase>();
        services.AddScoped<UpdateAssetValuationUseCase>();

        // Upstream HTTP Clients
        services.AddHttpClient("MarketUpstream", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
        }).AddUpstreamResilience(8);

        // A request with the key is repeated by the client that counts it, never in here.
        services.AddHttpClient(BrapiClient.Upstream, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
            client.MaxResponseContentBufferSize = 16_000_000;
        }).AddUpstreamResilience(10);

        services.AddHttpClient(PushSender.Upstream, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
            client.MaxResponseContentBufferSize = 64_000;
        }).AddUpstreamResilience(10);

        // The address has the secret, so this client logs no request. The policy logs the failures, which pass clean through the last handler.
        services.AddHttpClient(GaMeasurementSender.Upstream, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
            client.MaxResponseContentBufferSize = 64_000;
        }).RemoveAllLoggers().AddUpstreamResilience(2).AddHttpMessageHandler(() => new GaMeasurementSender.Discreet());

        services.AddHttpClient("B3OfficialUpstream", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
        }).AddUpstreamResilience(300);

        services.AddHttpClient("DadosDeMercadoUpstream", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo-DotNet10/3.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }).AddUpstreamResilience(6);

        services.AddHttpClient("BcbCalendarUpstream", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }).AddUpstreamResilience(8);

        services.AddHttpClient("FedCalendarUpstream", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
            client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        }).AddUpstreamResilience(8);

        services.AddHttpClient("LogoUpstream", client =>
        {
            client.MaxResponseContentBufferSize = LogoPolicy.MaxBytes;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CompreiNoTopo-DotNet10/3.0)");
        }).ConfigurePrimaryHttpMessageHandler(LogoPolicy.Transport).AddUpstreamResilience(4);

        services.AddHttpClient("GeminiUpstream", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo-DotNet10/3.0");
        }).AddUpstreamResilience(30);

        services.AddSingleton<JobProviderLimits>();
        services.AddTransient<JobProviderHandler>();
        foreach (var name in new[] { "OfficialDisclosures", "MarketPages", "Fundamentus", "B3InvestorFlow",
            "MarketUpstream", BrapiClient.Upstream, "B3OfficialUpstream", "DadosDeMercadoUpstream" })
            services.AddHttpClient(name).AddHttpMessageHandler<JobProviderHandler>();

        services.AddCompreiNoTopoAuth(oauthService);
        services.AddCompreiNoTopoCors(oauthService);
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
                    var value = context.Request.Headers.Authorization.ToString();
                    // Only select a validator here. No unverified claim is used for authorization.
                    if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && value.Length < 16384)
                    {
                        var handler = new JwtSecurityTokenHandler();
                        var raw = value[7..].Trim();
                        try
                        {
                            if (handler.CanReadToken(raw))
                                return handler.ReadJwtToken(raw).Issuer switch
                                {
                                    JobIdentity.Issuer => "GitHubJob",
                                    "comprei-no-topo-oauth" => "OAuthPkce",
                                    _ => "FirebaseOidc"
                                };
                        }
                        catch (ArgumentException) { }
                    }
                    return "FirebaseOidc";
                };
            })
            .AddJwtBearer("GitHubJob", options =>
            {
                options.MapInboundClaims = false;
                options.Authority = JobIdentity.Issuer;
                options.TokenValidationParameters = Validation(JobIdentity.Issuer, JobIdentity.Audience, SecurityAlgorithms.RsaSha256);
            })
            .AddJwtBearer("FirebaseOidc", options =>
            {
                options.MapInboundClaims = false;
                options.Authority = oauthService.FirebaseIssuer;
                options.TokenValidationParameters = Validation(oauthService.FirebaseIssuer, oauthService.FirebaseProjectId,
                    SecurityAlgorithms.RsaSha256);
            })
            .AddJwtBearer("OAuthPkce", options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = Validation("comprei-no-topo-oauth", "comprei-no-topo-api",
                    SecurityAlgorithms.HmacSha256);
                options.TokenValidationParameters.IssuerSigningKey = oauthService.SigningKey;
            });

        var builder = services.AddAuthorizationBuilder();
        var deny = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(_ => false).Build();
        builder.SetDefaultPolicy(deny).SetFallbackPolicy(deny);
        foreach (var name in new[] { "AllowlistedInvestor", "AdminInvestor", "MarketJob" })
            builder.AddPolicy(name, policy => policy.RequireAuthenticatedUser().AddRequirements(new OperationRequirement(name)));

        static TokenValidationParameters Validation(string issuer, string audience, string algorithm) => new()
        {
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            ValidAlgorithms = [algorithm],
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.Zero
        };
    }

    private static void AddCompreiNoTopoCors(this IServiceCollection services, OAuthPkceService oauth)
    {
        services.AddCors(options =>
        {
            options.AddPolicy("StrictInvestorCors", policy =>
            {
                policy.SetIsOriginAllowed(oauth.IsAllowedOrigin)
                .WithMethods("GET", "POST", "PUT", "DELETE", "OPTIONS")
                .WithHeaders("Content-Type", "Authorization", "Idempotency-Key", "If-Match", "X-Expected-Revision", "X-File-Name", "X-Dataset-Type", "If-None-Match")
                .WithExposedHeaders("ETag")
                .SetPreflightMaxAge(TimeSpan.FromHours(24));
            });
        });
    }

    private static void AddCompreiNoTopoRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                Partition("entry", RuntimeSwitches.PermitsPerMinute(context, "global")));
            foreach (var name in new[] { "api", "oauth", "ai" })
            {
                options.AddPolicy(name, context =>
                {
                    var actor = context.User;
                    var key = actor.Identity?.IsAuthenticated == true ?
                        actor.FindFirstValue("iss") + "/" + actor.FindFirstValue("sub") : "anonymous";
                    return Partition(key, RuntimeSwitches.PermitsPerMinute(context, name));
                });
            }
            // The limit is part of the key: another number opens another window, without a restart.
            static RateLimitPartition<string> Partition(string key, int limit) =>
                RateLimitPartition.GetFixedWindowLimiter(limit + "/" + key, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = limit,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                });
        });
    }

    private static void AddCompreiNoTopoOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi("v1", options =>
        {
            var defaultId = options.CreateSchemaReferenceId;
            options.CreateSchemaReferenceId = type => type.Type == typeof(Contracts.PortfolioReadResponse)
                ? "PortfolioSnapshot" : defaultId(type);
            options.AddSchemaTransformer((schema, context, _) =>
            {
                // These subtypes are identified by shape. JSON v1 never writes a $type tag.
                if (context.JsonTypeInfo.Type == typeof(Contracts.TickerFundamentalsResponse))
                    schema.Discriminator = null;
                return Task.CompletedTask;
            });
            options.AddDocumentTransformer((document, context, _) =>
            {
                var publicBaseUrl = context.ApplicationServices.GetRequiredService<OAuthPkceService>().PublicOrigin;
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
