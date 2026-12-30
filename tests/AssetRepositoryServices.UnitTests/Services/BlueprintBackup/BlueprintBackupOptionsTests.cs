using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Xunit;

namespace AssetRepositoryServices.UnitTests.Services.BlueprintBackup;

/// <summary>
///     Only the host switches backups on; a caller can at most accept an operation without one.
/// </summary>
public class BlueprintBackupOptionsTests
{
    [Fact]
    public void ByDefault_BackupsAreOff() => new BlueprintBackupOptions().Enabled.Should().BeFalse();

    [Theory]
    [InlineData(false, null, BlueprintSnapshotMode.Off)]
    [InlineData(false, " ", BlueprintSnapshotMode.Off)]
    [InlineData(false, "AllowWithout", BlueprintSnapshotMode.Off)]
    [InlineData(true, null, BlueprintSnapshotMode.Required)]
    [InlineData(true, "required", BlueprintSnapshotMode.Required)]
    [InlineData(true, " allowwithout ", BlueprintSnapshotMode.AllowWithout)]
    public void Mode_FollowsTheHostAndTheOption(bool enabled, string? requested, BlueprintSnapshotMode expected)
    {
        new BlueprintBackupOptions { Enabled = enabled }.TryGetMode(requested, out var mode, out var error).Should().BeTrue();

        mode.Should().Be(expected);
        error.Should().BeNull();
    }

    [Theory]
    [InlineData(false, "Required", "switched off")]
    [InlineData(true, "Off", "Allowed: Required, AllowWithout")]
    [InlineData(false, "Off", "Allowed: Required, AllowWithout")]
    [InlineData(true, "2", "Allowed: Required, AllowWithout")]
    public void AnOptionTheCallerMayNotChoose_IsRefused(bool enabled, string requested, string expected)
    {
        new BlueprintBackupOptions { Enabled = enabled }.TryGetMode(requested, out _, out var error).Should().BeFalse();

        error.Should().Contain(expected);
    }
}
