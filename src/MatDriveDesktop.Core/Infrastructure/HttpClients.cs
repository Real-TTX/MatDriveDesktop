using System.Net;
using System.Net.Security;

namespace MatDriveDesktop.Core.Infrastructure;

/// <summary>
/// The HTTP clients of the widgets: one shared client per kind (checked certificates / self-signed allowed), a client of its own with cookies
/// for a session (UniFi). Tests answer every request themselves (<see cref="HandlerForTests"/>): no test touches the network.
/// </summary>
internal static class HttpClients
{
    private static readonly object Gate = new();
    private static HttpClient? _checked;
    private static HttpClient? _unchecked;

    /// <summary>Tests: the handler every client sends through instead of the network.</summary>
    internal static HttpMessageHandler? HandlerForTests { get; set; }

    /// <summary>How long one request of a widget may take.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>The shared client (no cookies).</summary>
    public static HttpClient Shared(bool allowInvalidCertificate)
    {
        if (HandlerForTests is { } handler)
        {
            return Configure(new HttpClient(handler, disposeHandler: false));
        }

        lock (Gate)
        {
            if (allowInvalidCertificate)
            {
                return _unchecked ??= Configure(new HttpClient(CreateHandler(true, null)));
            }

            return _checked ??= Configure(new HttpClient(CreateHandler(false, null)));
        }
    }

    /// <summary>A client of its own that keeps the cookies of a session (dispose it when the session ends).</summary>
    public static HttpClient WithCookies(bool allowInvalidCertificate, CookieContainer cookies)
    {
        if (HandlerForTests is { } handler)
        {
            return Configure(new HttpClient(new CookieHandler(cookies) { InnerHandler = handler }, disposeHandler: false));
        }

        return Configure(new HttpClient(CreateHandler(allowInvalidCertificate, cookies)));
    }

    private static HttpClient Configure(HttpClient client)
    {
        client.Timeout = Timeout;
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"MatDrive/{AppInfo.BuildNumber}");
        return client;
    }

    private static SocketsHttpHandler CreateHandler(bool allowInvalidCertificate, CookieContainer? cookies)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = cookies is not null,
            CookieContainer = cookies ?? new CookieContainer(),
            ConnectTimeout = TimeSpan.FromSeconds(8),
        };
        if (allowInvalidCertificate)
        {
            handler.SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true };
        }

        return handler;
    }

    /// <summary>Tests: the cookies of a session go through the test's handler too (the real handler keeps them itself).</summary>
    private sealed class CookieHandler(CookieContainer cookies) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { } uri && cookies.GetCookieHeader(uri) is { Length: > 0 } header)
            {
                request.Headers.TryAddWithoutValidation("Cookie", header);
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri is { } responseUri && response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var value in values)
                {
                    cookies.SetCookies(responseUri, value);
                }
            }

            return response;
        }
    }
}
