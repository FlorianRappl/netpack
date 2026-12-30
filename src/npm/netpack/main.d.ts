import type { ChildProcess } from "child_process";

/**
 * Runs the netpack native binary with the given raw CLI arguments,
 * e.g. `run(["bundle", "src/index.html", "--minify"])`.
 */
export function run(argv: string[]): ChildProcess;

/**
 * Runs a single netpack command with a set of options, e.g.
 * `run("bundle", { minify: true })`.
 */
export function run(command: string, args: Record<string, string | boolean>): ChildProcess;

export type ModuleFormat = "esm" | "cjs" | "umd" | "systemjs";
export type Platform = "web" | "node" | "deno";
export type PackagesMode = "bundle" | "external";
export type LicenseMode = "skip" | "preamble" | "json" | "spdx";
export type DropKind = "console" | "debugger";

/** The frameworks that netpack recognizes. */
export type Framework = "angular" | "astro" | "solid" | "svelte" | "vue";

/**
 * What to do differently for some of the frameworks: `false` turns one off, and `include`
 * limits it to some files or folders of the project (only available for Solid).
 */
export type FrameworkOptions = Partial<Record<Exclude<Framework, "solid">, false>> & {
  solid?: false | { include: string | string[] };
};
export type SourceMapMode = "linked" | "inline" | "external" | "none";
export type CssMode = "auto" | "link" | "style" | "none" | "export";

/** Details passed to {@link BuildEvents.onBuild} when a (re)build succeeds. */
export interface BuildInfo {
  /** Wall-clock build time in milliseconds, when the CLI reported it. */
  durationMs?: number;
  /** False for rebuilds triggered by a file change under `watch`/`serve`. */
  initial: boolean;
}

/**
 * Build lifecycle callbacks for the long-running commands (`serve`, and
 * `bundle` with `watch: true`), letting a program react to each (re)build.
 * Wired entirely in the npm layer by watching the binary's stdout/stderr for
 * its build markers — there is no separate IPC channel, and all output is
 * still forwarded to the terminal unchanged.
 */
export interface BuildEvents {
  /** Fires when a build (or rebuild) begins. */
  onStart?: () => void;
  /** Fires when a build (or rebuild) completes successfully. */
  onBuild?: (info: BuildInfo) => void;
  /** Fires when a rebuild fails (the process keeps running under watch/serve). */
  onError?: (error: Error) => void;
}

/**
 * A preset: either a reference (a path to a `netpack.json`-style file, or a
 * package/module name resolved like a dependency), or an inline preset object.
 * An inline object is written to a temporary file automatically; any relative
 * path inside it (`./…`, `../…`) is resolved against the current working
 * directory first, so it keeps working from the temp location.
 */
export type Preset = string | Record<string, unknown>;

/**
 * Mixed into the commands that support presets (`bundle`, `serve`, `analyze`).
 */
export interface PresetOptions {
  /**
   * One or more presets to apply, mirroring `--preset`. Pass a reference
   * (path or module name), an inline preset object, or an array of either.
   * CLI options passed directly still win over preset values.
   */
  preset?: Preset | Preset[];
}

export type LogLevel = "silent" | "error" | "warning" | "info" | "debug" | "verbose";

export interface CommonOptions {
  /**
   * Aborts the underlying process. Useful for long-running commands
   * (`serve`, or `bundle` with `watch: true`): call `controller.abort()` to
   * stop the bundler.
   */
  signal?: AbortSignal;

  /**
   * Console verbosity, mirroring `--log-level` (default "info"). Note that
   * "silent"/"error"/"warning" suppress the build progress lines the build-event
   * callbacks rely on, so `onStart`/`onBuild` may not fire at those levels.
   */
  logLevel?: LogLevel;
}

export interface BundleOptions extends CommonOptions, BuildEvents, PresetOptions {
  /** Output directory (default "dist"). */
  outdir?: string;
  /** The file for the bundle of a script or stylesheet, instead of `outdir`. Everything else is placed next to it. */
  outfile?: string;
  /** Minify + tree-shake the output. */
  minify?: boolean;
  /** Emit a source map for each JS bundle. `true` is the same as "linked", i.e. a file next to it. */
  sourcemap?: boolean | SourceMapMode;
  /** Set to `false` to leave the original code out of the source maps (default `true`). */
  sourcesContent?: boolean;
  /** Clean the output directory first. */
  clean?: boolean;
  /** Import specifiers to keep external. */
  external?: string[];
  /** Dependencies emitted as shared bundles + import-map entries. */
  shared?: string[];
  /** Output module format (default "esm"). */
  format?: ModuleFormat;
  /** The global variable for the exports of a UMD bundle, e.g. "MyLib" or "Acme.MyLib". */
  globalName?: string;
  /** The global variables in which a UMD bundle finds its externals, e.g. `{ react: "React" }`. */
  globals?: Record<string, string>;
  /** Target runtime (default "web"). */
  platform?: Platform;
  /** Compile-time constant substitutions, e.g. `{ "process.env.NODE_ENV": '"production"' }`. */
  define?: Record<string, string>;
  /** Import-specifier rewrites, e.g. `{ react: "preact/compat" }`. */
  alias?: Record<string, string>;
  /** Global variables that come from a module, e.g. `{ Buffer: "buffer#Buffer" }`. */
  provide?: Record<string, string>;
  /** What to leave out of the output, e.g. `["console", "debugger"]`. */
  drop?: DropKind[];
  /** Compile Solid components in a way that the page can take over what was rendered on the server. Required for both builds. */
  hydratable?: boolean;
  /** What to do differently for some of the frameworks, e.g. `{ angular: false, solid: { include: "src/solid/" } }`. */
  frameworks?: FrameworkOptions;
  /** Per-extension loader overrides, e.g. `{ ".svg": "text" }`. */
  loader?: Record<string, string>;
  /** Naming template with `[name]`/`[hash]`, e.g. "[name]-[hash]". */
  entryNames?: string;
  /** Base path/URL prepended to references to emitted files. */
  publicPath?: string;
  /** What the output has to run in, e.g. "es2020" or ["chrome100", "safari15"] (default "esnext"). */
  target?: string | string[];
  /** Text placed on top of the entry JS bundle, followed by a newline. */
  banner?: string;
  /** Third-party license handling (default "skip"). */
  licenses?: LicenseMode;
  /** How imported CSS is referenced (default "auto"). */
  css?: CssMode;
  /** Extra package.json `exports` conditions. */
  conditions?: string[];
  /** Set to "external" to keep every node_modules import external. */
  packages?: PackagesMode;
  /** Rebuild on file changes (long-running; use `signal` to stop). */
  watch?: boolean;
  /** Debounce delay in milliseconds for watch mode (default 200). */
  watchDelay?: number;
  /** Maximum size in bytes to inline assets as data URIs (0 = disabled). */
  inlineLimit?: number;
}

