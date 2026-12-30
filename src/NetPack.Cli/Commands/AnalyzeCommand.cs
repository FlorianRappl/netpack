namespace NetPack.Commands;

using System.Linq;
using System.Reflection;
using CommandLine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using NetPack.Graph;
using NetPack.Plugins;
using NetPack.Graph.Writers;
using NetPack.Json;
using NetPack.Server;

[Verb("analyze", HelpText = "Analyzes the generated bundles.")]
public class AnalyzeCommand : ICommand
{
    private readonly FileExtensionContentTypeProvider provider = new();
    
    [Value(0, HelpText = "The entry point files where the bundler should start.", Required = true)]
    public IEnumerable<string> FilePaths { get; set; } = [];

    [Option("outfile", HelpText = "The optional file where the inspection data should be stored as a JSON.")]
    public string? OutFile { get; set; }

    [Option("port", Default = 8080, HelpText = "The port where the server should be running in case of --interactive.")]
    public int Port { get; set; } = 8080;

    [Option("interactive", Default = false, HelpText = "Indicates if a server should be started to inspect the analyzer data.")]
    public bool IsInteractive { get; set; } = false;

    [Option("external", HelpText = "Indicates if an import should be treated as an external.")]
    public IEnumerable<string> Externals { get; set; } = [];

    [Option("shared", HelpText = "Indicates if a dependency should be shared.")]
    public IEnumerable<string> Shared { get; set; } = [];

    [Option("banner", Default = "", HelpText = "Text placed on top of the entry JS bundle, followed by a newline, e.g. --banner \"// (c) 2026 Acme\". Empty by default.")]
    public string Banner { get; set; } = "";

    [Option("target", HelpText = "What the output has to run in, e.g. es2020 or chrome100,safari15. Newer syntax is replaced; missing functions are not added. Default: esnext, i.e. no change.")]
    public IEnumerable<string> Target { get; set; } = [];

    [Option("hydratable", Default = false, HelpText = "Compile Solid components in a way that the page can take over what was rendered on the server. Required for both builds.")]
    public bool Hydratable { get; set; } = false;

    [Option("frameworks", HelpText = "Change what belongs to a framework (angular, astro, solid, svelte, vue): --frameworks angular=false turns it off, --frameworks solid=src/solid/ limits it to some files (only solid).")]
    public IEnumerable<string> Frameworks { get; set; } = [];

    [Option("drop", HelpText = "Leave something out of the output: console (all calls of console.*, including their arguments) and debugger (all such statements).")]
    public IEnumerable<string> Drop { get; set; } = [];

    [Option("licenses", Default = "skip", HelpText = "Third-party license handling: skip (default), preamble, json, or spdx.")]
    public string Licenses { get; set; } = "skip";

    [Option("css", Default = "auto", HelpText = "How imported CSS is referenced: auto (default), link, style, none, or export.")]
    public string Css { get; set; } = "auto";

    [Option("inline-limit", Default = 0, HelpText = "Maximum size in bytes to inline assets as data URIs instead of emitting files (0 = disabled).")]
    public int InlineLimit { get; set; } = 0;

    [Option("audit", Default = true, HelpText = "Audit graph dependencies against known vulnerabilities (npm advisories) and include the findings in the output. Use --no-audit to disable.")]
    public bool Audit { get; set; } = true;

    [Option("no-audit", HelpText = "Do not look up known vulnerabilities.")]
    public bool NoAudit { get; set; } = false;

    private async Task<Metadata> Compile(RunHooks hooks)
    {
        var files = BundleCommand.GetEntries(FilePaths);
        var options = new OutputOptions
        {
            IsOptimizing = true,
            IsReloading = false,
            Banner = Banner,
            Licenses = BundleCommand.ParseLicenses(Licenses),
            InlineLimit = InlineLimit,
        };

        using var graph = await Traverse.From(files[0], Externals, Shared, hookModules: PresetArgs.Hooks, cssMode: BundleCommand.ParseCssMode(Css), isWatching: IsInteractive, target: BundleCommand.ParseTarget(Target), drop: BundleCommand.ParseDrop(Drop), isOptimizing: true, otherEntries: files.Skip(1), hydratable: Hydratable, frameworks: BundleCommand.ParseFrameworks(Frameworks));

        if (graph.Context.HasErrors)
        {
            await hooks.Fail(new BuildFailedException(graph.Context.Messages));
        }

        var compilation = new MemoryResultWriter(graph.Context);
        await compilation.WriteOut(options);

        var audit = Audit && !NoAudit ? await RunAudit(graph.Context) : null;
        ReportSavings(graph.Context, InlineLimit);
        var results = new Metadata(graph, compilation, audit, InlineLimit);

        if (!string.IsNullOrEmpty(OutFile))
        {
            var path = Path.Combine(Environment.CurrentDirectory, OutFile);
            var text = results.Stringify();
            await File.WriteAllTextAsync(path, text);
        }

        return results;
    }

