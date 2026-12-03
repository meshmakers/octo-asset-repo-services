using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;

/// <summary>
///     AB#10464: the communication write guard against the real System.Communication model
///     (<see cref="CommunicationWriteGuardFixture" />). The tests switch the mode of the shared configuration, so they run
///     one after the other in this collection.
/// </summary>
[CollectionDefinition(Name)]
public class CommunicationWriteGuardCollection : ICollectionFixture<CommunicationWriteGuardFixture>
{
    public const string Name = "CommunicationWriteGuard";
}
