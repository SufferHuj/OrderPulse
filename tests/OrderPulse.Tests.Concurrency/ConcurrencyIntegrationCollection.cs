using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.Concurrency;

[CollectionDefinition(OrderPulseIntegrationCollection.Name)]
public sealed class ConcurrencyIntegrationCollection : ICollectionFixture<OrderPulseEnvironmentFixture>
{
}
