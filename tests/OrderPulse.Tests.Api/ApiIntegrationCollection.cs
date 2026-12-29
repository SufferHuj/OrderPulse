using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.Api;

[CollectionDefinition(OrderPulseIntegrationCollection.Name)]
public sealed class ApiIntegrationCollection : ICollectionFixture<OrderPulseEnvironmentFixture>
{
}
