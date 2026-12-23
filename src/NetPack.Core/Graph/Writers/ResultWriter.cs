namespace NetPack.Graph.Writers;

using System.Collections.Concurrent;
using System.Collections.Generic;
using NetPack.Graph.Bundles;
using NetPack.Plugins;

abstract class ResultWriter(BundlerContext context)
{
    protected readonly BundlerContext _context = context;

    public event EventHandler? Started;
    public event EventHandler? Finished;

    /// <summary>
    /// Renders every asset and bundle and returns a report of what was emitted
    /// (file name, byte size and, for bundles, module count) so callers can print
    /// a build summary.
    /// </summary>
    public async Task<IReadOnlyList<EmittedFile>> WriteOut(OutputOptions options)
    {
        Started?.Invoke(this, EventArgs.Empty);

        var hooks = _context.Hooks;

        if (options.IsOptimizing)
        {
            await Fire(hooks?.Compilation.Optimize, options);
            await Fire(hooks?.Compilation.OptimizeDependencies, options);

            // Whole-program tree-shaking: prune dead code and unreferenced,
            // side-effect-free modules before anything is rendered.
            TreeShakePass.Run(_context);

            await Fire(hooks?.Compilation.AfterOptimizeDependencies, options);
            await Fire(hooks?.Compilation.OptimizeModules, options);
            await Fire(hooks?.Compilation.AfterOptimizeModules, options);
            await Fire(hooks?.Compilation.OptimizeChunks, options);
            await Fire(hooks?.Compilation.AfterOptimizeChunks, options);
            await Fire(hooks?.Compilation.OptimizeTree, options);
            await Fire(hooks?.Compilation.OptimizeChunkModules, options);
        }

        await Fire(hooks?.Compilation.ModuleIds, options);
        await Fire(hooks?.Compilation.ChunkIds, options);
        await Fire(hooks?.Compilation.Seal, options);
        await Fire(hooks?.Compilation.ContentHash, options);

        await AssignHashedNames(options);

        _context.PassContext?.Store(IncrementalPass.ChunksHashes, "completed", true);

        await Fire(hooks?.Compilation.AfterCodeGeneration, options);

        // A shouldEmit hook may veto writing entirely (return { emit: false }).
        if (hooks is not null && hooks.Compiler.ShouldEmit.Count > 0)
        {
            var vetoed = await hooks.Compiler.ShouldEmit.CallAsync(new CompilationContext
            {
                BundlerContext = _context,
                OutputOptions = options,
                IsDevelopment = options.IsReloading,
            });

            if (vetoed)
            {
                await Fire(hooks.Compiler.Done, options);
                Finished?.Invoke(this, EventArgs.Empty);
                return [];
            }
        }

        await Fire(hooks?.Compiler.Emit, options);

        var emitted = new ConcurrentBag<EmittedFile>();

        // Re-encoding an image can take as long as rendering a large bundle and neither
        // needs the other, so they are emitted side by side. The exception are assets
        // (e.g. from `public/`) named like a bundle: these go first, so that the bundle
        // is what ends up in the output.
        var bundleNames = _context.Bundles.Values
            .Select(bundle => bundle.GetFileName())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var assets = _context.Assets.Values.ToLookup(asset => IsBundleOutput(asset.GetFileName()));

        await EmitAssets(assets[true], emitted, options);
        await Task.WhenAll(
            EmitAssets(assets[false], emitted, options),
            EmitBundles(emitted, options));

        _context.PassContext?.Store(IncrementalPass.ChunkAsset, "completed", emitted.Count);

        await RunAssetHooks(emitted, options);

        WriteLicenseManifest(emitted, options);

        await Fire(hooks?.Compilation.AfterSeal, options);
        await Fire(hooks?.Compiler.AfterCompile, options);
        await Fire(hooks?.Compiler.Done, options);

        Finished?.Invoke(this, EventArgs.Empty);
        return emitted.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();

        bool IsBundleOutput(string name) => bundleNames.Contains(name)
            || (name.EndsWith(".map", StringComparison.OrdinalIgnoreCase) && bundleNames.Contains(name[..^4]));
    }

