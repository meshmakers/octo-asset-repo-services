using System.Diagnostics.Metrics;
using System.Security.Claims;
using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Observability;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AssetRepositoryServices.UnitTests.Services.Files;

/// <summary>
///     The Files API names a refused caller by the OAuth client id of its token, never by the user's <c>sub</c>:
///     neither in the warning line nor in the <c>account</c> label of <c>octo.files.access_denied</c>.
/// </summary>
public class FilesNoSubjectLogTests
{
    private const string Subject = "8d3f0c1e-sub-of-a-user";
    private const string ClientId = "studio-client";

    [Theory]
    [InlineData(FilesTenantGuardMode.Enforce)]
    [InlineData(FilesTenantGuardMode.LogOnly)]
    public void TenantMismatch_LogLine_NamesTheClient_NeverTheSubject(FilesTenantGuardMode mode)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", Subject), new Claim(ClaimTypes.NameIdentifier, Subject),
            new Claim("client_id", ClientId), new Claim("tenant_id", "tenant-a")
        ], "Bearer"));
        var logger = new CapturingLogger();

        var mismatch = FilesTenantGuard.FindMismatch(user, "tenant-b");
        mismatch.Should().NotBeNull();
        FilesTenantGuard.ShouldRefuse(logger, mismatch!, "tenant-b", mode, "rest");

        logger.Messages.Should().ContainSingle().Which.Should().Contain(ClientId).And.NotContain(Subject);
    }

    [Fact]
    public void TenantMismatch_WithoutClientId_NamesNone_NeverTheSubject()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", Subject), new Claim("tenant_id", "tenant-a")], "Bearer"));
        var logger = new CapturingLogger();

        var mismatch = FilesTenantGuard.FindMismatch(user, "tenant-b");
        FilesTenantGuard.ShouldRefuse(logger, mismatch!, "tenant-b", FilesTenantGuardMode.Enforce, "rest");

        logger.Messages.Should().ContainSingle().Which.Should().Contain(RtLoggableCaller.None).And.NotContain(Subject);
    }

    [Fact]
    public void RecordDenied_LogAndMetricLabel_NameTheClient_NeverTheSubject()
    {
        var tenantId = "files-nosub-" + Guid.NewGuid().ToString("N")[..8];
        var logger = new CapturingLogger<FileSystemAccess>();
        var access = new FileSystemAccess(A.Fake<IDataPermissionResolver>(), A.Fake<ICkCacheService>(), logger);
        var labels = new List<KeyValuePair<string, object?>>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == FilesAccessMetrics.AccessDeniedMetricName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var array = tags.ToArray();
            if (array.Any(t => t.Key == "tenant_id" && (string?)t.Value == tenantId))
            {
                lock (labels)
                {
                    labels.AddRange(array);
                }
            }
        });
        listener.Start();

        access.RecordDenied(tenantId, new RtSecurityContext { SubjectId = Subject, ClientId = ClientId },
            RtDataAction.Read);

        logger.Messages.Should().ContainSingle().Which.Should().Contain(ClientId).And.NotContain(Subject);
        labels.Should().Contain(new KeyValuePair<string, object?>("account", ClientId));
        labels.Select(l => l.Value as string).Should().NotContain(Subject);
    }

    private class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class CapturingLogger<T> : CapturingLogger, ILogger<T>;
}
