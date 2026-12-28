namespace NetPack.Commands;

using CommandLine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NetPack.Server;

[Verb("preview", HelpText = "Serves the production build locally.")]
public class PreviewCommand : ICommand
{
    private readonly FileExtensionContentTypeProvider provider = new();

    [Value(0, Default = "dist", HelpText = "The directory containing the production build.")]
    public string Directory { get; set; } = "dist";

    [Option("proxy", HelpText = "Forward requests to another server, e.g. --proxy /api=http://localhost:5000.")]
    public IEnumerable<string> Proxy { get; set; } = [];

    [Option("port", Default = 4173, HelpText = "The port to preview on.")]
    public int Port { get; set; } = 4173;

    [Option("host", Default = "localhost", HelpText = "The host to bind to. Use 0.0.0.0 to make the server available in the network.")]
    public string Host { get; set; } = "localhost";

    [Option("certfile", HelpText = "The certificate (PEM) to serve via HTTPS, e.g. created by mkcert.")]
    public string? CertFile { get; set; }

    [Option("keyfile", HelpText = "The private key (PEM) of the certificate, if it is not part of that file.")]
    public string? KeyFile { get; set; }

    public async Task Run()
    {
        var dir = Path.Combine(Environment.CurrentDirectory, Directory);

        if (!System.IO.Directory.Exists(dir))
        {
            throw new InvalidOperationException($"Directory '{Directory}' does not exist. Run 'netpack bundle' first.");
        }

        var address = new ServerAddress(Host, Port, CertFile, KeyFile);
        var builder = WebApplication.CreateSlimBuilder();

        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddSimpleConsole();
        address.Apply(builder.WebHost);

        var app = builder.Build();

        new DevProxy(BundleCommand.ParseKeyValues(Proxy, "proxy")).Install(app);

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(dir),
            ContentTypeProvider = provider,
        });

        // SPA fallback: serve index.html for non-file routes
        app.MapFallbackToFile("index.html", new StaticFileOptions
        {
            FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(dir),
            ContentTypeProvider = provider,
        });

        await app.StartAsync();

        Console.WriteLine();
        Console.WriteLine("[netpack] Preview server running:");
        ServerAddress.Print(app);
        Console.WriteLine();
        Console.WriteLine("[netpack] Press Ctrl+C to stop.");

        await app.WaitForShutdownAsync();
    }
}