    private Task EmitAssets(IEnumerable<Asset> assets, ConcurrentBag<EmittedFile> emitted, OutputOptions options)
        => Parallel.ForEachAsync(assets, async (asset, ct) =>
        {
            // Assets that are inlined (via global threshold or per-import ?inline=
            // override) are embedded as data URIs — no separate file to emit.
            if (Bundle.IsInlined(asset.Root, asset, options))
            {
                return;
            }

            var fn = asset.GetFileName();
            using var dst = OpenWrite(fn);
            using var src = await asset.CreateStream(options);
            await src.CopyToAsync(dst, ct);
            var size = src.CanSeek ? src.Length : dst.CanSeek ? dst.Length : 0;
            CloseWrite(fn, dst);
            emitted.Add(new EmittedFile(fn, size, Modules: 0, IsBundle: false));
        });

    private Task EmitBundles(ConcurrentBag<EmittedFile> emitted, OutputOptions options)
        => Parallel.ForEachAsync(_context.Bundles.Values, async (bundle, ct) =>
        {
            var fn = bundle.GetFileName();
            long size;

            using (var dst = OpenWrite(fn))
            {
                using var src = await bundle.CreateStream(options);
                await src.CopyToAsync(dst, ct);
                size = src.CanSeek ? src.Length : dst.CanSeek ? dst.Length : 0;
                CloseWrite(fn, dst);
            }

            emitted.Add(new EmittedFile(fn, size, bundle.Items.Length, IsBundle: true));

            // A JS bundle may have produced a companion source map.
            if (bundle.SourceMap is { } map)
            {
                var mapName = $"{fn}.map";
                using var mapDst = OpenWrite(mapName);
                await mapDst.WriteAsync(map, ct);
                CloseWrite(mapName, mapDst);
                emitted.Add(new EmittedFile(mapName, map.Length, Modules: 0, IsBundle: false));
            }
        });

