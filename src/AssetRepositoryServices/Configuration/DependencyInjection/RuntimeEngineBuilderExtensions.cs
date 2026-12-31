using Meshmakers.Octo.Services.Methods.Idempotency;
using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using AssetRepositoryServices.Resources;
using GraphQL;
using GraphQL.Server.Transports.AspNetCore;
using GraphQL.Types.Relay;
using Meshmakers.Octo.Backend.AssetRepositoryServices;
using Meshmakers.Octo.Backend.AssetRepositoryServices.BlueprintLock;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Configuration;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Configuration.DependencyInjection.Options;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Consumers;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Caches;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.RequestHandling;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Observability;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Secrets;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.Configuration.DependencyInjection;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Meshmakers.Octo.Services.Infrastructure.Migrations;
using Meshmakers.Octo.ConstructionKit.Models.System.Files.Generated.System.Files.v1;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     DI extension methods for adding IdentityServer
/// </summary>
// ReSharper disable once UnusedMember.Global
public static class RuntimeEngineBuilderExtensions
{
    /// <summary>
    ///     Creates a builder.
    /// </summary>
    /// <param name="builder">The services.</param>
    /// <returns></returns>
    private static IRuntimeEngineBuilder AddOctoAssetRepositoryServices(this IRuntimeEngineBuilder builder)
    {
        JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.Clear();

        AddServices(builder);

        builder.Services.AddMemoryCache();

        // AB#5054: settings of the "Bearer" scheme (authority, issuer, and the AuthenticationType
        // label TenantAuthorizationMiddleware keys its tenant check off). Kept out of the
        // AddJwtBearer(...) delegate below on purpose — see ConfigureJwtBearerOptions.
        builder.Services.ConfigureOptions<ConfigureJwtBearerOptions>();

        builder.Services.AddAuthentication(authenticationOptions =>
            {
                authenticationOptions.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                authenticationOptions.DefaultChallengeScheme = InfrastructureCommon.OidcAuthenticationScheme;
            })
            .AddCookie(options =>
            {
                options.ExpireTimeSpan = AssetRepositoryServiceConstants.CookieExpireTimeSpan;
                options.Cookie.Name = AssetRepositoryServiceConstants.CookieName;

                options.Events = new CookieAuthenticationEvents
                {
                    OnRedirectToLogin = ctx =>
                    {
                        // If the request is an API request or an AJAX request, return 401 Unauthorized
                        if (!ctx.Request.Path.Value?.ToLower().Contains("graphql/playground",
                                StringComparison.CurrentCultureIgnoreCase) ?? true)
                        {
                            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                            return Task.CompletedTask;
                        }

                        ctx.Response.Redirect(ctx.RedirectUri);
                        return Task.CompletedTask;
                    },
                    OnRedirectToAccessDenied = ctx =>
                    {
                        // If the request is an API request or an AJAX request, return 403 Forbidden
                        if (!ctx.Request.Path.Value?.ToLower().Contains("graphql/playground",
                                StringComparison.CurrentCultureIgnoreCase) ?? true)
                        {
                            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                            return Task.CompletedTask;
                        }

                        ctx.Response.Redirect(ctx.RedirectUri);
                        return Task.CompletedTask;
                    }
                };
            })
            .AddOpenIdConnect(InfrastructureCommon.OidcAuthenticationScheme, options =>
            {
                var octoOptions = builder.Services.BuildServiceProvider()
                    .GetRequiredService<OctoAssetRepositoryServicesOptions>();

                options.Authority = octoOptions.Authority;
                //options.RequireHttpsMetadata = false;
                options.ResponseType = "code";

                options.ClientId = CommonConstants.AssetRepositoryServicesClientId;

                options.Scope.Clear();
                options.Scope.Add(CommonConstants.Scopes.OpenId);
                options.Scope.Add(CommonConstants.Scopes.Profile);
                options.Scope.Add(CommonConstants.Scopes.Email);
                options.Scope.Add(CommonConstants.Scopes.Role);
                options.Scope.Add(CommonConstants.OctoApiFullAccess);

                options.SaveTokens = true;

                options.ClaimActions.MapJsonKey("email_verified", "email_verified");
                options.GetClaimsFromUserInfoEndpoint = true;

                options.MapInboundClaims = false; // Don't rename claim types
                options.SaveTokens = true;

                options.Events = new Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectEvents
                {
                    OnRedirectToIdentityProvider = context =>
                    {
                        var tenantId = AssetRepositoryServiceConstants.GetTenantId(context.HttpContext);
                        if (!string.IsNullOrEmpty(tenantId))
                        {
                            context.ProtocolMessage.AcrValues = $"tenant:{tenantId}";
                        }

                        return Task.CompletedTask;
                    }
                };
            })
            // AB#5054: the bearer scheme's settings live in ConfigureJwtBearerOptions (registered
            // above) instead of an inline delegate. Do NOT add a delegate here — the options
            // factory would run it last, and an assignment to TokenValidationParameters would
            // silently discard the "Bearer" AuthenticationType the tenant gate depends on.
            .AddJwtBearer();


        builder.Services.AddAuthorization(options => options.AddAssetRepositoryPolicies());
        // AB#7319: handler and 403 reason writer of the central tenant role policies (TenantAdministrationPolicy,
        // DataModelManagementPolicy since AB#8529, StreamDataAdministrationPolicy since AB#8709).
        builder.Services.AddOctoTenantRoleAuthorization();
        AnyTenantRoleAuthorizationHandler.Register(builder.Services);

        // AB#6385: REST answers a blueprint-lock refusal with 403 problem details (code BLUEPRINT_LOCKED).
        builder.Services.AddMvcCore(options =>
            {
                options.Filters.Add<BlueprintLockedExceptionFilter>();
                // A runtime query MongoDB stopped at its time limit answers 504 problem details (code ASSET1008).
                options.Filters.Add<RuntimeQueryTimeoutExceptionFilter>();
            })
            .AddAuthorization();

        builder.Services.AddOctoApiVersioningAndDocumentation(options =>
        {
            options.Scopes = new Dictionary<string, string>
            {
                {
                    CommonConstants.OctoApiFullAccess,
                    CommonConstants.OctoApiFullAccessDisplayName
                },
                {
                    CommonConstants.OctoApiReadOnly,
                    CommonConstants.OctoApiReadOnlyDisplayName
                },
                {
                    CommonConstants.OctoApiDataModelManagement,
                    CommonConstants.OctoApiDataModelManagementDisplayName
                }
            };

            options.PolicyScopeMapping = new Dictionary<string, IEnumerable<string>>
            {
                {
                    AssetRepositoryServiceConstants.SystemAssetApiReadOnlyPolicy,
                    new List<string> { CommonConstants.OctoApiReadOnly }
                },
                {
                    AssetRepositoryServiceConstants.SystemAssetApiReadWritePolicy,
                    new List<string> { CommonConstants.OctoApiFullAccess }
                },
                {
                    AssetRepositoryServiceConstants.TenantAssetApiReadOnlyPolicy,
                    new List<string> { CommonConstants.OctoApiReadOnly }
                },
                {
                    AssetRepositoryServiceConstants.TenantAssetApiReadWritePolicy,
                    new List<string> { CommonConstants.OctoApiFullAccess }
                },
                {
                    AssetRepositoryServiceConstants.TenantAdministrationPolicy,
                    new List<string> { CommonConstants.OctoApiFullAccess }
                },
                {
                    // AB#8529: full-access scope plus the tenant role DataModelManagement
                    AssetRepositoryServiceConstants.DataModelManagementPolicy,
                    new List<string> { CommonConstants.OctoApiFullAccess }
                },
                {
                    // AB#8709: full-access scope plus the tenant role StreamDataAdmin
                    AssetRepositoryServiceConstants.StreamDataAdministrationPolicy,
                    new List<string> { CommonConstants.OctoApiFullAccess }
                }
            };

            options.XmlDocDataTransferObjectAssemblies =
            [
                typeof(ExportModelRequestByQueryDto).Assembly,
                typeof(OctoObjectId).Assembly
            ];
            options.XmlDocOperationAssemblies =
            [
                typeof(Program).Assembly
            ];

            options.ApiTitle = AssetTexts.Api_Title;
            options.ApiDescription = AssetTexts.Api_Description;

            options.ClientId = CommonConstants.AsserRepositoryServicesSwaggerClientId;
            options.AppName = AssetTexts.Backend_AssetServices_UserSchema_Swagger_DisplayName;
        }).AddVersion();

        // Add GraphQL services and configure options
        builder.Services.AddGraphQL(graphQlBuilder => graphQlBuilder
            .ConfigureExecutionOptions(options =>
            {
                options.EnableMetrics = true;
                var logger = options.RequestServices?.GetService<ILogger<OctoAssetRepositoryServicesOptions>>();
                options.UnhandledExceptionDelegate = ctx =>
                {
                    // A runtime query MongoDB stopped at its time limit, raised by a resolver that does not catch: the
                    // coded error ASSET1008 (logged once as a warning) instead of a generic resolver error.
                    if (RuntimeQueryTimeoutError.TryFind(ctx.OriginalException, out var timeout))
                    {
                        ctx.Exception = RuntimeQueryTimeoutError.CreateGraphQlError(timeout,
                            options.RequestServices?.GetService<ILoggerFactory>()
                                ?.CreateLogger(RuntimeQueryTimeoutError.LogCategory));
                        return Task.CompletedTask;
                    }

                    // An aggregation the engine refused above its bound, raised by a resolver that does not
                    // catch (e.g. a nested connection): the coded error ASSET1009.
                    if (RuntimeAggregationLimitError.TryFind(ctx.OriginalException, out var aggregationLimit))
                    {
                        ctx.Exception = RuntimeAggregationLimitError.CreateGraphQlError(aggregationLimit,
                            options.RequestServices?.GetService<ILoggerFactory>()
                                ?.CreateLogger(typeof(RuntimeAggregationLimitError)));
                        return Task.CompletedTask;
                    }

                    // AB#5528: a Secret attribute refused by a resolver that does not catch (e.g. a nested
                    // connection) still surfaces with the stable code instead of a generic resolver error.
                    if (ResolveConnectionContextExtensions.TryCreateSecretNotQueryableError(ctx.OriginalException,
                            out var secretError))
                    {
                        ctx.Exception = secretError;
                        return Task.CompletedTask;
                    }

                    // CK v2 (AB#5668): hidden / MethodOnly attribute refused by a resolver that does not catch.
                    if (ResolveConnectionContextExtensions.TryCreateAttributeAccessError(ctx.OriginalException,
                            out var accessError))
                    {
                        ctx.Exception = accessError;
                        return Task.CompletedTask;
                    }

                    logger?.LogError(ctx.OriginalException, "{Error} occurred", ctx.OriginalException.Message);

                    // AB#8228: MongoDB authentication failure (user re-created under a running tenant) —
                    // evict the tenant's stale pooled clients so the next request works without a restart.
                    // (Resolver exceptions are mostly mapped by HandleException, which calls the same hook.)
                    return GraphQlTenantPoolEviction.TryEvictAsync(ctx);
                };
            })
            // Add required services for GraphQL request/response de/serialization
            .AddSystemTextJson(c=>
            {
                c.Converters.Add(new CkIdAttributeIdConverter());
                c.Converters.Add(new CkIdAssociationRoleIdConverter());
                c.Converters.Add(new CkIdTypeIdConverter());
                c.Converters.Add(new CkIdRecordIdConverter());
                c.Converters.Add(new CkIdEnumIdConverter());
                c.Converters.Add(new CkModelIdConverter());

                c.Converters.Add(new RtCkIdAttributeIdConverter());
                c.Converters.Add(new RtCkIdAssociationRoleIdConverter());
                c.Converters.Add(new RtCkIdTypeIdConverter());
                c.Converters.Add(new RtCkIdRecordIdConverter());
                c.Converters.Add(new RtCkIdEnumIdConverter());

                // AB#5528: an RtSecretValue reaching the response serializer (e.g. a secret member of a
                // record inside a query cell) is written as the marker {"isSet":...}, never as its content.
                c.AddOctoSecretConverters();

                c.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            }) // For .NET Core 3+
            // AB#6189: exception details (stack traces, inner exceptions) only in Development or with
            // explicit opt-in GraphQl:ExposeExceptionDetails=true; messages and codes stay unchanged.
            .AddErrorInfoProvider(GraphQlErrorExposure.Configure)
            .AddDataLoader() // Add required services for DataLoader support
            .AddUserContextBuilder<TenantUserContextBuilder>()
            .AddGraphTypes() // Add all IGraphType implementors in assembly
            // AB#6624: first, so a refused request never opens a session or a transaction.
            .AddDocumentListener<FilesTenantGuardListener>()
            .AddDocumentListener<OctoSessionListener>()
            .AddDocumentListener<MutationScopeListener>()
            .AddDocumentListener<MongoStatsListener>()
            // octo.graphql.deprecated.calls - the visitor wraps only deprecated fields, the listener counts
            // their executed selections once per request with the outcome (docs/graphql-deprecation.md).
            .AddDocumentListener<DeprecatedFieldUsageListener>()
            .AddSchemaVisitor<DeprecatedFieldSchemaVisitor>()
            // AB#7020: one method call per mutation request, refused in the validation phase (also for cached documents).
            .AddValidationRule<OneMethodCallPerRequestRule>(useForCachedDocuments: true)
            // AB#8898: the unbounded runtime-entity query guard in front of the entry-point resolvers (API boundary only).
            .AddSchemaVisitor<RuntimeQueryGuardSchemaVisitor>()
            .Services.Register<IOctoSessionAccessor, OctoSessionAccessor>(GraphQL.DI.ServiceLifetime.Singleton)
        );

        // Tolerant of hosts without IConfiguration (integration-test service collections).
        builder.Services.AddOptions<GraphQlSecurityOptions>().Configure<IServiceProvider>((o, sp) =>
        {
            var configurationRoot = sp.GetService<IConfiguration>();
            o.EnforceMutationScope =
                bool.TryParse(configurationRoot?["GraphQl:EnforceMutationScope"], out var enforce) && enforce;
        });

        // Whole-request retry of runtime mutations whose transaction failed with TransientTransactionError.
        builder.Services.AddOptions<TransientTransactionRetryOptions>().Configure<IServiceProvider>((o, sp) =>
            sp.GetService<IConfiguration>()?.GetSection(TransientTransactionRetryOptions.SectionName).Bind(o));

        // AB#8559: stream-data reads need a stream-data role, staged Off/Warn/Enforce (default Warn). Bound from the
        // StreamDataReadAuthorization section when the host has a configuration (integration-test collections may not).
        builder.Services.AddOptions<StreamDataReadAuthorizationOptions>().Configure<IServiceProvider>((o, sp) =>
            sp.GetService<IConfiguration>()?.GetSection(StreamDataReadAuthorizationOptions.SectionName).Bind(o));
        builder.Services.TryAddSingleton<StreamDataReadRoleGate>();

        // AB#8898: unbounded runtime-entity queries at the GraphQL API boundary, staged Off/Warn/Enforce (default Warn,
        // MaxPageSize 1000). Bound from the RuntimeQueryGuard section when the host has a configuration.
        builder.Services.AddOptions<RuntimeQueryGuardOptions>().Configure<IServiceProvider>((o, sp) =>
            sp.GetService<IConfiguration>()?.GetSection(RuntimeQueryGuardOptions.SectionName).Bind(o));
        builder.Services.AddMetrics();
        builder.Services.TryAddSingleton<RuntimeQueryGuardMetrics>();
        builder.Services.TryAddSingleton<GraphQlDeprecationMetrics>();
        builder.Services.TryAddSingleton<DeprecatedFieldUsageTracker>();
        builder.Services.TryAddSingleton<RuntimeQueryGuard>();

        // Server-side time limit of runtime-entity queries (maxTimeMS), default 120 s, 0 = off. Bound from the
        // RuntimeQuery section when the host has a configuration; batch paths override it at the call site.
        builder.Services.AddOptions<RuntimeQueryOptions>().Configure<IServiceProvider>((o, sp) =>
            sp.GetService<IConfiguration>()?.GetSection(RuntimeQueryOptions.SectionName).Bind(o));

        builder.Services.AddSingleton<IDocumentExecuter<OctoSchema>, TenantDocumentExecutor>();

        return builder;
    }

