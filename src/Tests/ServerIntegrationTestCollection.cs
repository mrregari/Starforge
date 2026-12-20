using Xunit;

namespace Starforge.Tests;

/// <summary>
/// Server integration tests open in-process TCP servers and execute authoritative simulation.
/// Run them serially so CPU-heavy collision tests cannot consume the network tests' short
/// socket deadlines when xUnit schedules test collections in parallel.
/// </summary>
[CollectionDefinition("ServerIntegration", DisableParallelization = true)]
public sealed class ServerIntegrationTestCollection
{
}
