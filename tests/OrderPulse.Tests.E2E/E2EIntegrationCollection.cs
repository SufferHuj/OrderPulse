using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.E2E;

[CollectionDefinition(OrderPulseEnvironmentFixture.CollectionName)]
public sealed class E2EIntegrationCollection : ICollectionFixture<OrderPulseEnvironmentFixture>
{
}
