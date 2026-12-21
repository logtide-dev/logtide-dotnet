using System.Globalization;
using System.Net;
using Anthropic.Exceptions;
using LogTide.SDK.AI;
using LogTide.SDK.AI.Hooks;
using LogTide.SDK.Core;

namespace LogTide.SDK.Anthropic;

/// <summary>
/// Records the messages requests of an <c>AnthropicClient</c>. <see cref="LogTideAnthropicExtensions.WithLogTide"/>
/// adds it; a client with handlers of its own takes it among them, in <c>Handlers</c>.
/// </summary>
/// <remarks>
/// It runs inside the client's retry loop, so each attempt is a span and only the one that succeeds
/// carries tokens. A request is read as it is sent, so a stream or a tool loop takes the conversation
/// and parent span of that moment unless the client came from <c>WithLogTide</c>.
/// </remarks>
public sealed class LogTideAnthropicHandler(ILogTideClient? logtide, AiOptions? options = null) : DelegatingHandler
{
    private readonly AiOptions _options = options ?? new AiOptions();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var exchange = await Begin(request).ConfigureAwait(false);
        if (exchange == null) return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        var caller = AiContext.CallerToken ?? cancellationToken;
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            exchange.Fail(e, caller.IsCancellationRequested);
            throw;
        }
        Observe(response, exchange);
        return response;
    }

    private async Task<Exchange?> Begin(HttpRequestMessage request)
    {
        try
        {
            if (logtide == null || request.Method != HttpMethod.Post || request.Content == null) return null;
            if (request.RequestUri?.AbsolutePath.TrimEnd('/').EndsWith("/v1/messages", StringComparison.Ordinal) != true)
                return null;

            // buffering keeps the content sendable
            await request.Content.LoadIntoBufferAsync().ConfigureAwait(false);
            var body = await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            var exchange = Exchange.Begin(logtide, _options, "anthropic", MessagesApi.Instance, body);
            if (exchange != null && request.Headers.TryGetValues("x-stainless-retry-count", out var values)
                && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var retry)
                && retry > 0)
                exchange.Call.RecordResendCount(retry);
            return exchange;
        }
        catch
        {
            return null;
        }
    }

    private static void Observe(HttpResponseMessage response, Exchange exchange)
    {
        try
        {
            if (!response.IsSuccessStatusCode)
                exchange.HttpError((int)response.StatusCode, ErrorType);
            else if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                exchange.StartStream();
            response.Content = new TapContent(response.Content, exchange);
        }
        catch
        {
            exchange.Complete();
        }
    }

    /// <summary>The name of the exception the client throws for this answer.</summary>
    private static string ErrorType(int status, byte[] body)
    {
        try
        {
            return AnthropicExceptionFactory
                .CreateApiException((HttpStatusCode)status, System.Text.Encoding.UTF8.GetString(body))
                .GetType().Name;
        }
        catch
        {
            return nameof(AnthropicApiException);
        }
    }

    /// <summary>The same body and headers, read through the exchange.</summary>
    private sealed class TapContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Exchange _exchange;

        public TapContent(HttpContent inner, Exchange exchange)
        {
            _inner = inner;
            _exchange = exchange;
            foreach (var header in inner.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            new TapStream(await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), _exchange);

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken)
        {
            var source = new TapStream(await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), _exchange);
            await source.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;
            return _inner.Headers.ContentLength != null;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            _inner.Dispose();
            _exchange.Complete();
        }
    }
}
