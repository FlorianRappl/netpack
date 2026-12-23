/**
 * A dependency-free `util` implementation for the browser, for use via
 * `--alias util=netpack/browser/util.cjs` or the bundled `node-polyfills` preset.
 * `inspect` gives a readable text, which is not always broken into lines as in Node.
 */

const custom = Symbol.for("nodejs.util.inspect.custom");
const promisified = Symbol.for("nodejs.util.promisify.custom");
const tagOf = (value) => Object.prototype.toString.call(value).slice(8, -1);
const isObject = (value) => value !== null && typeof value === "object";

// -- types ---------------------------------------------------------------------

const types = {
  isAnyArrayBuffer: (value) => /^(Shared)?ArrayBuffer$/.test(tagOf(value)),
  isArrayBufferView: (value) => ArrayBuffer.isView(value),
  isAsyncFunction: (value) => tagOf(value) === "AsyncFunction" || tagOf(value) === "AsyncGeneratorFunction",
  isBoxedPrimitive: (value) => isObject(value) && /^(Number|String|Boolean|BigInt|Symbol)$/.test(tagOf(value)),
  isGeneratorFunction: (value) => /GeneratorFunction$/.test(tagOf(value)),
  isGeneratorObject: (value) => tagOf(value) === "Generator",
  isNativeError: (value) => tagOf(value) === "Error" || value instanceof Error,
  isPromise: (value) => tagOf(value) === "Promise",
  isTypedArray: (value) => ArrayBuffer.isView(value) && !(value instanceof DataView),
  isProxy: () => false,
  isExternal: () => false,
};

for (const name of ["ArrayBuffer", "SharedArrayBuffer", "DataView", "Date", "Map", "Set", "WeakMap", "WeakSet", "RegExp"]) {
  types["is" + name] = (value) => tagOf(value) === name;
}

for (const name of ["Uint8Array", "Uint8ClampedArray", "Uint16Array", "Uint32Array", "Int8Array", "Int16Array", "Int32Array", "Float32Array", "Float64Array", "BigInt64Array", "BigUint64Array"]) {
  types["is" + name] = (value) => tagOf(value) === name;
}

types.isMapIterator = (value) => tagOf(value) === "Map Iterator";
types.isSetIterator = (value) => tagOf(value) === "Set Iterator";
types.isArgumentsObject = (value) => tagOf(value) === "Arguments";
types.isNumberObject = (value) => isObject(value) && tagOf(value) === "Number";
types.isStringObject = (value) => isObject(value) && tagOf(value) === "String";
types.isBooleanObject = (value) => isObject(value) && tagOf(value) === "Boolean";
types.isBigIntObject = (value) => isObject(value) && tagOf(value) === "BigInt";
types.isSymbolObject = (value) => isObject(value) && tagOf(value) === "Symbol";

// -- inspect -------------------------------------------------------------------