export interface ServeOptions extends CommonOptions, BuildEvents, PresetOptions {
  /** The host to bind to (default "localhost"). Use "0.0.0.0" for access from the network. */
  host?: string;
  /** The certificate (PEM) to serve via HTTPS. */
  certfile?: string;
  /** The private key (PEM) of the certificate, if it is not part of that file. */
  keyfile?: string;
  /** Port for the dev server (default 1234). */
  port?: number;
  /** Forwards requests to other servers, by the beginning of the path. */
  proxy?: Record<string, string>;
  minify?: boolean;
  external?: string[];
  shared?: string[];
  define?: Record<string, string>;
  alias?: Record<string, string>;
  /** Global variables that come from a module, e.g. `{ Buffer: "buffer#Buffer" }`. */
  provide?: Record<string, string>;
  /** What to leave out of the output, e.g. `["console", "debugger"]`. */
  drop?: DropKind[];
  /** Compile Solid components in a way that the page can take over what was rendered on the server. Required for both builds. */
  hydratable?: boolean;
  /** What to do differently for some of the frameworks, e.g. `{ angular: false, solid: { include: "src/solid/" } }`. */
  frameworks?: FrameworkOptions;
  loader?: Record<string, string>;
  /** What the output has to run in, e.g. "es2020" or ["chrome100", "safari15"] (default "esnext"). */
  target?: string | string[];
  /** Text placed on top of the entry JS bundle, followed by a newline. */
  banner?: string;
  /** How imported CSS is referenced (default "auto"). */
  css?: CssMode;
  /** Maximum size in bytes to inline assets as data URIs (0 = disabled). */
  inlineLimit?: number;
}

export interface GraphOptions extends CommonOptions {
  /**
   * A file to also persist the graph JSON to. When omitted, a temporary file
   * is used internally and cleaned up (the parsed graph is still returned).
   */
  outfile?: string;
}

export interface AnalyzeOptions extends CommonOptions, PresetOptions {
  /** A file to also persist the analysis JSON to (a temp file is used otherwise). */
  outfile?: string;
  external?: string[];
  shared?: string[];
  /** What to leave out of the output, e.g. `["console", "debugger"]`. */
  drop?: DropKind[];
  /** Compile Solid components in a way that the page can take over what was rendered on the server. Required for both builds. */
  hydratable?: boolean;
  /** What to do differently for some of the frameworks, e.g. `{ angular: false, solid: { include: "src/solid/" } }`. */
  frameworks?: FrameworkOptions;
  /** How imported CSS is referenced (default "auto"). */
  css?: CssMode;
}

export interface RunResult {
  /** The process exit code (0 on success). */
  code: number;
}

export interface GraphResult extends RunResult {
  /** The parsed dependency graph. */
  graph: unknown;
}

export interface AnalyzeResult extends RunResult {
  /** The parsed analysis data. */
  analysis: unknown;
}

/** One or several files to start from. */
export type EntryPoints = string | string[];

/**
 * Typed, Promise-based wrappers around the netpack commands. Prefer these over
 * `run` when calling the bundler from a Node.js program. Each rejects on a
 * non-zero exit code.
 */
export const netpack: {
  /** Produces a production build of `entry` (one or several) into `options.outdir` (default "dist") or `options.outfile`. */
  bundle(entry: EntryPoints, options?: BundleOptions): Promise<RunResult>;
  /**
   * Starts the dev server for `entry`. Long-running: the returned Promise
   * resolves once the server stops (e.g. via `options.signal`).
   */
  serve(entry: EntryPoints, options?: ServeOptions): Promise<RunResult>;
  /** Builds the dependency graph for `entry` and resolves with the parsed JSON. */
  graph(entry: string, options?: GraphOptions): Promise<GraphResult>;
  /** Analyzes `entry` and resolves with the parsed analysis JSON. */
  analyze(entry: EntryPoints, options?: AnalyzeOptions): Promise<AnalyzeResult>;
  /** Inspects a previously produced graph JSON file. */
  inspect(graphFile: string, options?: CommonOptions): Promise<RunResult>;
};
