namespace NetPack;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NetPack.Json;

class NodeJs : IDisposable
{
    private static readonly string command = @"const net = require('net');
const { fileURLToPath, pathToFileURL } = require('url');
const { basename } = require('path');
const readline = require('readline/promises');

const client = net.createConnection({ port: +process.argv.pop(), host: '127.0.0.1' }, () => {
  console.log(`Using Node.js ${process.version} with netpack.`);
});

const rl = readline.createInterface(client);

// The process only exists for a single build, so a change of the configuration is noticed.
let svelteConfig;
const loadSvelte = (path) => {
  svelteConfig = svelteConfig || (path ? import(pathToFileURL(path).href).then((m) => m.default || m) : Promise.resolve({}));
  return svelteConfig;
};

// Svelte 4 can only replace components with the help of another package. If it is not
// installed the page is reloaded.
const loadSvelteHmr = (walk) => {
  try {
    // `import.meta` itself is not available to the code of an update.
    return require('svelte-hmr').createMakeHot({ walk, meta: '({ hot: import.meta.hot })' });
  } catch (err) {
    if (err.code !== 'MODULE_NOT_FOUND') throw err;
    return null;
  }
};

const commands = {
  sass: (content, file) => {
    const sass = require('sass');
    const url = pathToFileURL(file);
    const { css, loadedUrls } = sass.compileString(content, { url });
    return { css, files: (loadedUrls || []).filter((m) => m.protocol === 'file:').map((m) => fileURLToPath(m)) };
  },
  less: async (content, file) => {
    const less = require('less');
    // The files behind a URL are looked up from the main file, no matter which one had it.
    const { css, imports } = await less.render(content, { filename: file, rewriteUrls: 'all' });
    return { css, files: imports };
  },
  postcss: async (content, file) => {
    const postcss = require('postcss');
    const path = require('path');
    const fs = require('fs');
    const cwd = process.cwd();

    // Resolve a module from the project's node_modules (not the bundler's).
    const resolveFrom = (name) => require(require.resolve(name, { paths: [cwd] }));

    // Turn a required module + options into an actual PostCSS plugin instance.
    // A plugin author exports either a factory (call it with options) or, rarely,
    // an already-built plugin object/function (use as-is).
    const instantiate = (mod, opts) => {
      const factory = (mod && mod.default) || mod;
      if (typeof factory === 'function') {
        return (opts === undefined || opts === null || opts === true) ? factory() : factory(opts);
      }
      return factory;
    };

    // Normalize the many `plugins` shapes into an array of instances. The object
    // shorthand ({ 'tailwindcss': {}, 'autoprefixer': {} }) is what postcss(...)
    // itself cannot consume — passing it raw is what triggers the classic
    // '[object Object] is not a PostCSS plugin' error.
    const normalize = (plugins) => {
      if (!plugins) return [];
      if (Array.isArray(plugins)) {
        return plugins.map((p) => (typeof p === 'string' ? instantiate(resolveFrom(p)) : p)).filter(Boolean);
      }
      const out = [];
      for (const name of Object.keys(plugins)) {
        const opts = plugins[name];
        if (opts === false || opts === null) continue; // disabled
        out.push(instantiate(resolveFrom(name), opts));
      }
      return out;
    };

    const loadConfigFile = () => {
      const names = ['postcss.config.js', 'postcss.config.cjs', '.postcssrc.js', '.postcssrc.cjs', '.postcssrc.json', '.postcssrc'];
      for (const name of names) {
        const p = path.join(cwd, name);
        if (!fs.existsSync(p)) continue;
        if (name.endsWith('.json') || name === '.postcssrc') return JSON.parse(fs.readFileSync(p, 'utf8'));
        return require(p);
      }
      const pkgPath = path.join(cwd, 'package.json');
      if (fs.existsSync(pkgPath)) {
        const pkg = JSON.parse(fs.readFileSync(pkgPath, 'utf8'));
        if (pkg && pkg.postcss) return pkg.postcss;
      }
      return null;
    };

    let plugins;
    let options = {};

    // Prefer postcss-load-config (the loader Vite/most tools use): it handles
    // every config format and normalizes plugins for us. Fall back to a manual
    // load + normalize when it isn't installed.
    try {
      const mod = resolveFrom('postcss-load-config');
      const load = (mod && mod.default) || mod;
      const loaded = await load({ cwd, env: process.env.NODE_ENV || 'production' }, cwd);
      plugins = loaded.plugins;
      options = loaded.options || {};
    } catch (e) {
      let config = loadConfigFile();
      if (typeof config === 'function') config = config({ cwd, env: process.env.NODE_ENV || 'production' });
      config = config || {};
      options = config.options || {};
      plugins = normalize(config.plugins);
    }

    const result = await postcss(plugins || []).process(content, Object.assign({}, options, { from: file, to: file }));
    return { css: result.css, files: result.messages.filter((m) => m.type === 'dependency' && m.file).map((m) => m.file) };
  },
  'svelte-preprocess': async (content, file, config) => {
    const { preprocess } = await loadSvelte(config);
    if (!preprocess) return { js: content };
    const { code, dependencies } = await require('svelte/compiler').preprocess(content, preprocess, { filename: file });
    return { js: code, files: dependencies };
  },
  svelte: async (content, file, target, css, config) => {
    const { compile, VERSION, walk } = require('svelte/compiler');
    const { compilerOptions = {} } = await loadSvelte(config);
    const major = parseInt(VERSION, 10);
    const base = basename(file).replace(/\.svelte$/, '').replace(/[^A-Za-z0-9_$]/g, '_') || 'Component';
    const name = /^[A-Z]/.test(base) ? base : 'C' + base;
    const isServer = target === 'server';
    const options = { dev: false, css, ...compilerOptions, filename: file, name };
    const isExternal = options.css === 'external';
    // The instances of a custom element cannot be replaced.
    const isHot = target === 'hot' && !options.customElement;
    if (major >= 5) {
      options.generate = isServer ? 'server' : 'client';
      options.hmr = isHot;
      // By default it is made from the name of the file, i.e. the styles of an update would
      // be taken for those that are there already.
      if (isHot && !options.cssHash) options.cssHash = ({ hash, css }) => 'svelte-' + hash(css);
    } else {
      options.generate = isServer ? 'ssr' : 'dom';
    }
    const makeHot = isHot && major < 5 ? loadSvelteHmr(walk) : null;
    if (makeHot) options.dev = true;
    const compiled = compile(content, options);
    const js = makeHot
      ? makeHot({ id: file, compiledCode: compiled.js.code, compiled, originalCode: content, compileOptions: options })
      : compiled.js.code;
    return { js, css: (isExternal && compiled.css && compiled.css.code) || '' };
  },
  'svelte-module': async (content, file, target) => {
    // Before Svelte 5, and even more so without it, this is a script like any other.
    const { compileModule } = await Promise.resolve().then(() => require('svelte/compiler')).catch((err) => {
      if (err.code !== 'MODULE_NOT_FOUND') throw err;
      return {};
    });
    if (!compileModule) return { js: content };
    return { js: compileModule(content, { filename: file, generate: target === 'server' ? 'server' : 'client', dev: false }).js.code };
  },
  solid: (content, file, target, hydratable) => {
    // Solid's JSX is a whole compiler pass (dom-expressions), not a factory call,
    // so we delegate to the official transform: babel-preset-solid. TypeScript
    // sources (.tsx) additionally need @babel/preset-typescript to parse and strip
    // the type syntax. Presets are resolved from the project's node_modules.
    const babel = require('@babel/core');
    const isTs = /\.tsx?$/.test(file);
    const presets = [['babel-preset-solid', {
      generate: target === 'server' ? 'ssr' : 'dom',
      hydratable: hydratable === 'true',
    }]];
    if (isTs) {
      presets.push(['@babel/preset-typescript', { isTSX: true, allExtensions: true }]);
    }
    const result = babel.transformSync(content, {
      filename: file,
      presets,
      plugins: target === 'hot' ? [['solid-refresh/babel', { bundler: 'esm' }]] : [],
      babelrc: false,
      configFile: false,
      sourceMaps: false,
    });
    return { js: (result && result.code) || '' };
  },
  codegen: async (file) => {
    const context = { name: file, options: {}, addDependency() {} };
    const res = await require(file).call(context);
    return typeof res === 'string' ? res : res.value;
  },
  module: async (file, name, ...args) => {
    const imported = await import(pathToFileURL(file).href);
    return await imported[name](...args);
  },
  hook: async (modulePath, payload) => {
    // A preset hook module: default-export (or module.exports) an async function
    // that receives the invocation payload and may return a result the bundler
    // applies (e.g. transformed asset contents). Resolution happened in .NET; we
    // just import and call.
    const imported = await import(pathToFileURL(modulePath).href);
    const fn = imported && (imported.default || imported);
    if (typeof fn !== 'function') {
      throw new Error('hook module has no callable default export: ' + modulePath);
    }
    const parsed = JSON.parse(payload);
    if (parsed.options == null) parsed.options = {};
    const result = await fn(parsed);
    return result === undefined ? null : result;
  },
};

// Another file than the one that is compiled may have the mistake, so it has to be watched.
const styles = ['sass', 'less', 'postcss'];
const findCulprit = (err) => {
  const url = err && err.span && err.span.url;
  const file = url ? (url.protocol === 'file:' ? fileURLToPath(url) : '') : err && (err.filename || err.file);
  return typeof file === 'string' && file ? [file] : [];
};

rl.on('line', async (data) => {
  let result = null;
  let type = '?';
  try {
    const cmd = JSON.parse(data);
    type = cmd.type;
    const command = commands[cmd.type];
    if (!command) throw new Error('unknown command: ' + cmd.type);
    result = await command(...cmd.args);
  } catch (err) {
    console.error('[netpack] ' + type + ' command failed: ' + (err && err.stack || err));
    result = styles.includes(type) ? { failed: true, files: findCulprit(err) } : null;
  }
  // Always respond so the bundler never blocks waiting for a line.
  client.write(JSON.stringify(result === undefined ? null : result));
  client.write('\n');
});
";