function quote(text) {
  const mark = !text.includes("'") ? "'" : !text.includes('"') ? '"' : !text.includes("`") && !text.includes("${") ? "`" : "'";
  // eslint-disable-next-line no-control-regex
  const escaped = text.replace(/[\x00-\x1f\x7f\\]/g, (c) => ({ "\n": "\\n", "\t": "\\t", "\r": "\\r", "\b": "\\b", "\f": "\\f", "\v": "\\v", "\\": "\\\\" })[c] || "\\x" + c.charCodeAt(0).toString(16).toUpperCase().padStart(2, "0"));
  return mark + (mark === "'" ? escaped.replace(/'/g, "\\'") : escaped) + mark;
}

function inspectPrimitive(value) {
  switch (typeof value) {
    case "string":
      return quote(value);
    case "number":
      return Object.is(value, -0) ? "-0" : String(value);
    case "bigint":
      return value + "n";
    default:
      return String(value);
  }
}

function constructorOf(value) {
  for (let proto = value; proto; proto = Object.getPrototypeOf(proto)) {
    const own = Object.getOwnPropertyDescriptor(proto, "constructor");
    if (own && typeof own.value === "function" && own.value.name !== "") return own.value.name;
  }
  return null;
}

function inspect(value, options, depth) {
  // The old form has the arguments (value, showHidden, depth, colors).
  options = isObject(options) ? { ...options } : { showHidden: options, depth };
  if (options.depth === undefined) options.depth = inspect.defaultOptions.depth;
  if (options.depth === null) options.depth = Infinity;
  if (options.breakLength === undefined) options.breakLength = inspect.defaultOptions.breakLength;
  if (options.maxArrayLength === undefined) options.maxArrayLength = inspect.defaultOptions.maxArrayLength;
  if (options.maxArrayLength === null) options.maxArrayLength = Infinity;
  options.stylize = (text) => text;
  const circular = new Map();
  return format(value, 0, []);

  function format(value, level, seen) {
    if (!isObject(value) && typeof value !== "function") return inspectPrimitive(value);

    const own = value[custom];
    if (typeof own === "function" && own !== inspect) {
      const result = own.call(value, options.depth - level, options, inspect);
      if (result !== value) return typeof result === "string" ? result : format(result, level, seen);
    }

    if (seen.includes(value)) {
      if (!circular.has(value)) circular.set(value, circular.size + 1);
      return `[Circular *${circular.get(value)}]`;
    }

    const name = constructorOf(value);
    const tag = tagOf(value);
    const isArray = Array.isArray(value) || types.isTypedArray(value);
    const isError = types.isNativeError(value);
    const keys = (options.showHidden ? Reflect.ownKeys(value) : [...Object.keys(value), ...Object.getOwnPropertySymbols(value).filter((m) => Object.prototype.propertyIsEnumerable.call(value, m))]).filter(
      (m) => !(isArray && (m === "length" || (typeof m === "string" && /^\d+$/.test(m)))) && !(isError && ["stack", "message", "name"].includes(m)) && !(types.isStringObject(value) && /^(\d+|length)$/.test(String(m)))
    );
    let prefix = name === null ? `[${tag}: null prototype] ` : name === "Object" ? "" : name + " ";
    let brackets = ["{", "}"];
    let entries = null;

    if (typeof value === "function") {
      const isClass = /^class\b/.test(Function.prototype.toString.call(value));
      const label = isClass ? "class" : tag;
      prefix = `[${label}${value.name ? (isClass ? " " : ": ") + value.name : " (anonymous)"}${isClass && Object.getPrototypeOf(value).name ? " extends " + Object.getPrototypeOf(value).name : ""}]`;
    } else if (isError) {
      prefix = value.stack ? String(value.stack) : `[${Error.prototype.toString.call(value)}]`;
      if ("cause" in value && !keys.includes("cause")) keys.push("cause");
    } else if (tag === "RegExp") {
      prefix = RegExp.prototype.toString.call(value);
    } else if (tag === "Date") {
      prefix = Number.isNaN(value.getTime()) ? "Invalid Date" : value.toISOString();
    } else if (types.isBoxedPrimitive(value)) {
      prefix = `[${tag}: ${inspectPrimitive(value.valueOf())}]`;
    } else if (tag === "Promise" || tag === "WeakMap" || tag === "WeakSet") {
      prefix = `${name} { ${tag === "Promise" ? "?" : "<items unknown>"} }`;
    } else {
      prefix = isArray || tag === "Map" || tag === "Set" ? "" : prefix;
      entries = [];
    }

    if (entries === null && keys.length === 0) return prefix;

    if (level > options.depth) {
      return Array.isArray(value) ? "[Array]" : `[${name === null ? "Object: null prototype" : name}]`;
    }

    const path = [...seen, value];
    entries = [];

    if (tag === "Arguments") {
      prefix = "[Arguments] ";
    } else if (isArray) {
      brackets = ["[", "]"];
      if (name !== "Array") prefix = `${name}(${value.length}) `;
      for (let i = 0; i < Math.min(value.length, options.maxArrayLength); i++) {
        let holes = 0;
        while (i + holes < value.length && !(i + holes in value)) holes++;
        if (holes > 0) {
          entries.push(`<${holes} empty item${holes > 1 ? "s" : ""}>`);
          i += holes - 1;
        } else entries.push(format(value[i], level + 1, path));
      }
      const more = value.length - options.maxArrayLength;
      if (more > 0) entries.push(`... ${more} more item${more > 1 ? "s" : ""}`);
    } else if (tag === "Map") {
      prefix = `${name}(${value.size}) `;
      value.forEach((item, key) => entries.push(`${format(key, level + 1, path)} => ${format(item, level + 1, path)}`));
    } else if (tag === "Set") {
      prefix = `${name}(${value.size}) `;
      value.forEach((item) => entries.push(format(item, level + 1, path)));
    } else if (tag === "ArrayBuffer") {
      entries.push(`byteLength: ${value.byteLength}`);
    } else if (typeof value === "function" || isError || tag === "RegExp" || tag === "Date" || prefix.startsWith("[")) {
      if (!prefix.endsWith(" ")) prefix += " ";
    } else if (tag !== "Object" && tag !== name) {
      prefix += `[${tag}] `;
    }

    for (const key of keys) {
      const descriptor = Object.getOwnPropertyDescriptor(value, key) || { value: value[key], enumerable: false };
      const label = typeof key === "symbol" ? `[${String(key)}]` : /^[A-Za-z_$][\w$]*$/.test(key) ? key : quote(key);
      const text = descriptor.get ? (descriptor.set ? "[Getter/Setter]" : "[Getter]") : descriptor.set ? "[Setter]" : format(descriptor.value, level + 1, path);
      entries.push(`${descriptor.enumerable === false ? `[${typeof key === "symbol" ? String(key) : key}]` : label}: ${text}`);
    }

    if (circular.has(value)) prefix = `<ref *${circular.get(value)}> ${prefix}`;
    if (entries.length === 0) return prefix + brackets.join("");

    const inline = `${prefix}${brackets[0]} ${entries.join(", ")} ${brackets[1]}`;
    if (!inline.includes("\n") && inline.length + 2 * level <= Math.min(options.breakLength, 76)) return inline;
    const indent = "  ".repeat(level);
    return `${prefix}${brackets[0]}\n${entries.map((m) => `${indent}  ${m}`).join(",\n")}\n${indent}${brackets[1]}`;
  }
}

inspect.custom = custom;
inspect.defaultOptions = { depth: 2, breakLength: 80, maxArrayLength: 100 };

function format(template, ...args) {
  if (typeof template !== "string") return [template, ...args].map((m) => (typeof m === "string" ? m : inspect(m))).join(" ");
  if (args.length === 0) return template;

  let used = 0;
  const text = template.replace(/%([sdifjoOc%])/g, (match, kind) => {
    if (kind === "%") return "%";
    if (used >= args.length) return match;
    const value = args[used++];
    switch (kind) {
      case "s":
        if (typeof value === "bigint" || Object.is(value, -0)) return inspectPrimitive(value);
        return isObject(value) && !(typeof value.toString === "function" && value.toString !== Object.prototype.toString && value.toString !== Array.prototype.toString && !(value instanceof Date)) ? inspect(value, { depth: 0 }) : String(value);
      case "d":
        return typeof value === "bigint" ? value + "n" : typeof value === "symbol" || isObject(value) ? "NaN" : inspectPrimitive(Number(value));
      case "i":
        return typeof value === "bigint" ? value + "n" : typeof value === "symbol" || isObject(value) ? "NaN" : inspectPrimitive(parseInt(value));
      case "f":
        return typeof value === "symbol" ? "NaN" : inspectPrimitive(parseFloat(value));
      case "j":
        try {
          return JSON.stringify(value);
        } catch (error) {
          if (error instanceof TypeError) return "[Circular]";
          throw error;
        }
      case "o":
        return inspect(value, { showHidden: true, depth: 4 });
      case "O":
        return inspect(value);
      default:
        return "";
    }
  });
  return [text, ...args.slice(used).map((m) => (typeof m === "string" ? m : inspect(m)))].join(" ");
}

// -- functions -----------------------------------------------------------------

const next = (callback, ...args) => queueMicrotask(() => callback(...args));

function promisify(original) {
  if (typeof original !== "function") throw new TypeError('The "original" argument must be of type function.');
  const known = original[promisified];
  if (known !== undefined) {
    if (typeof known !== "function") throw new TypeError('The "util.promisify.custom" property must be of type function.');
    return Object.defineProperty(known, promisified, { value: known, configurable: true });
  }
  function promise(...args) {
    return new Promise((resolve, reject) => original.call(this, ...args, (error, value) => (error ? reject(error) : resolve(value))));
  }
  Object.setPrototypeOf(promise, Object.getPrototypeOf(original));
  Object.defineProperty(promise, promisified, { value: promise, configurable: true });
  return Object.defineProperties(promise, Object.getOwnPropertyDescriptors(original));
}

promisify.custom = promisified;

function callbackify(original) {
  if (typeof original !== "function") throw new TypeError('The "original" argument must be of type function.');
  return function (...args) {
    const callback = args.pop();
    if (typeof callback !== "function") throw new TypeError("The last argument must be of type function.");
    Reflect.apply(original, this, args).then(
      (value) => next(callback.bind(this), null, value),
      (error) => next(callback.bind(this), error || Object.assign(new Error("Promise was rejected with a falsy value"), { reason: error }))
    );
  };
}

function inherits(target, base) {
  if (typeof target !== "function" || typeof base !== "function" || !base.prototype) throw new TypeError("Both constructors must be functions, and the second one needs a prototype.");
  Object.defineProperty(target, "super_", { value: base, writable: true, configurable: true });
  Object.setPrototypeOf(target.prototype, base.prototype);
}

const warned = new Set();

function deprecate(original, message, code) {
  let isDone = false;
  function deprecated(...args) {
    if (!isDone) {
      isDone = true;
      if (!code || !warned.has(code)) {
        if (code) warned.add(code);
        console.warn(`${code ? `[${code}] ` : ""}DeprecationWarning: ${message}`);
      }
    }
    return new.target ? Reflect.construct(original, args, new.target) : original.apply(this, args);
  }
  Object.setPrototypeOf(deprecated, original);
  if (original.prototype) deprecated.prototype = original.prototype;
  return deprecated;
}

function debuglog() {
  const log = () => {};
  log.enabled = false;
  return log;
}

// -- comparison ----------------------------------------------------------------

function isDeepStrictEqual(a, b) {
  return compare(a, b, []);

  function compare(a, b, seen) {
    if (Object.is(a, b)) return true;
    if (!isObject(a) || !isObject(b)) return false;
    if (Object.getPrototypeOf(a) !== Object.getPrototypeOf(b) || tagOf(a) !== tagOf(b)) return false;
    if (seen.some(([x, y]) => x === a && y === b)) return true;
    seen = [...seen, [a, b]];

    if (types.isDate(a) && !Object.is(a.getTime(), b.getTime())) return false;
    if (types.isRegExp(a) && (String(a) !== String(b) || a.lastIndex !== b.lastIndex)) return false;
    if (types.isBoxedPrimitive(a) && !Object.is(a.valueOf(), b.valueOf())) return false;
    if (types.isNativeError(a) && (a.message !== b.message || a.name !== b.name || !compare(a.cause, b.cause, seen))) return false;
    if (types.isAnyArrayBuffer(a)) return compare(new Uint8Array(a), new Uint8Array(b), seen);
    if (Array.isArray(a) && a.length !== b.length) return false;
    if (types.isPromise(a) || types.isWeakMap(a) || types.isWeakSet(a)) return false;

    if (types.isSet(a) || types.isMap(a)) {
      if (a.size !== b.size) return false;
      const rest = new Set(b.keys());
      for (const key of a.keys()) {
        const match = rest.has(key) ? [key] : isObject(key) ? [...rest].filter((m) => isObject(m) && compare(key, m, seen) && (types.isSet(a) || compare(a.get(key), b.get(m), seen))) : [];
        if (match.length === 0 || (types.isMap(a) && !compare(a.get(key), b.get(match[0]), seen))) return false;
        rest.delete(match[0]);
      }
    }

    const keysOf = (value) => [...Object.keys(value), ...Object.getOwnPropertySymbols(value).filter((m) => Object.prototype.propertyIsEnumerable.call(value, m))];
    const keys = keysOf(a);
    return keys.length === keysOf(b).length && keys.every((key) => Object.prototype.propertyIsEnumerable.call(b, key) && compare(a[key], b[key], seen));
  }
}

module.exports = {
  callbackify,
  debug: debuglog,
  debuglog,
  deprecate,
  format,
  inherits,
  inspect,
  isDeepStrictEqual,
  promisify,
  // eslint-disable-next-line no-control-regex
  stripVTControlCharacters: (text) => String(text).replace(/\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)/g, ""),
  toUSVString: (text) => String(text).replace(/[\ud800-\udbff][\udc00-\udfff]|[\ud800-\udfff]/g, (m) => (m.length === 2 ? m : "\ufffd")),
  TextDecoder: globalThis.TextDecoder,
  TextEncoder: globalThis.TextEncoder,
  types,

  // Removed from Node by now, but older packages still use them.
  _extend: (target, source) => (isObject(source) ? Object.assign(target, source) : target),
  isArray: Array.isArray,
  isBoolean: (value) => typeof value === "boolean",
  isBuffer: (value) => value !== null && value !== undefined && value.constructor !== undefined && typeof value.constructor.isBuffer === "function" && value.constructor.isBuffer(value),
  isDate: types.isDate,
  isError: types.isNativeError,
  isFunction: (value) => typeof value === "function",
  isNull: (value) => value === null,
  isNullOrUndefined: (value) => value === null || value === undefined,
  isNumber: (value) => typeof value === "number",
  isObject,
  isPrimitive: (value) => value === null || (typeof value !== "object" && typeof value !== "function"),
  isRegExp: types.isRegExp,
  isString: (value) => typeof value === "string",
  isSymbol: (value) => typeof value === "symbol",
  isUndefined: (value) => value === undefined,
};
