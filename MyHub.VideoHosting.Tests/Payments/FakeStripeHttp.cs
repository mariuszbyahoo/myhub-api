using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Stripe;

namespace MyHub.VideoHosting.Tests.Payments
{
    // Installs a fake Stripe backend WITHOUT touching production code: it sets the global
    // StripeConfiguration.StripeClient to a real StripeClient wired to a recording HttpMessageHandler.
    // The parameterless SDK service ctors (new SessionService(), new PriceService(), ...) that the
    // production code uses pick up this global client, so their HTTP goes to the handler instead of
    // Stripe. Because the services set StripeConfiguration.ApiKey to the SAME key we install with, that
    // assignment does not reset the client. Records every outgoing request so tests can assert request
    // SHAPES (path, method, form body) and returns canned JSON the real SDK deserializes.
    //
    // NOTE: StripeConfiguration.* are process-wide statics, so all tests that use this MUST live in a
    // single test class (xUnit serializes methods within one class); no other test touches StripeClient.
    internal sealed class FakeStripeHttp : IDisposable
    {
        public const string ApiKey = "sk_test_fake_seam_key";

        private readonly IStripeClient? _previousClient;
        private readonly string? _previousApiKey;
        public RecordingHandler Handler { get; }

        public FakeStripeHttp(Func<HttpMethod, string, string, (HttpStatusCode status, string json)> responder)
        {
            _previousApiKey = StripeConfiguration.ApiKey;
            _previousClient = StripeConfiguration.StripeClient;

            Handler = new RecordingHandler(responder);
            // ApiKey first (a change resets the client), THEN the client — and the production code sets
            // the SAME ApiKey, so it stays put.
            StripeConfiguration.ApiKey = ApiKey;
            StripeConfiguration.StripeClient = new StripeClient(ApiKey, null, new SystemNetHttpClient(new HttpClient(Handler)));
        }

        public IReadOnlyList<RecordedRequest> Requests => Handler.Requests;
        public RecordedRequest Last => Handler.Requests[^1];

        public void Dispose()
        {
            StripeConfiguration.StripeClient = _previousClient;
            StripeConfiguration.ApiKey = _previousApiKey;
        }

        internal sealed class RecordingHandler : HttpMessageHandler
        {
            private readonly Func<HttpMethod, string, string, (HttpStatusCode, string)> _responder;
            public readonly List<RecordedRequest> Requests = new();

            public RecordingHandler(Func<HttpMethod, string, string, (HttpStatusCode, string)> responder) => _responder = responder;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                var path = request.RequestUri!.AbsolutePath;
                Requests.Add(new RecordedRequest(request.Method, path, request.RequestUri.Query, body,
                    request.Headers.TryGetValues("Stripe-Account", out var acc) ? string.Join(",", acc) : null));

                var (status, json) = _responder(request.Method, path, body);
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }
        }

        internal sealed record RecordedRequest(HttpMethod Method, string Path, string Query, string Body, string? StripeAccount);
    }
}