    private readonly record struct WorkItem(string Command, string Line, TaskCompletionSource<JsonDocument> Response);

    private readonly string _root;
    private readonly Channel<WorkItem> _channel;
    private readonly CancellationTokenSource _cts;
    // Kept, as the source does not provide it anymore once it is disposed.
    private readonly CancellationToken _token;
    private Exception? _failure;
    private int _started;

    public NodeJs(string root)
    {
        _root = root;
        _cts = new();
        _token = _cts.Token;
        _channel = Channel.CreateUnbounded<WorkItem>();

        // The Node process and its socket are started lazily on the first command
        // (see EnsureStarted). Most builds — plain JS/TS/CSS/HTML — never invoke the
        // bridge, so they must not pay for spawning Node or binding a port. This
        // also avoids a stampede of concurrent processes/ports when many bundles
        // run in parallel (e.g. a test suite).
    }

    /// <summary>The program to run, which is looked up in the <c>PATH</c>.</summary>
    internal string Executable { get; init; } = "node";

    /// <summary>Starts the queue processor (which spawns Node and opens the socket)
    /// exactly once, on first use.</summary>
    private void EnsureStarted()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _ = Task.Run(ProcessQueueAsync);
        }
    }

    private Process Start(int port)
    {
        var startInfo = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            WorkingDirectory = _root,
            CreateNoWindow = true,
            Arguments = $"-e \"{command}\" {port}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            // By default this is the code page of the console on Windows.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        Process process;

        try
        {
            process = Process.Start(startInfo)!;
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"Node.js could not be started. Make sure that it is installed and in the PATH. ({ex.Message})", ex);
        }

        process.ErrorDataReceived += OnError;
        process.OutputDataReceived += OnOutput;
        
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        return process;
    }

    // There is no data once the process has ended.
    private void OnError(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is not null)
        {
            Console.Error.WriteLine(e.Data);
        }
    }

    private void OnOutput(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is not null)
        {
            Console.Out.WriteLine(e.Data);
        }
    }

    /// <summary>
    /// Runs a command, one after the other. The task fails if there is no Node to do so,
    /// whether it could not be started or has ended in the meantime.
    /// </summary>
    public Task<JsonDocument> RunCommand(string command, params List<string> args)
    {
        var cmd = new CommandDefinition
        {
            Type = command,
            Args = args,
        };

        // Whoever waits for the response has a lot to do with it, while the next command
        // should be on its way already.
        var response = new TaskCompletionSource<JsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        var line = JsonSerializer.Serialize(cmd, SourceGenerationContext.Default.CommandDefinition);
        EnsureStarted();

        if (!_channel.Writer.TryWrite(new WorkItem(command, line, response)))
        {
            response.SetException(_failure!);
        }

        return response.Task;
    }

    /// <summary>Answers all commands. If that is not possible (anymore) they fail, as
    /// otherwise the build would wait for them forever.</summary>
    private async Task ProcessQueueAsync()
    {
        try
        {
            await RunAsync();
        }
        catch (Exception ex)
        {
            _failure = _token.IsCancellationRequested ? new ObjectDisposedException(nameof(NodeJs)) : ex;
            _channel.Writer.Complete();

            while (_channel.Reader.TryRead(out var item))
            {
                item.Response.SetException(_failure);
            }
        }
    }

    private async Task RunAsync()
    {
        // Bind an OS-assigned ephemeral port so concurrent bridges never collide
        // (a fixed port made parallel builds race for the same socket).
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;

        var clientOpen = server.AcceptTcpClientAsync(_token).AsTask();
        using var process = Start(port);
        using var registration = _token.Register(process.Kill);

        if (await Task.WhenAny(clientOpen, process.WaitForExitAsync(_token)) != clientOpen)
        {
            _token.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"Node.js has ended (exit code {process.ExitCode}) before it was ready.");
        }

        using var client = await clientOpen;
        using var stream = client.GetStream();
        var utf8 = new UTF8Encoding(false);
        using var writer = new StreamWriter(stream, utf8, -1, true) { NewLine = "\n" };
        using var reader = new StreamReader(stream, utf8, false, -1, true);

        await foreach (var item in _channel.Reader.ReadAllAsync(_token))
        {
            string? message = null;

            try
            {
                await writer.WriteLineAsync(item.Line);
                await writer.FlushAsync(_token);
                message = await reader.ReadLineAsync(_token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // The process is gone, which is the same as no response.
            }

            if (message is null)
            {
                Exception error = _token.IsCancellationRequested
                    ? new ObjectDisposedException(nameof(NodeJs))
                    : new InvalidOperationException($"Node.js has ended unexpectedly while running the {item.Command} command.");
                item.Response.SetException(error);
                throw error;
            }

            try
            {
                item.Response.SetResult(JsonDocument.Parse(message));
            }
            catch (JsonException ex)
            {
                item.Response.SetException(ex);
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
