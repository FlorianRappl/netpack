namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using NetPack.Graph;
using NetPack.Graph.Writers;
using NetPack.Server;
using Xunit;

/// <summary>The options <c>--host</c>, <c>--certfile</c> and <c>--keyfile</c>.</summary>
public class ServerAddressTests
{
    private static (string Cert, string Key) CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        return (certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }

    private static string[] GetLinks(string url) => [.. ServerAddress.GetLinks(url, ["10.0.0.5", "192.168.1.2"]).Select(m => $"{m.Label} {m.Link}")];

    [Theory]
    [InlineData("localhost", "http://localhost:80")]
    [InlineData("0.0.0.0", "http://0.0.0.0:80")]
    [InlineData("::1", "http://[::1]:80")]
    public void Host_is_part_of_the_address(string host, string expected) => Assert.Equal(expected, new ServerAddress(host, 80).Url);

    [Theory]
    [InlineData("http://localhost:1", "Local http://localhost:1")]
    [InlineData("https://127.0.0.1:1", "Local https://127.0.0.1:1")]
    [InlineData("http://192.168.1.2:1", "Network http://192.168.1.2:1")]
    public void Prints_the_address_itself(string url, string expected) => Assert.Equal([expected], GetLinks(url));

    [Theory]
    [InlineData("https://0.0.0.0:1")]
    [InlineData("https://[::]:1")]
    public void Prints_what_leads_to_all_interfaces(string url)
        => Assert.Equal(["Local https://localhost:1", "Network https://10.0.0.5:1", "Network https://192.168.1.2:1"], GetLinks(url));

    [Fact]
    public void Options_can_be_part_of_a_preset()
    {
        using var project = new TestProject(("p.json", """{ "host": "0.0.0.0", "certfile": "c.pem", "keyfile": "k.pem", "port": 5 }"""));
        Assert.Equal(["serve", "a.js", "--port", "5", "--host", "0.0.0.0", "--certfile", "c.pem", "--keyfile", "k.pem"],
            Assert.Single(PresetArgs.Apply(["serve", "a.js", "--preset", project.PathOf("p.json")])));
        Assert.Equal(["bundle", "a.js"], Assert.Single(PresetArgs.Apply(["bundle", "a.js", "--preset", project.PathOf("p.json")])));
    }

    [Fact]
    public void Tells_what_is_wrong_with_the_certificate()
    {
        var (cert, key) = CreateCertificate();
        using var project = new TestProject(("cert.pem", cert), ("key.pem", key), ("other.pem", CreateCertificate().Key), ("bad.pem", "nope"));

        string GetError(string? certFile, string? keyFile) => Assert.Throws<InvalidOperationException>(
            () => new ServerAddress("localhost", 0, certFile is null ? null : project.PathOf(certFile), keyFile is null ? null : project.PathOf(keyFile))).Message;

        Assert.Contains("--certfile", GetError(null, "key.pem"));
        Assert.Contains("does not exist", GetError("missing.pem", "key.pem"));
        Assert.Contains("does not exist", GetError("cert.pem", "missing.pem"));
        Assert.Contains("--keyfile", GetError("cert.pem", null));
        Assert.Contains("cannot be used", GetError("bad.pem", "key.pem"));
        Assert.Contains("cannot be used", GetError("cert.pem", "other.pem"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Pages_and_updates_are_served(bool isSecure, bool isCombined)
    {
        var (cert, key) = CreateCertificate();
        using var project = new TestProject(("main.js", "console.log(1);"), ("cert.pem", isCombined ? cert + "\n" + key : cert), ("key.pem", key));

        async Task<MemoryResultWriter> Build()
        {
            using var graph = await Traverse.From(project.PathOf("main.js"), [], [], quiet: true);
            var writer = new MemoryResultWriter(graph.Context);
            await writer.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = false });
            return writer;
        }

        using var watcher = new FileWatcher<MemoryResultWriter>(await Build(), 50, project.Source);
        watcher.Install(Build);

        var address = new ServerAddress("0.0.0.0", 0, isSecure ? project.PathOf("cert.pem") : null, isSecure && !isCombined ? project.PathOf("key.pem") : null);
        await using var app = LiveServer.Create(address, watcher);
        app.MapGet("/", () => "page");
        await app.StartAsync();

        var port = new Uri(app.Urls.Single()).Port;
        using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, given, _, _) => given!.ExportCertificatePem() == cert })
        {
            BaseAddress = new Uri($"{(isSecure ? "https" : "http")}://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        Assert.Equal("page", await client.GetStringAsync("/"));

        // The first event is not sent before the request is known to the server.
        var response = client.GetAsync("/netpack", HttpCompletionOption.ResponseHeadersRead);
        await Task.Delay(200);
        project.Edit("main.js", "console.log(2);");
        using var reader = new StreamReader(await (await response).Content.ReadAsStreamAsync());
        Assert.Equal("event: change", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
