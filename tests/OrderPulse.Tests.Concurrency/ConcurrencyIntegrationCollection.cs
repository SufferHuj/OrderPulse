using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.Concurrency;

[CollectionDefinition(OrderPulseEnvironmentFixture.CollectionName)]
public sealed class ConcurrencyIntegrationCollection : ICollectionFixture<OrderPulseEnvironmentFixture>
{
}
