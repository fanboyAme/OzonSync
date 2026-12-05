using System.Net;
using System.Text;

namespace OzonAnalytics.Tests.Infrastructure.Ozon
{
    public class StubHandler : HttpMessageHandler
    {
        public int CallCount => _callCount;
        private int _callCount;
        public List<HttpStatusCode> ResponseCodes { get; set; }
        public StubHandler(List<HttpStatusCode> responseCodes)
        {
            ResponseCodes = responseCodes;
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var counter = Interlocked.Increment(ref _callCount);

            if (ResponseCodes.Count == 0)
            {
                throw new InvalidOperationException("Список не должен быть пустым");
            }

            var status = ResponseCodes[Math.Min(counter - 1, ResponseCodes.Count - 1)];

            var responseBody = """{"cursor":"","has_next":false,"postings":[]}""";

            var responseMessage = new HttpResponseMessage(status);
            if (responseMessage.IsSuccessStatusCode)
            {
                responseMessage.Content = new StringContent(responseBody, Encoding.UTF8, "application/json");
            }

            return Task.FromResult(responseMessage);
        }
    }
}
