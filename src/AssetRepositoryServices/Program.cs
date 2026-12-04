using Meshmakers.Octo.Services.Infrastructure.DataProtection;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Configuration;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Observability;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.StreamData;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Extensions;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Meshmakers.Octo.Services.Observability;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Extensions;
using OpenTelemetry.Metrics;
using NLog;
using NLog.Web;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

// NLog: Set up the logger first to catch all errors
var nLogFactory = LogManager.Setup().RegisterNLogWeb().LoadConfigurationFromFile("nlog.config").LogFactory;
var logger = nLogFactory.GetCurrentClassLogger();

try
{
    logger.Debug("init main");

    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = Directory.GetCurrentDirectory(),
        WebRootPath = "wwwroot",
    });

    builder.AddObservability()
        .AddStreamDataHealthCheck()
        .AddSystemContextHealthCheck();

    // NLog: Setup NLog for Dependency injection
    builder.Logging.ClearProviders();
    builder.Logging.SetMinimumLevel(LogLevel.Trace);
    builder.Host.UseNLog();

    // additional providers here needed.
    // allow environment variables to override values from other providers.
    builder.Configuration.AddEnvironmentVariables("OCTO_").AddCommandLine(args)
        .AddUserSecrets(typeof(Program).Assembly, true);

    // Scoped like the other services: the startup pipeline (DefaultConfigurationInitializationService sets
    // DeferTenantStart and queues the tenants, TenantStartupInitializationService starts them) must see the SAME
    // instance. As transient, the deferred list was lost and StartTenantAsync never ran at startup.
    builder.Services.AddScoped<IDefaultConfigurationCreatorService, DefaultConfigurationCreatorService>();

    // AB#6171: per-cluster limits of the platform file system (OCTO_Files__…).
    builder.Services.Configure<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.FilesOptions>(
        builder.Configuration.GetSection(
            Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.FilesOptions.SectionName));
    builder.Services.AddCors();

    // AB#5432: CK model health sweep. Bound from configuration, so a cluster tunes it with
    // OCTO_OBSERVABILITY__CKMODEL__* without a rebuild; the defaults are the intended behaviour.
    builder.Services.Configure<CkModelObservabilityOptions>(
        builder.Configuration.GetSection(CkModelObservabilityOptions.SectionName));

    // Register the asset-repository meter on THIS service's meter provider, in addition to the
    // registration in octo-common-services' ObservabilityBuilder.
    //
    // Both, on purpose. The builder registration is where a meter belongs long-term — it is how
    // Meshmakers.Octo.Communication and Meshmakers.Octo.MongoDb are wired, and registering a meter
    // for every service is harmless because a service that emits nothing on it exports nothing. But
    // it only takes effect once this service consumes a Meshmakers.Octo.Services.Observability build
    // that contains it, and an unregistered meter does not fail, warn or log: the instruments are
    // created, the measurements are taken, and the exporter drops every one of them. That is exactly
    // the AB#5430 failure mode — metrics produced correctly and then dropped on the floor for
    // months. The local registration makes this service's own metrics independent of that package
    // rollout, which is the difference between "works on deploy" and "works two trains later".
    // the GraphQL deprecation counter (octo.graphql.deprecated.calls) is exported from here, the one place;
    // its meter belongs to this service only, so it is not registered in octo-common-services' ObservabilityBuilder.
    builder.Services.ConfigureOpenTelemetryMeterProvider(metrics => metrics
        .AddMeter(CkModelObservabilityMetrics.MeterName)
        .AddMeter(GraphQlDeprecationMetrics.MeterName));

    // AB#5054: start the *user*-token half of the tenant gate in its migration mode. AB#5054 set
    // TokenValidationParameters.AuthenticationType = "Bearer" (ConfigureJwtBearerOptions), which is
    // what makes TenantAuthorizationMiddleware run at all here — before that it was a silent no-op
    // on every bearer request. The service-token half has always been staged; the user half was
    // not, so switching the label on would flip it from "never checked" to "always 403" in one
    // step, on the platform's most-used API.
    //
    // There is a known, deliberate cross-tenant caller on that path: meshmakers-app queries this
    // service's GraphQL endpoint for the tenant topology (`available-tenants.service.ts`) and for
    // the landing capability probe (`tenant-provisioning.service.ts`) with the *user's own* token
    // against the root/parent tenant's route. Its own code already anticipates a 403 and degrades,
    // but the degradation is user-visible: a bare "/" visit lands on /no-tenant?reason=unresolved
    // for every user whose token tenant is not the root tenant. That app is live in production, so
    // this must not be armed blind.
    //
    // LogOnly therefore writes the inventory this rollout was always supposed to be decided on
    // (warning per foreign-tenant access, naming subject, client id and both tenants) while
    // changing no outcome. Flip an environment with
    // OCTO_TENANTAUTHORIZATION__USERTOKENENFORCEMENT=Enforce once that log is clean; the code
    // default below is deliberately registered BEFORE the section binding, so configuration wins.
    builder.Services.AddOctoTenantAuthorization(o =>
        o.UserTokenEnforcement = UserTokenTenantEnforcementMode.LogOnly);

    // AB#5032 (wired here with AB#5047): lets an operator narrow the client-credentials
    // exemption of UseOctoTenantAuthorization() per environment (OCTO_TENANTAUTHORIZATION__…).
    // The defaults reproduce the previous behaviour and only add the audit log.
    builder.Services.AddOctoTenantAuthorization(builder.Configuration);

    builder.Services.AddOctoTenantIdRouteConstraint();

    // Bind blueprint variable context (octo.version/environment/systemTenantId) so the
    // default IBlueprintVariableProvider surfaces values from helm-injected
    // OCTO_BLUEPRINTS__* environment variables instead of falling back to defaults.
    builder.Services.Configure<OctoBlueprintVariablesOptions>(options =>
        builder.Configuration.GetSection(OctoBlueprintVariablesOptions.SectionName).Bind(options));

    // Deploy-deciding communication types: CommunicationWriteAuthorization:Mode=Enforce keeps the engine's per-type
    // writer sets armed (lower bound of DataPermissions:DefaultWriters:TypeRolesMode, docs/communication-write-guard.md).
    builder.Services.AddCommunicationWriteModeLowerBound();

    builder.Services.AddRuntimeEngine()
        .AddOctoAssetRepositoryServices(
            systemOptions => builder.Configuration.GetSection("System").Bind(systemOptions),
            options => builder.Configuration.GetSection("AssetRepository").Bind(options))
        .AddCrateDbStreamDataRepository<ConfigureStreamDataConfiguration>()
        .AddRollupOrchestratorBackgroundService()
        .AddRecomputeOrchestratorBackgroundService()
        .AddComputedColumnBackfillBackgroundService()
        .AddDisplayRuleSweepBackgroundService();

    // Persisted Data Protection key ring shared by all replicas (cookies, OIDC state, antiforgery survive load
    // balancing and restarts); encrypted with the SecretEncryption key ring, see octo-common-services
    // docs/data-protection.md. Registered here, not in AddOctoAssetRepositoryServices, so test hosts that reuse that
    // composition do not write keys into their system database.
    builder.Services.AddOctoDataProtectionKeyRing("OctoAssetRepositoryServices");

    // Surface platform events (e.g. failed tenant creation, AB#1958) in the event log. Registers
    // IEventRepository and replaces the engine's default logging IAuditEventSink with the
    // event-repository-backed sink, so engine audit events are persisted as AssetRepositoryService
    // events instead of only being logged.
    builder.Services.AddOctoNotification();

    // Bind rollup orchestrator options so the StreamData:Rollup config section can override
    // the defaults (tick interval, startup delay, tenant id list). Composition roots with
    // dynamic tenant discovery can replace IRollupTenantSource after this call.
    builder.Services.Configure<Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.RollupOrchestratorOptions>(
        builder.Configuration.GetSection("StreamData:Rollup"));

    // Bind recompute orchestrator options (AB#4184) so the StreamData:Recompute config section can
    // override the defaults (tick interval, startup delay). The orchestrator reuses the same
    // IRollupTenantSource registered below, so it ticks the full tenant population too.
    builder.Services.Configure<Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.RecomputeOrchestratorOptions>(
        builder.Configuration.GetSection("StreamData:Recompute"));

    // Bind the computed-column backfill service options (AB#8002): StreamData:ComputedColumnBackfill
    // overrides the drain interval and startup delay; StreamData:ComputedColumnBackfillSlice the width
    // of the time slices a backfill walks the archive in (default one day).
    // A zero tick would make the service drain in a tight loop; refuse it at startup.
    builder.Services.AddOptions<Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.ComputedColumnBackfillOptions>()
        .Bind(builder.Configuration.GetSection("StreamData:ComputedColumnBackfill"))
        .Validate(o => o.TickInterval > TimeSpan.Zero && o.StartupDelay >= TimeSpan.Zero,
            "StreamData:ComputedColumnBackfill: TickInterval must be positive and StartupDelay must not be negative.")
        .ValidateOnStart();
    builder.Services.Configure<Meshmakers.Octo.Runtime.Engine.CrateDb.Configuration.StreamDataConfiguration>(options =>
    {
        if (TimeSpan.TryParse(builder.Configuration["StreamData:ComputedColumnBackfillSlice"],
                System.Globalization.CultureInfo.InvariantCulture, out var slice) && slice > TimeSpan.Zero)
        {
            options.ComputedColumnBackfillSlice = slice;
        }
    });

    // Bind archive coverage options (AB#5157) so the StreamData:Coverage config section can override
    // the measured-coverage cache TTL (CacheTtlSeconds, default 60) used by the resolver's coverage
    // filter, the coverageFor GraphQL query and the REST coverage endpoint.
    builder.Services.Configure<Meshmakers.Octo.Runtime.Engine.CrateDb.Configuration.ArchiveCoverageOptions>(
        builder.Configuration.GetSection("StreamData:Coverage"));

    // Asset-repo is a multi-tenant pod: the default ConfigBasedRollupTenantSource only sees
    // tenants explicitly listed in StreamData:Rollup.TenantIds, which would force operators to
    // hand-maintain that list every time a tenant is provisioned. Replace it with the dynamic
    // SystemContextRollupTenantSource that enumerates every registered tenant on each tick;
    // the per-tenant orchestrator (GetRollupOrchestrator) already skips tenants without
    // StreamData enabled, so this source intentionally returns the full population.
    builder.Services.AddSingleton<
        Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.IRollupTenantSource,
        Meshmakers.Octo.Runtime.Engine.MongoDb.StreamData.SystemContextRollupTenantSource>();

    // Register the StreamData CK model descriptor so EnableStreamDataAsync auto-imports
    // System.StreamData (including CkRollupArchive) into the tenant. Without this, rollups
    // resolve to "RtCkTypeId 'System.StreamData/CkRollupArchive' not found in CkCache".
    builder.Services.AddSingleton<Meshmakers.Octo.Runtime.Contracts.MongoDb.Services.IStreamDataCkModelDescriptor>(
        _ => new Meshmakers.Octo.Runtime.Contracts.MongoDb.Services.StreamDataCkModelDescriptor(
            Meshmakers.Octo.ConstructionKit.Models.StreamData.Generated.System.StreamData.v1.SystemStreamDataCkIds.CkModelId));

    // AB#8598 (F4.3): the archive lifecycle as CK methods of System.StreamData (Archive.Activate-1 ... RollupArchive.CreateArchive-1),
    // handled in-process by this service. Switch: Methods:StreamData:Enabled (default true).
    Meshmakers.Octo.Backend.AssetRepositoryServices.StreamData.Methods.ArchiveMethodHost.AddArchiveCkMethodHandlers(
        builder.Services, builder.Configuration);

    var app = builder.Build();
    app.MapObservability();

    if (app.Environment.IsDevelopment())
    {
        app.UseDeveloperExceptionPage();
    }
    else
        // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    {
        app.UseHsts();
    }

    app.UseCors();

    app.UseOctoAssetRepositoryServices();

    app.UseStaticFiles();

    app.Run();
}
catch (Exception ex)
{
    //NLog: catch setup errors
    logger.Error(ex, "Stopped program because of exception");
    throw;
}
finally
{
    // Ensure to flush and stop internal timers/threads before application-exit (Avoid segmentation fault on Linux)
    LogManager.Shutdown();
}

// Make the implicit Program class available to integration tests
namespace Meshmakers.Octo.Backend.AssetRepositoryServices
{
    /// <summary>
    /// Main entry point for the Asset Repository Services application.
    /// This partial class makes the implicitly generated Program class accessible to integration tests.
    /// </summary>
    public partial class Program { }
}