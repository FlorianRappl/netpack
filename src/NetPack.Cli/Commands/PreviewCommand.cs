namespace NetPack.Commands;

using CommandLine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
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

        var files = new PhysicalFileProvider(dir);

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            ContentTypeProvider = provider,
        });

        app.Run(context => ShowPage(context, files));

        await app.StartAsync();

        Console.WriteLine();
        Console.WriteLine("[netpack] Preview server running:");
        ServerAddress.Print(app);
        Console.WriteLine();
        Console.WriteLine("[netpack] Press Ctrl+C to stop.");

        await app.WaitForShutdownAsync();
    }

    /// <summary>
    /// Answers what is not the name of a file: a page of a site with several of them, or the
    /// one of an application, whose router takes care of the rest. If there is a page for
    /// everything that is missing, it is not such an application.
    /// </summary>
    private static async Task ShowPage(HttpContext context, IFileProvider files)
    {
        bool HasFile(string name) => files.GetFileInfo(name) is { Exists: true, IsDirectory: false };

        var path = context.Request.Path.Value ?? "/";
        var isReading = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
        var page = isReading ? SitePages.Find(HasFile, path) : null;

        if (page is null)
        {
            var isMissing = !isReading || HasFile(SitePages.NotFound) || Path.HasExtension(path);
            context.Response.StatusCode = isMissing ? StatusCodes.Status404NotFound : StatusCodes.Status200OK;
            page = isMissing ? SitePages.NotFound : "index.html";
        }

        if (isReading && HasFile(page))
        {
            context.Response.ContentType = "text/html";
            await context.Response.SendFileAsync(files.GetFileInfo(page));
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
    }
}
