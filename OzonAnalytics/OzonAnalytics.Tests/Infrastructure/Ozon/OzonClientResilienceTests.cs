using Microsoft.Extensions.DependencyInjection;
using OzonAnalytics.Application.Exceptions;
using OzonAnalytics.Application.Interfaces.Ozon;
using OzonAnalytics.Application.Options;
using OzonAnalytics.Infrastructure;
using System.Net;

namespace OzonAnalytics.Tests.Infrastructure.Ozon
{
    public class OzonClientResilienceTests
    {
        private (IOzonClient Client, StubHandler Handler) CreateClient(List<HttpStatusCode> listStatusCodes)
        {
            var handler = new StubHandler(listStatusCodes);

            var services = new ServiceCollection();

            var retry = new RetryOptions()
            {
                MaxRetryAttempts = 3,
                DelaySec = 1,
                MaxDelaySec = 1,
                UseJitter = false,
                ShouldRetryAfterHeader = true
            };

            var options = new OzonResilienceOptions()
            {
                Retry = retry,
                AttemptTimeoutSec = 10,
                TotalRequestTimeoutSec = 60
            };
            var clientBuilder = services.AddOzonClient(options);

            clientBuilder.ConfigurePrimaryHttpMessageHandler(() => handler);

            var provider = services.BuildServiceProvider();

            var ozonClient = provider.GetRequiredService<IOzonClient>();

            return (ozonClient, handler);
        }

        [Theory]
        [InlineData(429)]
        [InlineData(500)]
        [InlineData(501)]
        [InlineData(502)]
        [InlineData(503)]
        [InlineData(504)]
        public async Task GetOrdersAsync_TransientError_RetriesAndThrows(int code)
        {
            var client = CreateClient(new List<HttpStatusCode>() { (HttpStatusCode)code });
            await Assert.ThrowsAsync<OzonApiException>(async () => await client.Client.GetOrdersAsync("ClientId", "ApiKey", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, null, 10, CancellationToken.None));
            Assert.Equal(4, client.Handler.CallCount);
        }
        [Theory]
        [InlineData(400)]
        [InlineData(401)]
        [InlineData(403)]
        [InlineData(404)]
        public async Task GetOrdersAsync_BadRequest_Forbidden_NotFound_DoesNotRetry(int code)
        {
            var client = CreateClient(new List<HttpStatusCode>() { (HttpStatusCode)code });
            await Assert.ThrowsAsync<OzonApiException>(async () => await client.Client.GetOrdersAsync("ClientId", "ApiKey", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, null, 10, CancellationToken.None));
            Assert.Equal(1, client.Handler.CallCount);
        }
        [Fact]
        public async Task GetOrdersAsync_ServiceUnavailable_ServiceUnavailable_OK()
        {
            var listStatusCodes = new List<HttpStatusCode>() { HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK };
            var client = CreateClient(listStatusCodes);

            var result = await client.Client.GetOrdersAsync("ClientId", "ApiKey", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, null, 10, CancellationToken.None);

            Assert.Equal(3, client.Handler.CallCount);
            Assert.NotNull(result);
            Assert.False(result.HasNext);
            Assert.Empty(result.Orders);
        }
    }
}
