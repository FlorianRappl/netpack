#!/usr/bin/env node
/**
 * Bundles data/projects/smoke with a published binary and runs the result, to find
 * out whether the binary works on this platform at all. What the tests cover is the
 * managed code, not what the AOT compiler and the native libraries make of it.
 *
 *   node scripts/smoke.mjs <path to the netpack binary>
 *
 * Used by .github/workflows/ci.yml and publish.yml. Needs nothing but Node.
 */

import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";

if (!process.argv[2]) {
  console.error("Usage: node scripts/smoke.mjs <path to the netpack binary>");
  process.exit(1);
}

const run = promisify(execFile);
const binary = resolve(process.argv[2]);
const root = fileURLToPath(new URL("..", import.meta.url));
const project = join(root, "data", "projects", "smoke");
const readLines = (text) => text.trim().split(/\r?\n/);
const expected = readLines(readFileSync(join(project, "expected.txt"), "utf8"));

// The first bytes of a PNG are its signature and the header with the width.
function readPngWidth(file) {
  const content = readFileSync(file);
  assert.equal(content.toString("latin1", 1, 4), "PNG", `${file} is not a PNG`);
  return content.readUInt32BE(16);
}

function findImage(text, pattern, file) {
  const [, name] = pattern.exec(text) ?? [];
  assert.ok(name, `there is no image in ${file}:\n${text}`);
  return name;
}

function checkPage(directory) {
  const html = readFileSync(join(directory, "index.html"), "utf8");
  const css = readFileSync(join(directory, "style.css"), "utf8");
  assert.match(html, /<script[^>]+main\.js/);
  assert.match(html, /<link[^>]+style\.css/);
  assert.match(css, /--accent:\s*rebeccapurple/);

  // Resized by the native image library.
  assert.equal(readPngWidth(join(directory, findImage(html, /<img[^>]+src="?([^"\s>]+)/, "index.html"))), 48);
  assert.equal(readPngWidth(join(directory, findImage(css, /url\(["']?([^"')]+)/, "style.css"))), 192);
}

const builds = [
  { name: "page", type: "module", args: ["src/index.html"], check: checkPage },
  { name: "page, minified", type: "module", args: ["src/index.html", "--minify"], check: checkPage },
  { name: "script for Node.js", type: "commonjs", args: ["src/main.tsx", "--format", "cjs", "--platform", "node", "--minify"] },
];

async function test({ name, type, args, check }) {
  const directory = mkdtempSync(join(tmpdir(), "netpack-smoke-"));

  try {
    await run(binary, ["bundle", ...args, "--outdir", directory], { cwd: project, timeout: 60_000 });
    check?.(directory);
    writeFileSync(join(directory, "package.json"), JSON.stringify({ type }));
    const { stdout } = await run(process.execPath, [join(directory, "main.js")], { timeout: 60_000 });
    assert.deepEqual(readLines(stdout), expected);
    console.log(`ok - ${name}`);
  } catch (error) {
    process.exitCode = 1;
    console.error(`not ok - ${name}\n${error.message}\n${error.stdout ?? ""}${error.stderr ?? ""}`);
    console.error(`Output: ${readdirSync(directory).join(", ") || "nothing"}`);
  } finally {
    rmSync(directory, { recursive: true, force: true, maxRetries: 10 });
  }
}

async function testVersion() {
  const [, version] = /<VersionPrefix>([^<]+)</.exec(readFileSync(join(root, "src", "Directory.Build.props"), "utf8"));
  const { stdout, stderr } = await run(binary, ["--version"], { timeout: 60_000 });
  const output = (stdout + stderr).trim();
  assert.ok(output.startsWith(`netpack ${version}`), `expected version ${version}, but got "${output}"`);
  console.log(`ok - ${output}`);
}

await testVersion();
await Promise.all(builds.map(test));
