// The part of SystemJS that the output of netpack makes use of, i.e. enough of it to run
// a bundle: node system-loader.cjs <file>
const fs = require('fs');
const path = require('path');
const { pathToFileURL, fileURLToPath } = require('url');
const vm = require('vm');

const modules = new Map();
let registered;

globalThis.System = {
  register(deps, declare) {
    registered = { deps, declare };
  },
};

async function load(id, parent) {
  if (!/^(\.|\/|file:)/.test(id)) {
    return await import(id);
  }

  const url = parent ? new URL(id, parent).href : id;

  if (!modules.has(url)) {
    modules.set(url, instantiate(url));
  }

  const module = await modules.get(url);
  await module.done;
  return module.exports;
}

async function instantiate(url) {
  const file = fileURLToPath(url);
  registered = undefined;
  vm.runInThisContext(fs.readFileSync(file, 'utf8'), { filename: file });

  if (!registered) {
    throw new Error(`${file} did not register`);
  }

  const { deps, declare } = registered;
  const exports = Object.create(null);
  Object.defineProperty(exports, Symbol.toStringTag, { value: 'Module' });

  const { setters, execute } = declare(
    (name, value) => {
      if (typeof name === 'object') {
        for (const key in name) {
          exports[key] = name[key];
        }
        return name;
      }

      return (exports[name] = value);
    },
    { meta: { url }, import: (id) => load(id, url) },
  );

  if (setters.length !== deps.length) {
    throw new Error('There has to be a setter for each dependency');
  }

  for (let i = 0; i < deps.length; i++) {
    setters[i](await load(deps[i], url));
  }

  return { exports, done: (async () => execute())() };
}

load(pathToFileURL(path.resolve(process.argv[2])).href).catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
