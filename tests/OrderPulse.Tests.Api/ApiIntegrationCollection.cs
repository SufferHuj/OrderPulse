using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.Api;

[CollectionDefinition(OrderPulseEnvironmentFixture.CollectionName)]
public sealed class ApiIntegrationCollection : ICollectionFixture<OrderPulseEnvironmentFixture>
{
}
