namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using NetPack.Server;
using Xunit;

/// <summary>The option <c>--proxy</c>, with a real server on each side.</summary>
public class DevProxyTests
{
    private static readonly CancellationToken Timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1)).Token;

    private static async Task<WebApplication> Start(Action<WebApplication> setup, HttpProtocols protocols = HttpProtocols.Http1)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(m => m.Listen(IPAddress.Loopback, 0, n => n.Protocols = protocols));
        var app = builder.Build();
        setup(app);
        await app.StartAsync();
        return app;
    }

    private static string UrlOf(WebApplication app) => app.Urls.Single();

    private static Task<WebApplication> StartProxy(WebApplication backend, HttpProtocols protocols = HttpProtocols.Http1, string path = "") => Start(app =>
    {
        new DevProxy(new Dictionary<string, string> { ["/api"] = UrlOf(backend) + path }).Install(app);
        app.MapGet("/{*file}", (string? file) => "page " + file);
    }, protocols);

    private static HttpClient CreateClient(WebApplication app) => new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(UrlOf(app)) };

    [Theory]
    [InlineData("/api", "http://a/")]
    [InlineData("/api/users", "http://a/")]
    [InlineData("/api/v2", "http://b/")]
    [InlineData("/api/v2/users", "http://b/")]
    [InlineData("/api/v20", "http://a/")]
    [InlineData("/apidocs", null)]
    [InlineData("/", null)]
    [InlineData("/netpack", null)]
    [InlineData("/netpack/x", "http://c/")]
    public void Longest_path_wins(string path, string? expected)
    {
        using var proxy = new DevProxy(new Dictionary<string, string> { ["/api"] = "http://a", ["/api/v2/"] = "http://b", ["/netpack"] = "http://c" });
        Assert.Equal(expected, proxy.FindTarget(path)?.ToString());
    }

    [Theory]
    [InlineData("api", "http://a")]
    [InlineData("/api", "localhost:5000")]
    [InlineData("/api", "ws://a")]
    [InlineData("/api", "")]
    public void Invalid_rules_are_reported(string prefix, string target)
        => Assert.Contains("--proxy", Assert.Throws<InvalidOperationException>(() => new DevProxy(new Dictionary<string, string> { [prefix] = target })).Message);

    [Fact]
    public void Can_be_part_of_a_preset()
    {
        using var project = new TestProject(("p.json", """{ "proxy": { "/a": "http://a", "/b": "http://b" }, "port": 5, "variants": { "x": {}, "y": {} } }"""));
        Assert.Equal(["preview", "--proxy", "/a=http://a", "--proxy", "/b=http://b"], Assert.Single(PresetArgs.Apply(["preview", "--preset", project.PathOf("p.json")])));
    }

    [Fact]
    public async Task Forwards_everything_of_a_request()
    {
        await using var backend = await Start(app => app.Run(async context =>
        {
            var request = context.Request;
            var body = await new StreamReader(request.Body).ReadToEndAsync();
            context.Response.StatusCode = 418;
            context.Response.Headers["X-Many"] = new[] { "1", "2" };
            context.Response.Headers.SetCookie = new[] { "a=1", "b=2" };
            context.Response.Headers.ETag = "not \"valid";
            await context.Response.WriteAsync($"{request.Method} {context.Features.Get<IHttpRequestFeature>()!.RawTarget} {request.Headers["X-Own"]} {request.ContentType} {request.Host} {request.Headers["X-Forwarded-Host"]} {body}");
        }));
        await using var proxy = await StartProxy(backend, path: "/base/");
        using var client = CreateClient(proxy);

        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/a%2Fb/%C3%A4?q=a%20b&r=%2F") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Own", "own");
        using var response = await client.SendAsync(request, Timeout);

        Assert.Equal(418, (int)response.StatusCode);
        Assert.Equal(["1", "2"], response.Headers.GetValues("X-Many"));
        Assert.Equal(["a=1", "b=2"], response.Headers.GetValues("Set-Cookie"));
        Assert.Equal("not \"valid", response.Headers.NonValidated["ETag"].ToString());
        Assert.Equal($"PATCH /base/api/a%2Fb/%C3%A4?q=a%20b&r=%2F own application/json; charset=utf-8 {new Uri(UrlOf(backend)).Authority} {new Uri(UrlOf(proxy)).Authority} {{}}", await response.Content.ReadAsStringAsync());

        Assert.Equal("page other", await client.GetStringAsync("/other"));
    }

    [Fact]
    public async Task Redirects_and_empty_responses_are_left_to_the_browser()
    {
        await using var backend = await Start(app =>
        {
            app.MapGet("/api/redirect", () => Results.Redirect("/api/target"));
            app.MapDelete("/api/item", () => Results.NoContent());
            app.MapMethods("/api/item", ["HEAD"], (HttpContext context) => { context.Response.ContentLength = 1234; });
        });
        await using var proxy = await StartProxy(backend);
        using var client = CreateClient(proxy);

        using var redirect = await client.GetAsync("/api/redirect");
        Assert.Equal("/api/target", redirect.Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/item")).StatusCode);
        Assert.Equal(1234, (await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/api/item"))).Content.Headers.ContentLength);
    }

    [Fact]
    public async Task Large_bodies_are_streamed()
    {
        // More than what the server accepts by default.
        const long size = 40_000_000;
        await using var backend = await Start(app => app.MapPost("/api", async (HttpContext context) =>
        {
            context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;
            var (buffer, total) = (new byte[65536], 0L);
            for (int count; (count = await context.Request.Body.ReadAsync(buffer)) > 0;) total += count;
            return total;
        }));
        await using var proxy = await StartProxy(backend);
        using var client = CreateClient(proxy);
        using var response = await client.PostAsync("/api", new ByteArrayContent(new byte[size]), Timeout);
        Assert.Equal(size.ToString(), await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Events_arrive_when_they_happen()
    {
        var next = new SemaphoreSlim(0);
        var isGone = new TaskCompletionSource();
        await using var backend = await Start(app => app.MapGet("/api/events", async (HttpContext context) =>
        {
            context.Response.ContentType = "text/event-stream";
            context.RequestAborted.Register(() => isGone.TrySetResult());

            for (var i = 0; ; i++)
            {
                await next.WaitAsync(context.RequestAborted);
                await context.Response.WriteAsync($"data: {i}\n\n");
                await context.Response.Body.FlushAsync();
            }
        }));
        await using var proxy = await StartProxy(backend);
        using var client = CreateClient(proxy);
        next.Release();

        using (var reader = new StreamReader(await client.GetStreamAsync("/api/events", Timeout)))
        {
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal($"data: {i}", await reader.ReadLineAsync(Timeout));
                Assert.Equal("", await reader.ReadLineAsync(Timeout));
                next.Release();
            }
        }

        // The other server learns that nobody listens anymore.
        await isGone.Task.WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebSockets_are_connected(bool isHttp2)
    {
        await using var backend = await Start(app =>
        {
            app.UseWebSockets();
            app.Map("/api/ws", async (HttpContext context) =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync("chat");
                var buffer = new byte[100_000];

                while (await socket.ReceiveAsync(buffer, Timeout) is { MessageType: not WebSocketMessageType.Close } message)
                {
                    await socket.SendAsync(buffer.AsMemory(0, message.Count), message.MessageType, message.EndOfMessage, Timeout);
                }

                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", Timeout);
            });
        });
        await using var proxy = await StartProxy(backend, isHttp2 ? HttpProtocols.Http2 : HttpProtocols.Http1);

        using var client = new ClientWebSocket();
        client.Options.AddSubProtocol("chat");

        if (isHttp2)
        {
            client.Options.HttpVersion = HttpVersion.Version20;
            client.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }

        await client.ConnectAsync(new Uri(UrlOf(proxy).Replace("http:", "ws:") + "/api/ws"), new HttpMessageInvoker(new SocketsHttpHandler()), Timeout);
        Assert.Equal("chat", client.SubProtocol);
        var received = new byte[100_000];

        foreach (var text in new[] { "hello", "world" })
        {
            await client.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, Timeout);
            var message = await client.ReceiveAsync(received, Timeout);
            Assert.Equal(text, Encoding.UTF8.GetString(received, 0, message.Count));
        }

        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Timeout);
        Assert.Equal("bye", client.CloseStatusDescription);
    }

    [Fact]
    public async Task Missing_server_is_reported()
    {
        var backend = await Start(app => { });
        await using var proxy = await StartProxy(backend);
        var url = UrlOf(backend);
        await backend.DisposeAsync();

        using var client = CreateClient(proxy);
        using var response = await client.GetAsync("/api/users", Timeout);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains($"Could not reach {url} for GET /api/users", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Response_that_breaks_off_is_not_complete()
    {
        await using var backend = await Start(app => app.MapGet("/api", async (HttpContext context) =>
        {
            await context.Response.WriteAsync("half");
            await context.Response.Body.FlushAsync();
            context.Abort();
        }));
        await using var proxy = await StartProxy(backend);
        using var client = CreateClient(proxy);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetStringAsync("/api", Timeout));
    }
}
