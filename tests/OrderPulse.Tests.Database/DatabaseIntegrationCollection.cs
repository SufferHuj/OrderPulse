using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.Database;

[CollectionDefinition(OrderPulseIntegrationCollection.Name)]
public sealed class DatabaseIntegrationCollection : ICollectionFixture<OrderPulseEnvironmentFixture>
{
}
