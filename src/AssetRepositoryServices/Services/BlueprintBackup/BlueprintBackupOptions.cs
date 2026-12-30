using Meshmakers.Octo.Runtime.Contracts.Blueprints;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;

/// <summary>
///     Whether this installation saves the values a blueprint operation overwrites. Same configuration section as the
///     limits of the engine (<see cref="BlueprintSnapshotOptions" />, e.g. <c>KeepPerBlueprint</c>).
/// </summary>
public sealed class BlueprintBackupOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = BlueprintSnapshotOptions.SectionName;

    /// <summary>
    ///     Off by default (<c>OCTO_BLUEPRINTSNAPSHOTS__ENABLED</c>). Switch it on only when every service of the
    ///     installation that reads runtime entities runs an engine that withholds the content of a backup.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    ///     The snapshot mode of one operation. The host decides whether backups exist at all; the caller may only accept
    ///     an operation without one (<c>AllowWithout</c>).
    /// </summary>
    /// <param name="requested">The <c>Snapshot</c> option of the request; blank means the default of the host.</param>
    /// <param name="mode">The mode for the engine.</param>
    /// <param name="error">Why the option is refused.</param>
    public bool TryGetMode(string? requested, out BlueprintSnapshotMode mode, out string? error)
    {
        mode = Enabled ? BlueprintSnapshotMode.Required : BlueprintSnapshotMode.Off;
        error = null;
        var option = requested?.Trim();
        if (string.IsNullOrEmpty(option))
        {
            return true;
        }

        if (string.Equals(option, nameof(BlueprintSnapshotMode.AllowWithout), StringComparison.OrdinalIgnoreCase))
        {
            mode = Enabled ? BlueprintSnapshotMode.AllowWithout : BlueprintSnapshotMode.Off;
            return true;
        }

        if (string.Equals(option, nameof(BlueprintSnapshotMode.Required), StringComparison.OrdinalIgnoreCase))
        {
            error = Enabled
                ? null
                : "Snapshot = Required is not possible: backups of blueprint updates are switched off on this installation.";
            return Enabled;
        }

        error = "Invalid Snapshot option. Allowed: Required, AllowWithout.";
        return false;
    }
}
