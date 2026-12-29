// How the properties of an island get from the page to the browser ("netpack:astro/props").
// JSON does not know dates, maps etc., so everything but texts and the like is a pair of its
// type and its value.

const types = {
  o: (value) => Object.fromEntries(Object.entries(value).map(([key, item]) => [key, revive(item)])),
  a: (value) => value.map(revive),
  r: ([source, flags]) => new RegExp(source, flags),
  d: (value) => new Date(value),
  m: (value) => new Map(value.map(([key, item]) => [revive(key), revive(item)])),
  s: (value) => new Set(value.map(revive)),
  b: (value) => BigInt(value),
  u: (value) => new URL(value),
  n: (value) => Number(value),
  8: (value) => new Uint8Array(value),
  16: (value) => new Uint16Array(value),
  32: (value) => new Uint32Array(value),
  _: () => undefined,
};

const revive = (value) => (Array.isArray(value) ? types[value[0]](value[1]) : value);

export const deserialize = (text) => revive(JSON.parse(text));

export function serialize(props, name) {
  const parents = new Set();

  const convert = (value, path) => {
    if (value === undefined) {
      return ["_"];
    }

    if (typeof value === "function" || typeof value === "symbol") {
      throw new Error(`The property '${path}' of <${name}> is a ${typeof value}, which cannot be sent to the browser.`);
    }

    if (typeof value === "bigint") {
      return ["b", String(value)];
    }

    if (typeof value === "number") {
      return Number.isFinite(value) ? value : ["n", String(value)];
    }

    if (typeof value !== "object" || value === null) {
      return value;
    }

    if (parents.has(value)) {
      throw new Error(`The property '${path}' of <${name}> refers to itself, which is not possible for a component in the browser.`);
    }

    parents.add(value);
    const result = convertObject(value, path);
    parents.delete(value);
    return result;
  };

  const convertObject = (value, path) => {
    switch (Object.prototype.toString.call(value)) {
      case "[object Date]":
        return ["d", value.toISOString()];
      case "[object RegExp]":
        return ["r", [value.source, value.flags]];
      case "[object Map]":
        return ["m", Array.from(value, ([key, item]) => [convert(key, path), convert(item, path)])];
      case "[object Set]":
        return ["s", Array.from(value, (item) => convert(item, path))];
      case "[object URL]":
        return ["u", String(value)];
      case "[object Uint8Array]":
        return ["8", Array.from(value)];
      case "[object Uint16Array]":
        return ["16", Array.from(value)];
      case "[object Uint32Array]":
        return ["32", Array.from(value)];
      case "[object Array]":
        return ["a", value.map((item, i) => convert(item, `${path}[${i}]`))];
      default:
        return ["o", Object.fromEntries(Object.entries(value).map(([key, item]) => [key, convert(item, path ? `${path}.${key}` : key)]))];
    }
  };

  return JSON.stringify(convert(props, ""));
}
