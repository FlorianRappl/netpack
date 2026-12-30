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
const { basename, dirname } = require('path');
const readline = require('readline/promises');
const { enableCompileCache, flushCompileCache } = require('module');

// Loading a compiler often takes longer than using it. Newer versions of Node.js can keep what
// they made of its code (in the temporary directory) for the next build.
if (enableCompileCache && flushCompileCache) enableCompileCache();
const flushed = new Set();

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

// Angular has its own copy of the types, so both have to use the same TypeScript.
let angular;
const loadAngular = () => {
  angular = angular || (async () => {
    const tooling = require.resolve('@angular/compiler-cli/private/tooling');
    const ts = require(require.resolve('typescript', { paths: [dirname(tooling)] }));
    const { constructorParametersDownlevelTransform: transform } = await import(pathToFileURL(tooling).href);
    return { ts, transform };
  })();
  return angular;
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
  angular: async (content, file) => {
    // Prepares a file for the compiler that runs in the browser. For this it is enough to know
    // the file itself. Only what is different gets replaced, so that every line stays where it is.
    const { ts, transform } = await loadAngular();
    const name = '/file.ts';
    const source = ts.createSourceFile(name, content, ts.ScriptTarget.ESNext, true);
    const program = ts.createProgram([name], {
      target: ts.ScriptTarget.ESNext, module: ts.ModuleKind.ESNext,
      experimentalDecorators: true, noLib: true, noResolve: true, types: [],
    }, {
      getSourceFile: (m) => m === name ? source : undefined,
      fileExists: (m) => m === name,
      readFile: () => undefined,
      writeFile: () => {},
      getDefaultLibFileName: () => 'lib.d.ts',
      getCurrentDirectory: () => '/',
      getCanonicalFileName: (m) => m,
      useCaseSensitiveFileNames: () => true,
      getNewLine: () => '\n',
    });
    const errors = [];
    const report = (node, text) => {
      const { line, character } = source.getLineAndCharacterOfPosition(node.getStart(source));
      errors.push({ text, line: line + 1, column: character + 1 });
    };

    let result = source;
    try {
      // The code for older browsers is not needed, but only here the transformation has all it wants.
      program.emit(source, () => {}, undefined, false, {
        before: [(context) => (node) => {
          result = transform(program)(context)(node);
          return ts.factory.updateSourceFile(node, []);
        }],
      });
    } catch (err) {
      if (!err || !err.node) throw err;
      report(err.node, ts.flattenDiagnosticMessageText(err.diagnosticMessage || err.message, ' '));
    }

    const edits = [];
    const added = [];
    const components = new Set();
    const namespaces = new Set();
    const types = new Set();

    for (const { importClause: clause, moduleSpecifier } of source.statements.filter(ts.isImportDeclaration)) {
      const bindings = clause && clause.namedBindings;
      const isAngular = moduleSpecifier.text === '@angular/core';
      if (clause && clause.isTypeOnly && clause.name) types.add(clause.name.text);
      if (!bindings) continue;
      if (isAngular && ts.isNamespaceImport(bindings)) namespaces.add(bindings.name.text);
      for (const item of bindings.elements || [bindings]) {
        if (clause.isTypeOnly || item.isTypeOnly) types.add(item.name.text);
        if (isAngular && (item.propertyName || item.name).text === 'Component') components.add(item.name.text);
      }
    }

    // What does not exist at runtime: imported types, and the type of what is injected by a token.
    const unknown = new Set();
    const checkParameter = (node) => {
      if (!ts.isObjectLiteralExpression(node)) return;
      const find = (list, key) => (list.properties.find((m) => m.name.text === key) || {}).initializer;
      const type = find(node, 'type');
      const decorators = find(node, 'decorators');
      let root = type;
      while (root && ts.isPropertyAccessExpression(root)) root = root.expression;
      const hasToken = decorators && decorators.elements.map((m) => find(m, 'type')).some((m) => (m.name || m).text === 'Inject');
      if (root && (hasToken || types.has(root.text))) unknown.add(type);
    };

    const printer = ts.createPrinter({ removeComments: true }, {
      substituteNode: (_, node) => unknown.has(node) ? ts.factory.createIdentifier('undefined') : node,
    });
    const print = (node) => {
      const text = printer.printNode(ts.EmitHint.Unspecified, node, source);
      return text.includes('`') ? text : text.replace(/\s*\n\s*/g, ' ');
    };

    const getDecorators = (node) => (ts.canHaveDecorators(node) && ts.getDecorators(node)) || [];
    const isNew = (node) => ts.getOriginalNode(node).pos < 0;
    const removeDecorators = (before, after) => {
      const kept = new Set(getDecorators(after).map((m) => ts.getOriginalNode(m)));
      for (const node of getDecorators(before)) if (!kept.has(node)) edits.push([node.getStart(source), node.end, '']);
    };

    const applyChanges = (node) => {
      const before = ts.getOriginalNode(node);
      if (ts.isClassLike(node) && node !== before) {
        const members = [];
        for (const member of node.members) {
          const original = ts.getOriginalNode(member);
          if (isNew(member)) {
            const body = member.initializer && ts.isArrowFunction(member.initializer) && ts.skipParentheses(member.initializer.body);
            if (body && ts.isArrayLiteralExpression(body)) body.elements.forEach(checkParameter);
            members.push(';' + print(member));
          } else if (member !== original) {
            removeDecorators(original, member);
            (original.parameters || []).forEach((m, i) => removeDecorators(m, member.parameters[i]));
          }
        }
        if (members.length) edits.push([before.end - 1, before.end - 1, members.join(' ')]);
      } else if (ts.isImportDeclaration(node) && isNew(node)) {
        added.push(print(node));
      } else if (ts.isImportDeclaration(node) && node !== before) {
        edits.push([before.getStart(source), before.end, print(node)]);
      }
      ts.forEachChild(node, applyChanges);
    };
    applyChanges(result);

    // The files are imported, i.e. netpack takes care of them.
    let count = 0;
    const addResource = (node, isStyle) => {
      if (!ts.isStringLiteralLike(node)) {
        report(node, 'The location of a template or stylesheet has to be a plain string.');
        return `''`;
      }
      const url = JSON.stringify(/^[./]/.test(node.text) ? node.text : './' + node.text);
      const id = '__ng_resource_' + count++;
      added.push(isStyle
        ? `import { styles as ${id} } from ${url} with { type: 'netpack:styles' };`
        : `import ${id} from ${url} with { type: 'text' };`);
      return id;
    };

    const isComponent = (node) => ts.isPropertyAccessExpression(node)
      ? node.name.text === 'Component' && namespaces.has(node.expression.text)
      : components.has(node.text);
    const addResources = (node) => {
      const calls = ts.isClassLike(node) ? getDecorators(node).map((m) => m.expression).filter(ts.isCallExpression) : [];
      const metadata = (calls.find((m) => isComponent(m.expression)) || { arguments: [] }).arguments[0];
      const properties = metadata && ts.isObjectLiteralExpression(metadata) ? metadata.properties.filter((m) => m.name) : [];
      const styles = [];
      const locations = [];
      for (const property of properties) {
        const value = property.initializer || property.name;
        const replace = (text) => edits.push([property.getStart(source), property.end, text]);
        if (property.name.text === 'templateUrl') {
          replace('template: ' + addResource(value, false));
        } else if (property.name.text === 'styleUrl' || property.name.text === 'styleUrls') {
          const items = ts.isArrayLiteralExpression(value) ? [...value.elements] : [value];
          styles.push(...items.map((m) => addResource(m, true)));
          locations.push(replace);
        }
      }
      if (styles.length) {
        // The inline styles come first, as it is with the Angular CLI.
        const inline = properties.find((m) => m.name.text === 'styles');
        if (inline) {
          const value = inline.initializer || inline.name;
          edits.push([value.getStart(source), value.getStart(source), (inline.initializer ? '' : 'styles: ') + '[].concat(']);
          edits.push([value.end, value.end, ', ' + styles.join(', ') + ')']);
        }
        locations.forEach((replace, i) => replace(i || inline ? 'styleUrls: undefined' : `styles: [${styles.join(', ')}]`));
      }
      ts.forEachChild(node, addResources);
    };
    addResources(source);

    let js = '';
    let last = 0;
    const countLines = (text) => text.split('\n').length;
    for (const [start, end, text] of edits.sort((a, b) => a[0] - b[0] || a[1] - b[1])) {
      const missing = Math.max(0, countLines(content.slice(start, end)) - countLines(text));
      js += content.slice(last, start) + text + '\n'.repeat(missing);
      last = end;
    }
    js += content.slice(last) + '\n' + added.join('\n');
    return { js, errors };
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
  // In one piece: a second write would wait until the first one is acknowledged (40 ms).
  client.write(JSON.stringify(result === undefined ? null : result) + '\n');
  // Not at the end, as the process is stopped rather than left to end on its own.
  if (flushCompileCache && !flushed.has(type)) {
    flushed.add(type);
    setImmediate(flushCompileCache);
  }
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
    /// exactly once, on first use. Whoever knows that there will be a command can do so
    /// earlier, as it takes a while until Node is ready.</summary>
    internal void EnsureStarted()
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
        // Every command is waited for, so there is nothing to be gained by collecting data.
        client.NoDelay = true;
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
