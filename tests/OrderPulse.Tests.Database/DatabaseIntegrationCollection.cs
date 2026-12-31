using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.Database;

[CollectionDefinition(OrderPulseEnvironmentFixture.CollectionName)]
public sealed class DatabaseIntegrationCollection : ICollectionFixture<OrderPulseEnvironmentFixture>
{
}