    /// <summary>
    /// Writes the license manifest (<c>licenses.json</c> / <c>licenses.spdx</c>)
    /// for the <see cref="LicenseMode.Json"/> / <see cref="LicenseMode.Spdx"/>
    /// modes. If a file of that name already exists (e.g. copied from <c>public/</c>)
    /// a short suffix is added so nothing is clobbered.
    /// </summary>
    private void WriteLicenseManifest(ConcurrentBag<EmittedFile> emitted, OutputOptions options)
    {
        if (options.Licenses is not (LicenseMode.Json or LicenseMode.Spdx))
        {
            return;
        }

        var extension = options.Licenses == LicenseMode.Spdx ? ".spdx" : ".json";
        var name = $"licenses{extension}";

        if (emitted.Any(f => string.Equals(f.Name, name, StringComparison.Ordinal)) || ReadEmitted(name) is not null)
        {
            name = $"licenses-{Guid.NewGuid().ToString("N")[..6]}{extension}";
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(LicenseCollector.Render(options.Licenses, _context));
        WriteEmitted(name, bytes);
        emitted.Add(new EmittedFile(name, bytes.Length, Modules: 0, IsBundle: false));
    }

    /// <summary>Fires a compilation/compiler hook (a no-op when null or untapped),
    /// building the context lazily so an untapped hook costs nothing.</summary>
    private Task Fire(SeriesHook<CompilationContext>? hook, OutputOptions options)
        => hook is null || hook.Count == 0
            ? Task.CompletedTask
            : hook.CallAsync(new CompilationContext
            {
                BundlerContext = _context,
                OutputOptions = options,
                IsDevelopment = options.IsReloading,
            });

    /// <summary>
    /// Runs the asset-stage hooks (<c>additionalAssets</c>, <c>processAssets</c>,
    /// <c>afterProcessAssets</c>, and <c>afterEmit</c> / the <c>afterBundling</c>
    /// alias). The emitted files are handed to the taps as a mutable name→bytes map
    /// via the context <c>State</c>; any entry a hook rewrites (or adds) is written
    /// back. Skipped entirely when none of these hooks is tapped, so a hook-less
    /// build is unaffected.
    /// </summary>
    private async Task RunAssetHooks(ConcurrentBag<EmittedFile> emitted, OutputOptions options)
    {
        if (_context.Hooks is not { } hooks)
        {
            return;
        }

        var tapped = hooks.Compilation.AdditionalAssets.Count
            + hooks.Compilation.ProcessAssets.Count
            + hooks.Compilation.AfterProcessAssets.Count
            + hooks.Compiler.AfterEmit.Count;

        if (tapped == 0)
        {
            return;
        }

        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        foreach (var file in emitted)
        {
            if (ReadEmitted(file.Name) is { } bytes)
            {
                assets[file.Name] = bytes;
            }
        }

        // Snapshot the original references so we only persist what actually changed.
        var original = new Dictionary<string, byte[]>(assets, StringComparer.Ordinal);

        var context = new CompilationContext
        {
            BundlerContext = _context,
            OutputOptions = options,
            IsDevelopment = options.IsReloading,
        };
        context.State[PresetHooks.AssetsStateKey] = assets;

        // Ordered: additions, processing, post-processing, then the emit transform.
        await hooks.Compilation.AdditionalAssets.CallAsync(context);
        await hooks.Compilation.ProcessAssets.CallAsync(context);
        await hooks.Compilation.AfterProcessAssets.CallAsync(context);
        await hooks.Compiler.AfterEmit.CallAsync(context);

        foreach (var (name, bytes) in assets)
        {
            if (!original.TryGetValue(name, out var previous) || !ReferenceEquals(previous, bytes))
            {
                WriteEmitted(name, bytes);
            }
        }
    }

    /// <summary>
    /// When the naming template requests a content hash, renders every JS/CSS
    /// bundle once to hash its output, then assigns hashed <see cref="Bundle.OutputName"/>s
    /// so the real render (and every reference to a bundle) uses the hashed name.
    /// Hashes are computed against the un-hashed references uniformly (a two-phase
    /// pass), so the result is deterministic. The entry HTML keeps its own name.
    /// Note: a hash reflects a bundle's own content, so a change confined to a
    /// referenced (e.g. shared) bundle re-hashes that bundle but not its
    /// dependents.
    /// </summary>
    private async Task AssignHashedNames(OutputOptions options)
    {
        if (!options.EntryNames.Contains("[hash]", StringComparison.Ordinal))
        {
            return;
        }

        var hashes = new List<(Bundle Bundle, string Hash)>();

        foreach (var bundle in _context.Bundles.Values)
        {
            // The HTML document is the stable entry point; leave its name alone
            // (it still picks up the hashed names of the bundles it references).
            if (bundle.Type == ".html")
            {
                continue;
            }

            using var buffer = new MemoryStream();

            using (var src = await bundle.CreateStream(options))
            {
                await src.CopyToAsync(buffer);
            }

            hashes.Add((bundle, await Hash.ComputeHash(buffer)));
        }

        foreach (var (bundle, hash) in hashes)
        {
            bundle.AssignOutputName(options.EntryNames, hash);
        }
    }

    protected abstract Stream OpenWrite(string name);

    protected virtual void CloseWrite(string name, Stream stream)
    {
    }

    /// <summary>Reads back a just-emitted file's bytes (for hook transforms), or
    /// null if it isn't available.</summary>
    protected abstract byte[]? ReadEmitted(string name);

    /// <summary>Overwrites an emitted file with new bytes (after a hook transform).</summary>
    protected abstract void WriteEmitted(string name, byte[] bytes);
}