    /// <summary>
    ///     Adds Octo.
    /// </summary>
    /// <param name="builder">The services.</param>
    /// <param name="systemOptionsSetupAction">Setup action for Octo system persistence</param>
    /// <param name="setupAction">The setup action of core services options</param>
    /// <returns></returns>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedMethodReturnValue.Global
    public static IRuntimeEngineBuilder AddOctoAssetRepositoryServices(this IRuntimeEngineBuilder builder,
        Action<OctoSystemConfiguration> systemOptionsSetupAction,
        Action<OctoAssetRepositoryServicesOptions> setupAction)
    {
        builder.Services.Configure(systemOptionsSetupAction);
        builder.Services.Configure(setupAction);
        return builder.AddOctoAssetRepositoryServices();
    }

    private static void AddServices(IRuntimeEngineBuilder builder)
    {
        builder.Services.AddOptions();
        builder.Services.AddSingleton(resolver =>
            resolver.GetRequiredService<IOptions<OctoAssetRepositoryServicesOptions>>().Value);
        builder.Services.AddSingleton(resolver =>
            resolver.GetRequiredService<IOptions<OctoSystemConfiguration>>().Value);
        builder.Services.AddSingleton<GraphQLHttpMiddlewareOptions>();
        builder.Services.ConfigureOptions<ConfigureOctoOpenApiOptions>();
        builder.Services.ConfigureOptions<ConfigureDistributionEventHubOptions>();

        // Add GraphQL types (GraphQL.Relay)
        builder.Services.AddTransient(typeof(ConnectionType<>));
        builder.Services.AddTransient(typeof(EdgeType<>));
        builder.Services.AddTransient<PageInfoType>();

        // GraphQL custom services
        builder.Services.AddSingleton<ISchemaContext, SchemaContext>();

        // AB#5544: secrets overview - RevealSecret@1 usage scan over the tenant's pipeline definitions.
        builder.Services.AddSingleton<IPipelineDefinitionSource, TenantPipelineDefinitionSource>();
        builder.Services.AddSingleton<SecretUsageScanner>();

        // AB#6171: the platform file system. AB#6480: the System.Files CK model (engine package) is installed into every
        // tenant by platform-services (service-managed), together with the default root "Files"; this service only
        // uses the generated types and registers no embedded model.
        // AB#6885: MongoDB lease per sibling name, so the name locks also hold across asset repository replicas. The
        // lease store writes through a raw admin client outside the request's transaction.
        builder.Services.AddSingleton<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.ITenantMongoDatabaseProvider,
            Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.TenantMongoDatabaseProvider>();
        builder.Services.AddSingleton<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.IFileSystemNameLeaseStore,
            Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.MongoFileSystemNameLeaseStore>();
        builder.Services.AddSingleton<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.FileSystemService>();
        builder.Services.AddSingleton<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.FileSystemMutationGuard>();
        builder.Services.AddSingleton<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.FileZipService>();
        // AB#6467: built-in data permissions of the file system (read: FileViewer/FileManagement, write:
        // FileManagement), until/unless the tenant carries its own policies for System.Files.
        Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.FileSystemPermissionBaselineServiceCollectionExtensions
            .AddFileSystemPermissionBaseline(builder.Services);
        // AB#6541: orphaned GridFS bytes of linked binaries are found and removed on demand (system API).
        Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.OrphanSweep.GridFsOrphanSweepServiceCollectionExtensions
            .AddGridFsOrphanSweep(builder.Services);


        builder.Services.AddOctoServiceInfrastructure("AssetRepositoryService", c =>
        {
            c.AddCommandClient<CreateIdentityDataCommandRequest>(QueueNames.CreateIdentityDataCommand);
            c.AddCommandClient<ExportRtByQueryCommandRequest>(QueueNames.ExportRtByQueryCommand);
            c.AddCommandClient<ExportRtByDeepGraphCommandRequest>(QueueNames.ExportRtByDeepGraphCommand);
            c.AddCommandClient<ImportRtCommandRequest>(QueueNames.ImportRtCommand);
            c.AddCommandClient<ImportCkCommandRequest>(QueueNames.ImportCkCommand);
            c.AddCommandClient<ImportCkBatchCommandRequest>(QueueNames.ImportCkBatchCommand);
            // AB#10950: the bot service's CK import methods ask for the REST pre-checks. Shared topology, safe under
            // competing consumers (no state between messages). MigratesLegacyCommand: the bot sends with the static
            // AddCommandClient, i.e. to the classic address {prefix}-{commandName} (a non-durable exchange); without it
            // this consumer declared a durable exchange of that name and every request failed with PRECONDITION_FAILED
            // (found on the lane stack). With it the consumer serves the classic sender address through the bridge.
            c.AddCommandConsumer<CkImportPreCheckConsumer, CkImportPreCheckRequest>(QueueNames.CkImportPreCheckCommand,
                CkImportPreCheckConsumer.EndpointOptions);
            c.AddBroadcastEventConsumer<TenantManagementConsumer, PosUpdateTenant>();
            c.AddBroadcastEventConsumer<TenantManagementConsumer, PreDeleteTenant>();
            // AB#7026: the dispatcher of the method resolver learns the live handlers from their announcements.
            c.AddCkMethodHandlerRegistryFeed();
        });

        // AB#7026 (F3.7): the typed method mutations call CK methods through the authorize-first gateway.
        builder.Services.AddCkMethodDispatcher();
        builder.Services.AddCkMethodAuthorization();
        builder.Services.AddCkMethodGateway();
        // AB#7824 (F3.5): keyed calls run at most once per tenant, method, caller and key, across all replicas. The claims live
        // in the tenant database (collection MethodIdempotency, part of the tenant backup); the store fails closed.
        builder.Services.AddCkMethodIdempotency();
        builder.Services.AddSingleton<ICkMethodIdempotencyStore,
            Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Methods.MongoMethodIdempotencyStore>();
        // AB#6893: methods the gateway owns itself run in-process (no bus hop, not announced), through the same pipeline.
        builder.Services.AddGatewayOwnedCkMethodHandlers();
        // AB#8444 (F3.6): runtime.operations reads the operation records of asynchronous methods from the system database
        // (collection MethodOperations, AB#8443 store), and the sweep of this reader ends operations whose handler was lost.
        builder.Services.AddCkMethodMongoOperationStore();
        builder.Services.AddCkMethodOperationReads();

        // Mongo-backed repositories + blueprint history/installations.
        // Don't call AddRuntimeEngine() here: Program.cs already does, and
        // a second call duplicates every IEnumerable-style registration
        // (most visibly the three IBlueprintCatalog instances surfaced via
        // BlueprintsQuery.catalogs in the studio).
        builder
            .AddMongoDbRuntimeRepository()
            .AddMongoBlueprintSupport()
            .AddRuntimeQueryTimeLimit();

        // Override engine's default LoggingBlueprintNotifications with the event-hub adapter
        builder.Services.AddSingleton<IBlueprintNotifications, DistributedBlueprintNotifications>();

        // Bind CK model + blueprint catalog options to configuration sections (if available).
        // This allows OCTO_LocalFileSystemCatalog__IsEnabled / __RootPath etc. env vars to work,
        // which is how the octo developer shell points the local catalogs at the per-checkout
        // $ROOTPATH/.octo/* directories instead of the central ~/.octo defaults.
        var tempProvider = builder.Services.BuildServiceProvider();
        var config = tempProvider.GetService<IConfiguration>();
        if (config != null)
        {
            // RootPath goes through ApplyRootPath so the catalog cache is co-located with the
            // content under the overridden root. A plain section bind sets RootPath but leaves
            // CacheDirectory at its ~/.octo default — content and cache would then live in
            // different trees (split-brain). When no RootPath override is present the call is a
            // no-op and the ~/.octo defaults are preserved.
            builder.Services.Configure<LocalFileSystemCatalogOptions>(options =>
            {
                config.GetSection("LocalFileSystemCatalog").Bind(options);
                options.ApplyRootPath(config["LocalFileSystemCatalog:RootPath"]);
            });
            builder.Services.Configure<LocalFileSystemBlueprintCatalogOptions>(options =>
            {
                config.GetSection("LocalFileSystemBlueprintCatalog").Bind(options);
                options.ApplyRootPath(config["LocalFileSystemBlueprintCatalog:RootPath"]);
            });
            builder.Services.Configure<PrivateGitHubCatalogOptions>(
                config.GetSection("PrivateOctoGitHub"));
            builder.Services.Configure<PublicGitHubCatalogOptions>(
                config.GetSection("PublicOctoGitHub"));

            // AB#5139: unlike the CK catalogs above, the blueprint catalogs had no configuration
            // binding in any service, so the blueprint repository stayed hard-wired to the
            // compiled-in defaults (meshmakers/blueprint-libraries-build @ main resp.
            // meshmakers.github.io). An instance could therefore not be pointed at its own
            // catalog repository, which is what forced the manual ImportCk/ImportRt workaround
            // on the 0.2-dev instance instead of installing from a lane-private catalog
            // (meshmakers/octo-catalog-dev).
            // Deliberately NOT the CK sections "PrivateOctoGitHub"/"PublicOctoGitHub": CK models
            // and blueprints may live in DIFFERENT repositories, so each gets its own section.
            // octo-helm-core already emits the matching env vars for this service only:
            // OCTO_PrivateOctoGitHubBlueprints__GitHubRepositoryOwner / __GitHubRepositoryName /
            // __GitHubRepositoryBranch / __GitHubPagesUri (plus __GitHubApiToken for write
            // access); same shape for OCTO_PublicOctoGitHubBlueprints__*.
            // Safe by default: GetSection on an absent section yields an empty section and Bind
            // then writes nothing, so installations that configure neither keep the compiled-in
            // defaults. AB#6112: GitHubBlueprintCatalogOptions.IsEnabled (engine default true) binds
            // from the same sections, so OCTO_PrivateOctoGitHubBlueprints__IsEnabled=false switches
            // the private blueprint catalog off (production: only released blueprints). The chart
            // emits it from assetRepository.blueprintCatalog.privateGitHubEnabled.
            builder.Services.Configure<PrivateGitHubBlueprintCatalogOptions>(
                config.GetSection("PrivateOctoGitHubBlueprints"));
            builder.Services.Configure<PublicGitHubBlueprintCatalogOptions>(
                config.GetSection("PublicOctoGitHubBlueprints"));
        }
        builder.Services.AddSingleton<IOctoService, OctoService>();

        // AB#7192: the scratch marker of tenants created with the opt-in scratch flag (system tenant configuration).
        builder.Services.AddSingleton<IScratchTenantMarkerStore, ScratchTenantMarkerStore>();

        // a tenant create with a blueprint applies it after the platform's base blueprints (identity roles).
        builder.Services.AddOptions<CreateTimeBlueprintOptions>()
            .BindConfiguration(CreateTimeBlueprintOptions.SectionName);
        builder.Services.AddTransient<ICreateTimeBlueprintApplier, CreateTimeBlueprintApplier>();

        // The values a blueprint update overwrites: off by default, switched on per installation. The limits in the same
        // section are read by the engine; a value it cannot work with stops the start instead of the next update.
        builder.Services.AddOptions<BlueprintBackupOptions>().BindConfiguration(BlueprintBackupOptions.SectionName)
            .ValidateOnStart();
        builder.Services.AddOptions<BlueprintSnapshotOptions>()
            .Validate(o => o is { KeepPerBlueprint: > 0, MaxDocumentBytes: > 1024 and <= 15_000_000, MaxTotalBytes: > 0, LockMinutes: > 0 },
                $"{BlueprintSnapshotOptions.SectionName}: KeepPerBlueprint, MaxTotalBytes and LockMinutes must be positive, " +
                "MaxDocumentBytes must be between 1025 and 15000000.")
            .ValidateOnStart();
        builder.Services.AddTransient<IBlueprintSnapshotReader, BlueprintSnapshotReader>();

        // AB#5432: CK model health as a platform function instead of a blueprint pipeline.
        //
        // The status service is the piece the REST endpoint and the sweep share — transient because
        // ICatalogService is, and a scope-per-sweep keeps the sweep off the request pipeline's
        // lifetimes entirely.
        builder.Services.AddTransient<ICkModelLibraryStatusService, CkModelLibraryStatusService>();
        builder.Services.AddTransient<ICkIndexStateService, CkIndexStateService>();
        // AB#8492: validate a CK model draft without importing it (Models/ValidateCk, MCP validate_ck_model)
        builder.Services.AddTransient<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation.ICkModelDraftValidator, Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation.CkModelDraftValidator>();
        // AB#10950: the CK import pre-checks of Models/ImportCk|ImportFromCatalog[Batch], also answered on the bus for the
        // bot service's import methods (CkImportPreCheckConsumer). ModelsController builds its own instance from the same
        // dependencies; this registration serves the consumer.
        builder.Services.AddTransient<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkImport.ICkImportPreCheckService>(sp =>
            new Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkImport.CkImportPreCheckService(
                sp.GetRequiredService<Meshmakers.Octo.ConstructionKit.Contracts.Services.ICatalogService>(),
                sp.GetRequiredService<Meshmakers.Octo.ConstructionKit.Contracts.Serialization.ICkJsonSerializer>(),
                sp.GetRequiredService<Meshmakers.Octo.ConstructionKit.Contracts.Serialization.ICkSerializer>(),
                sp.GetRequiredService<Meshmakers.Octo.Common.DistributionEventHub.Services.IDistributedCacheService>(),
                sp.GetRequiredService<Meshmakers.Octo.Runtime.Contracts.MongoDb.ISystemContext>(),
                sp.GetRequiredService<ICkModelLibraryStatusService>(),
                sp.GetRequiredService<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation.ICkModelDraftValidator>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkImport.CkImportPreCheckService>>()));
        // Validate a blueprint draft without installing it (blueprints/validate, MCP validate_blueprint)
        builder.Services.AddTransient<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintValidation.IBlueprintDraftValidationService, Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintValidation.BlueprintDraftValidationService>();
        // AB#6871: the tenant upgrade guard of blueprint apply and update (the engine's BlueprintService asks it).
        builder.Services.AddTransient<IBlueprintCkUpgradeGuard, BlueprintCkUpgradeGuard>();
        // AB#6550: only a UserManagement caller of the tenant may install a pipeline role grant for all adapters
        // (the engine's BlueprintService asks every registered seed guard before it writes anything).
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddTransient<IBlueprintGrantAdapterLookup, BlueprintGrantAdapterLookup>();
        builder.Services.AddTransient<IBlueprintSeedGuard, BlueprintPipelineRoleGrantSeedGuard>();
        builder.Services.AddTransient<ITenantObservabilityOptIn, TenantObservabilityOptIn>();
        builder.Services.AddHostedService<CkModelObservabilitySweepService>();
    }
}