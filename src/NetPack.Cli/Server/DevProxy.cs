namespace NetPack.Server;

using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

/// <summary>
/// Forwards requests to other servers, by the beginning of their path. So a page can use
/// its backend without any CORS setup, just like in production. Everything is streamed,
/// which includes server-sent events and what comes after an upgrade, i.e. WebSockets.
/// </summary>
sealed class DevProxy : IDisposable
{
    // These are about the connection, and there are two of them.
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Upgrade", "TE", "Trailer", "Expect", "Host",
    };

    // The one that is most specific comes first.
    private readonly List<(string Prefix, Uri Target)> _rules;
    private readonly HttpMessageInvoker _client;

    public DevProxy(IReadOnlyDictionary<string, string> rules)
    {
        _rules = [.. rules.Select(m => ParseRule(m.Key, m.Value)).OrderByDescending(m => m.Prefix.Length)];
        _client = new HttpMessageInvoker(new SocketsHttpHandler
        {
            // The browser takes care of all of that.
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            SslOptions = new SslClientAuthenticationOptions
            {
                // On the own computer the certificate is usually self-signed.
                RemoteCertificateValidationCallback = static (sender, _, _, errors) => errors == SslPolicyErrors.None
                    || (sender is SslStream { TargetHostName: var host } && (host == "localhost" || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip)))),
            },
        });
    }

    private static (string Prefix, Uri Target) ParseRule(string prefix, string target)
    {
        if (!prefix.StartsWith('/'))
        {
            throw new InvalidOperationException($"Invalid --proxy '{prefix}={target}'. The path must start with a slash.");
        }

        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException($"Invalid --proxy '{prefix}={target}'. Expected an address such as http://localhost:5000.");
        }

        return (prefix.TrimEnd('/'), uri);
    }

    /// <summary>Forwards all matching requests, no matter which routes there are.</summary>
    public void Install(WebApplication app)
    {
        if (_rules.Count > 0)
        {
            app.Lifetime.ApplicationStopped.Register(Dispose);
            app.Use(next => context => FindTarget(context.Request.Path.Value ?? "") is { } target ? Forward(context, target) : next(context));
        }
    }

    /// <summary>Finds the server for a path, where <c>/api</c> also stands for
    /// <c>/api/users</c>, but not for <c>/apidocs</c>.</summary>
    internal Uri? FindTarget(string path)
    {
        // Used by netpack itself.
        if (path != "/netpack")
        {
            foreach (var (prefix, target) in _rules)
            {
                if (path.StartsWith(prefix, StringComparison.Ordinal) && (path.Length == prefix.Length || path[prefix.Length] == '/'))
                {
                    return target;
                }
            }
        }

        return null;
    }

    private async Task Forward(HttpContext context, Uri target)
    {
        try
        {
            using var request = CreateRequest(context, target);
            using var response = await _client.SendAsync(request, context.RequestAborted);
            CopyHeaders(response, context.Response);

            if (response.StatusCode == HttpStatusCode.SwitchingProtocols)
            {
                await Connect(context, response);
                return;
            }

            context.Response.StatusCode = (int)response.StatusCode;
            await context.Response.StartAsync(context.RequestAborted);
            await Copy(await response.Content.ReadAsStreamAsync(context.RequestAborted), context.Response.Body, context.RequestAborted);
        }
        catch (Exception) when (context.RequestAborted.IsCancellationRequested)
        {
            // Nobody waits for it anymore.
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            if (context.Response.HasStarted)
            {
                // Must not look like it was complete.
                context.Abort();
                return;
            }

            var message = $"Could not reach {target.GetLeftPart(UriPartial.Authority)} for {context.Request.Method} {context.Request.Path}: {ex.Message}";
            Console.Error.WriteLine($"[netpack] {message}");
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync(message);
        }
    }

    private static HttpRequestMessage CreateRequest(HttpContext context, Uri target)
    {
        var incoming = context.Request;
        // The path is not decoded, as `%2F` is not the same as a slash.
        var path = context.Features.Get<IHttpRequestFeature>()?.RawTarget is ['/', ..] raw ? raw : incoming.Path.ToUriComponent() + incoming.QueryString;
        var url = target.GetLeftPart(UriPartial.Authority) + target.AbsolutePath.TrimEnd('/') + path;
        var isTunnel = context.Features.Get<IHttpExtendedConnectFeature>() is { IsExtendedConnect: true };

        var request = new HttpRequestMessage(isTunnel ? HttpMethod.Get : HttpMethod.Parse(incoming.Method), new Uri(url, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }))
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        if (context.Features.Get<IHttpRequestBodyDetectionFeature>() is { CanHaveBody: true } && !isTunnel)
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                // It is up to the other server.
                limit.MaxRequestBodySize = null;
            }

            request.Content = new StreamContent(incoming.Body);
        }

        foreach (var (name, values) in incoming.Headers)
        {
            // Those of HTTP/2 that start with a colon are part of the request already.
            if (!HopByHop.Contains(name) && !name.StartsWith(':') && !request.Headers.TryAddWithoutValidation(name, (IEnumerable<string>)values!))
            {
                request.Content?.Headers.TryAddWithoutValidation(name, (IEnumerable<string>)values!);
            }
        }

        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", incoming.Host.Value);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", incoming.Scheme);
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", context.Connection.RemoteIpAddress?.ToString());

        if (isTunnel)
        {
            // This is what a WebSocket looks like in HTTP/2, which does not need a key.
            request.Headers.TryAddWithoutValidation("Sec-WebSocket-Key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
        }

        if (isTunnel || context.Features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true })
        {
            request.Headers.TryAddWithoutValidation("Connection", "Upgrade");
            request.Headers.TryAddWithoutValidation("Upgrade", isTunnel ? "websocket" : incoming.Headers.Upgrade.ToString());
        }

        return request;
    }

    private static void CopyHeaders(HttpResponseMessage response, HttpResponse outgoing)
    {
        foreach (var (name, values) in response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated))
        {
            if (!HopByHop.Contains(name))
            {
                outgoing.Headers[name] = values.ToArray();
            }
        }
    }

    /// <summary>Passes on the data in both directions until one side has enough.</summary>
    private static async Task Connect(HttpContext context, HttpResponseMessage response)
    {
        Stream client;

        if (context.Features.Get<IHttpExtendedConnectFeature>() is { IsExtendedConnect: true } connect)
        {
            context.Response.Headers.Remove("Sec-WebSocket-Accept");
            context.Response.StatusCode = StatusCodes.Status200OK;
            client = await connect.AcceptAsync();
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status101SwitchingProtocols;
            context.Response.Headers.Upgrade = response.Headers.Upgrade.ToString();
            context.Response.Headers.Connection = "Upgrade";
            client = await context.Features.GetRequiredFeature<IHttpUpgradeFeature>().UpgradeAsync();
        }

        await using (client)
        await using (var server = await response.Content.ReadAsStreamAsync())
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            var directions = new[] { Copy(client, server, stop.Token), Copy(server, client, stop.Token) };
            await Task.WhenAny(directions);
            stop.Cancel();
            // How a connection ends is of no interest, even if it was not that nice.
            await Task.WhenAll(directions).ContinueWith(static m => _ = m.Exception, TaskScheduler.Default);
        }
    }

    /// <summary>Copies everything as soon as it is there, as others wait for it.</summary>
    private static async Task Copy(Stream source, Stream target, CancellationToken cancellation)
    {
        var buffer = new byte[16 * 1024];
        int count;

        while ((count = await source.ReadAsync(buffer, cancellation)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, count), cancellation);
            await target.FlushAsync(cancellation);
        }
    }

    public void Dispose() => _client.Dispose();
}
