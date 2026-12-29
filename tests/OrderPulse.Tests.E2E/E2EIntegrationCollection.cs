using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.E2E;

[CollectionDefinition(OrderPulseIntegrationCollection.Name)]
public sealed class E2EIntegrationCollection : ICollectionFixture<OrderPulseEnvironmentFixture>
{
}