    private static async Task<AuditReport> RunAudit(BundlerContext context)
    {
        Console.WriteLine("[netpack] Auditing dependencies ...");
        var report = await DependencyAudit.RunAsync(context);

        if (report.Error is { Length: > 0 } error)
        {
            Log.Warning($"[netpack] Audit could not complete: {error}");
        }
        else if (report.Vulnerabilities is { Count: > 0 } vulnerabilities)
        {
            var bySeverity = report.Summary is { Count: > 0 }
                ? string.Join(", ", report.Summary.OrderBy(kv => kv.Key).Select(kv => $"{kv.Value} {kv.Key}"))
                : vulnerabilities.Count.ToString();
            Console.WriteLine("[netpack] Audit: {0} advisory(ies) across {1} package(s) — {2}.",
                vulnerabilities.Count, report.Checked, bySeverity);
        }
        else
        {
            Console.WriteLine("[netpack] Audit: no known vulnerabilities in {0} package(s).", report.Checked);
        }

        return report;
    }

    private static void ReportSavings(BundlerContext context, int inlineLimit)
    {
        var report = NetPack.Graph.Savings.SavingsAnalyzer.Analyze(context, inlineLimit);
        var recommendations = report.Recommendations;

        if (recommendations is not { Count: > 0 })
        {
            Console.WriteLine("[netpack] Bundle shape: no optimization opportunities found.");
            return;
        }

        Console.WriteLine("[netpack] Bundle shape: {0} recommendation(s){1}:",
            recommendations.Count,
            report.PotentialBytes > 0 ? $", ~{report.PotentialBytes} B of duplication" : "");

        foreach (var recommendation in recommendations.Take(5))
        {
            Console.WriteLine("  - [{0}] {1}", recommendation.Severity, recommendation.Message);
        }

        if (recommendations.Count > 5)
        {
            Console.WriteLine("  … and {0} more (see the analyzer's Savings tab or the metafile).",
                recommendations.Count - 5);
        }
    }

    public async Task Run()
    {
        var files = BundleCommand.GetEntries(FilePaths);
        var assembly = GetType().GetTypeInfo().Assembly;
        var names = assembly.GetManifestResourceNames();

        IResult GetFile(string name)
        {
            var contentType = GetMimeType(name);
            var stream = assembly.GetManifestResourceStream($"NetPack.{name}");

            if (stream is not null)
            {
                return Results.Stream(stream, contentType);
            }

            return Results.NotFound();
        }

        Console.WriteLine("[netpack] Gathering bundle information ...");
        await using var hooks = RunHooks.For(files[0], PresetArgs.Hooks, isWatching: IsInteractive);
        using var interruption = IsInteractive ? new Interruption() : null;
        var results = await hooks.Track(() => Compile(hooks));
        Console.WriteLine("[netpack] Everything done!");

        if (interruption is not null)
        {
            using var watcher = new FileWatcher<Metadata>(results);

            var address = new ServerAddress("localhost", Port);
            var app = LiveServer.Create(address, watcher);

            app.MapGet("/", () => GetFile("index.html"));
            app.MapGet("/meta", () => Results.Content(watcher.Result.Stringify(), "application/json"));
            app.MapGet("/{name}", (string name) => GetFile(name));
            
            watcher.Install(async () =>
            {
                await hooks.Invalidate();
                return await hooks.Track(() => Compile(hooks));
            });
            
            Console.WriteLine("[netpack] Analyzer server running at {0}", address.Url);
            await app.StartAsync();
            await interruption.Requested;
        }
        else if (string.IsNullOrEmpty(OutFile))
        {
            // in this case we just print to the console
            Console.WriteLine("[netpack] Metadata =");
            Console.WriteLine(results.Stringify());
        }
    }

    private string GetMimeType(string name)
    {
        if (provider.TryGetContentType(name, out var contentType))
        {
            return contentType;
        }

        return "application/octet-stream";
    }
}
