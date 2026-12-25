/**
 * A dependency-free `buffer` implementation for the browser, for use via
 * `--alias buffer=netpack/browser/buffer.cjs` or the bundled `node-polyfills` preset.
 * As in Node, a `Buffer` is a `Uint8Array` with further methods.
 */

const kMaxLength = 0x7fffffff;
const encoder = new TextEncoder();
const decoder = new TextDecoder("utf-8", { ignoreBOM: true });

// -- encodings -----------------------------------------------------------------

const aliases = {
  utf8: "utf8",
  "utf-8": "utf8",
  hex: "hex",
  base64: "base64",
  base64url: "base64url",
  ascii: "ascii",
  latin1: "latin1",
  binary: "latin1",
  ucs2: "utf16le",
  "ucs-2": "utf16le",
  utf16le: "utf16le",
  "utf-16le": "utf16le",
};

function getEncoding(encoding) {
  if (encoding === undefined || encoding === null || encoding === "") return "utf8";
  const known = Object.prototype.hasOwnProperty.call(aliases, String(encoding).toLowerCase()) && aliases[String(encoding).toLowerCase()];
  if (!known) throw new TypeError("Unknown encoding: " + encoding);
  return known;
}

// Not too many arguments at once.
function toBinary(bytes, mask) {
  let text = "";
  for (let i = 0; i < bytes.length; i += 8192) {
    const part = bytes.subarray(i, i + 8192);
    text += String.fromCharCode.apply(null, mask === 255 ? part : part.map((m) => m & mask));
  }
  return text;
}

function encode(text, encoding) {
  switch (encoding) {
    case "utf8":
      return encoder.encode(text);
    case "hex": {
      const bytes = [];
      for (let i = 0; i + 1 < text.length; i += 2) {
        const pair = text.slice(i, i + 2);
        // Everything behind the first mistake is ignored.
        if (!/^[0-9a-f]{2}$/i.test(pair)) break;
        bytes.push(parseInt(pair, 16));
      }
      return Uint8Array.from(bytes);
    }
    case "base64":
    case "base64url": {
      const end = text.indexOf("=");
      let clean = (end < 0 ? text : text.slice(0, end)).replace(/-/g, "+").replace(/_/g, "/").replace(/[^A-Za-z0-9+/]/g, "");
      if (clean.length % 4 === 1) clean = clean.slice(0, -1);
      const binary = atob(clean);
      const bytes = new Uint8Array(binary.length);
      for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
      return bytes;
    }
    case "utf16le": {
      const bytes = new Uint8Array(text.length * 2);
      for (let i = 0; i < text.length; i++) {
        const code = text.charCodeAt(i);
        bytes[2 * i] = code;
        bytes[2 * i + 1] = code >> 8;
      }
      return bytes;
    }
    default: {
      const bytes = new Uint8Array(text.length);
      for (let i = 0; i < text.length; i++) bytes[i] = text.charCodeAt(i);
      return bytes;
    }
  }
}

function decode(bytes, encoding) {
  switch (encoding) {
    case "utf8":
      return decoder.decode(bytes);
    case "hex": {
      let text = "";
      for (let i = 0; i < bytes.length; i++) text += (bytes[i] < 16 ? "0" : "") + bytes[i].toString(16);
      return text;
    }
    case "base64":
      return btoa(toBinary(bytes, 255));
    case "base64url":
      return btoa(toBinary(bytes, 255)).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
    case "utf16le": {
      let text = "";
      for (let i = 0; i + 1 < bytes.length; i += 2) text += String.fromCharCode(bytes[i] | (bytes[i + 1] << 8));
      return text;
    }
    default:
      return toBinary(bytes, encoding === "ascii" ? 127 : 255);
  }
}

// -- creation ------------------------------------------------------------------

const asBuffer = (bytes) => Object.setPrototypeOf(bytes, Buffer.prototype);

const isArrayBuffer = (value) => value instanceof ArrayBuffer || /^\[object (Shared)?ArrayBuffer\]$/.test(Object.prototype.toString.call(value));

function checkSize(size) {
  if (typeof size !== "number") throw new TypeError('The "size" argument must be of type number. Received ' + typeof size);
  if (!(size >= 0 && size <= kMaxLength)) throw new RangeError('The value "' + size + '" is invalid for option "size"');
}

// Deprecated as a constructor, but there are still packages that use it as one.
function Buffer(value, encodingOrOffset, length) {
  return typeof value === "number" ? Buffer.alloc(value) : Buffer.from(value, encodingOrOffset, length);
}

Object.setPrototypeOf(Buffer, Uint8Array);
Buffer.prototype = Object.create(Uint8Array.prototype, { constructor: { value: Buffer, configurable: true, writable: true } });

Buffer.poolSize = 8192;

Buffer.from = function (value, encodingOrOffset, length) {
  if (typeof value === "string") return asBuffer(encode(value, getEncoding(encodingOrOffset)));
  if (value !== null && typeof value === "object") {
    if (isArrayBuffer(value)) return asBuffer(new Uint8Array(value, encodingOrOffset, length));
    if (ArrayBuffer.isView(value) && !(value instanceof DataView)) return asBuffer(Uint8Array.from(value));
    const primitive = value.valueOf && value.valueOf();
    if (primitive !== undefined && primitive !== null && primitive !== value) return Buffer.from(primitive, encodingOrOffset, length);
    if (value.type === "Buffer" && Array.isArray(value.data)) return asBuffer(Uint8Array.from(value.data));
    if (typeof value.length === "number") return asBuffer(Uint8Array.from(Array.from(value)));
    if (typeof value[Symbol.toPrimitive] === "function") return Buffer.from(value[Symbol.toPrimitive]("string"), encodingOrOffset, length);
  }
  throw new TypeError("The first argument must be of type string or an instance of Buffer, ArrayBuffer, or Array or an Array-like Object. Received " + (value === null ? "null" : "type " + typeof value));
};

Buffer.alloc = function (size, fill, encoding) {
  checkSize(size);
  const buffer = asBuffer(new Uint8Array(size));
  return fill === undefined || size === 0 ? buffer : buffer.fill(fill, encoding);
};

Buffer.allocUnsafe = Buffer.allocUnsafeSlow = function (size) {
  checkSize(size);
  return asBuffer(new Uint8Array(size));
};

Buffer.of = (...items) => asBuffer(Uint8Array.of(...items));
Buffer.isBuffer = (value) => value instanceof Buffer;
Buffer.isEncoding = (encoding) => typeof encoding === "string" && Object.prototype.hasOwnProperty.call(aliases, encoding.toLowerCase());

Buffer.byteLength = function (value, encoding) {
  if (typeof value !== "string") {
    if (ArrayBuffer.isView(value) || isArrayBuffer(value)) return value.byteLength;
    throw new TypeError('The "string" argument must be of type string or an instance of Buffer or ArrayBuffer.');
  }
  return encode(value, Buffer.isEncoding(encoding) ? getEncoding(encoding) : "utf8").length;
};

Buffer.compare = function (a, b) {
  if (!(a instanceof Uint8Array) || !(b instanceof Uint8Array)) throw new TypeError("The arguments must be instances of Buffer or Uint8Array.");
  const length = Math.min(a.length, b.length);
  for (let i = 0; i < length; i++) {
    if (a[i] !== b[i]) return a[i] < b[i] ? -1 : 1;
  }
  return Math.sign(a.length - b.length);
};

Buffer.concat = function (list, length) {
  if (!Array.isArray(list)) throw new TypeError('The "list" argument must be an instance of Array.');
  const total = length === undefined ? list.reduce((sum, m) => sum + m.length, 0) : length;
  const result = Buffer.alloc(total);
  let offset = 0;
  for (const item of list) {
    if (!(item instanceof Uint8Array)) throw new TypeError('The "list" argument must only contain instances of Buffer or Uint8Array.');
    if (offset >= total) break;
    result.set(item.subarray(0, total - offset), offset);
    offset += item.length;
  }
  return result;
};

// -- methods -------------------------------------------------------------------

function toIndex(value, length, fallback) {
  if (value === undefined) return fallback;
  value = Math.trunc(value) || 0;
  return value < 0 ? Math.max(value + length, 0) : Math.min(value, length);
}

const clamp = (value, length, fallback) => (value === undefined ? fallback : Math.min(Math.max(Math.trunc(value) || 0, 0), length));

function toBytes(value, encoding) {
  if (typeof value === "string") return encode(value, getEncoding(encoding));
  if (typeof value === "number" || typeof value === "boolean") return Uint8Array.of(value);
  if (value instanceof Uint8Array) return value;
  throw new TypeError('The "value" argument must be one of type number, string, Buffer, or Uint8Array.');
}

function find(buffer, value, offset, encoding, isLast) {
  if (typeof offset === "string") {
    encoding = offset;
    offset = undefined;
  }
  const needle = toBytes(value, encoding);
  const { length } = buffer;
  offset = offset === undefined || Number.isNaN(+offset) ? (isLast ? length : 0) : Math.trunc(+offset);
  if (offset < 0) offset += length;
  if (offset < 0) {
    if (isLast) return -1;
    offset = 0;
  }
  if (needle.length === 0) return Math.min(offset, length);
  const step = isLast ? -1 : 1;
  for (let i = isLast ? Math.min(offset, length - needle.length) : offset; i >= 0 && i <= length - needle.length; i += step) {
    let n = 0;
    while (n < needle.length && buffer[i + n] === needle[n]) n++;
    if (n === needle.length) return i;
  }
  return -1;
}

function swap(buffer, size) {
  if (buffer.length % size !== 0) throw new RangeError("Buffer size must be a multiple of " + 8 * size + "-bits");
  for (let i = 0; i < buffer.length; i += size) buffer.subarray(i, i + size).reverse();
  return buffer;
}

const methods = {
  toString(encoding, start, end) {
    start = clamp(start, this.length, 0);
    end = clamp(end, this.length, this.length);
    return end <= start ? "" : decode(this.subarray(start, end), getEncoding(encoding));
  },

  toLocaleString(encoding, start, end) {
    return this.toString(encoding, start, end);
  },

  toJSON() {
    return { type: "Buffer", data: Array.from(this) };
  },

  inspect() {
    const text = this.toString("hex", 0, exports.INSPECT_MAX_BYTES).replace(/(.{2})(?=.)/g, "$1 ");
    const more = this.length - exports.INSPECT_MAX_BYTES;
    return "<Buffer " + text + (more > 0 ? ` ... ${more} more byte${more > 1 ? "s" : ""}` : "") + ">";
  },

  equals(other) {
    return this === other || Buffer.compare(this, other) === 0;
  },

  compare(target, targetStart = 0, targetEnd = target.length, start = 0, end = this.length) {
    return Buffer.compare(Uint8Array.prototype.subarray.call(this, start, end), target.subarray(targetStart, targetEnd));
  },

  indexOf(value, offset, encoding) {
    return find(this, value, offset, encoding, false);
  },

  lastIndexOf(value, offset, encoding) {
    return find(this, value, offset, encoding, true);
  },

  includes(value, offset, encoding) {
    return find(this, value, offset, encoding, false) !== -1;
  },

  // Unlike the one of an array it does not copy anything.
  slice(start, end) {
    return this.subarray(start, end);
  },

  subarray(start, end) {
    start = toIndex(start, this.length, 0);
    end = toIndex(end, this.length, this.length);
    return asBuffer(new Uint8Array(this.buffer, this.byteOffset + start, Math.max(end - start, 0)));
  },

  copy(target, targetStart = 0, start = 0, end = this.length) {
    const count = Math.max(Math.min(end, this.length) - start, 0);
    const part = Uint8Array.prototype.subarray.call(this, start, start + Math.min(count, Math.max(target.length - targetStart, 0)));
    if (part.length > 0) target.set(part, targetStart);
    return part.length;
  },

  fill(value, start, end, encoding) {
    if (typeof start === "string") {
      encoding = start;
      start = end = undefined;
    } else if (typeof end === "string") {
      encoding = end;
      end = undefined;
    }
    start = clamp(start, this.length, 0);
    end = clamp(end, this.length, this.length);
    const bytes = typeof value === "number" || typeof value === "boolean" ? Uint8Array.of(value) : toBytes(value, encoding);
    if (bytes.length === 0) {
      if (value instanceof Uint8Array || encoding === "hex" || encoding === "base64") throw new TypeError("The argument 'value' is invalid.");
      Uint8Array.prototype.fill.call(this, 0, start, end);
    } else {
      for (let i = start; i < end; i++) this[i] = bytes[(i - start) % bytes.length];
    }
    return this;
  },

  write(text, offset, length, encoding) {
    if (typeof offset === "string") {
      encoding = offset;
      offset = length = undefined;
    } else if (typeof length === "string") {
      encoding = length;
      length = undefined;
    }
    offset = offset === undefined ? 0 : offset;
    if (offset < 0 || offset > this.length) throw new RangeError('The value of "offset" is out of range.');
    encoding = getEncoding(encoding);
    const bytes = encode(String(text), encoding);
    let count = Math.min(bytes.length, this.length - offset, length === undefined ? Infinity : length);
    // Characters are not split.
    if (encoding === "utf8") while (count > 0 && count < bytes.length && (bytes[count] & 0xc0) === 0x80) count--;
    else if (encoding === "utf16le") count &= ~1;
    this.set(bytes.subarray(0, count), offset);
    return count;
  },

  swap16() {
    return swap(this, 2);
  },

  swap32() {
    return swap(this, 4);
  },

  swap64() {
    return swap(this, 8);
  },
};

// -- numbers -------------------------------------------------------------------

function view(buffer, offset, size) {
  if (typeof offset !== "number") throw new TypeError('The "offset" argument must be of type number.');
  if (!Number.isInteger(offset) || offset < 0 || offset + size > buffer.length) {
    throw Object.assign(new RangeError('The value of "offset" is out of range. It must be >= 0 and <= ' + (buffer.length - size) + ". Received " + offset), { code: "ERR_OUT_OF_RANGE" });
  }
  return new DataView(buffer.buffer, buffer.byteOffset + offset, size);
}

function checkValue(value, min, max) {
  if (value > max || value < min) {
    throw Object.assign(new RangeError(`The value of "value" is out of range. It must be >= ${min} and <= ${max}. Received ${value}`), { code: "ERR_OUT_OF_RANGE" });
  }
}

const numbers = [
  ["UInt8", "Uint8", 1, 0, 0xff],
  ["Int8", "Int8", 1, -0x80, 0x7f],
  ["UInt16", "Uint16", 2, 0, 0xffff],
  ["Int16", "Int16", 2, -0x8000, 0x7fff],
  ["UInt32", "Uint32", 4, 0, 0xffffffff],
  ["Int32", "Int32", 4, -0x80000000, 0x7fffffff],
  ["Float", "Float32", 4],
  ["Double", "Float64", 8],
  ["BigInt64", "BigInt64", 8, -(BigInt(2) ** BigInt(63)), BigInt(2) ** BigInt(63) - BigInt(1)],
  ["BigUInt64", "BigUint64", 8, BigInt(0), BigInt(2) ** BigInt(64) - BigInt(1)],
];

for (const [name, type, size, min, max] of numbers) {
  for (const order of size === 1 ? [""] : ["LE", "BE"]) {
    const read = function (offset = 0) {
      return view(this, offset, size)["get" + type](0, order === "LE");
    };
    const write = function (value, offset = 0) {
      if (min !== undefined) checkValue(value, min, max);
      view(this, offset, size)["set" + type](0, value, order === "LE");
      return offset + size;
    };
    // There is `readUInt8` as well as `readUint8`.
    for (const alias of new Set([name, name.replace("UInt", "Uint")])) {
      methods["read" + alias + order] = read;
      methods["write" + alias + order] = write;
    }
  }
}

function checkSizeOf(byteLength) {
  if (!(byteLength >= 1 && byteLength <= 6)) throw new RangeError('The value of "byteLength" is out of range. It must be >= 1 and <= 6. Received ' + byteLength);
}

for (const order of ["LE", "BE"]) {
  const readUnsigned = function (offset, byteLength) {
    checkSizeOf(byteLength);
    const source = view(this, offset, byteLength);
    let value = 0;
    for (let i = 0; i < byteLength; i++) value = value * 256 + source.getUint8(order === "BE" ? i : byteLength - 1 - i);
    return value;
  };
  const readSigned = function (offset, byteLength) {
    const value = readUnsigned.call(this, offset, byteLength);
    return value >= 2 ** (8 * byteLength - 1) ? value - 2 ** (8 * byteLength) : value;
  };
  const write = (isSigned) =>
    function (value, offset, byteLength) {
      checkSizeOf(byteLength);
      const limit = 2 ** (8 * byteLength - (isSigned ? 1 : 0));
      checkValue(value, isSigned ? -limit : 0, limit - 1);
      const target = view(this, offset, byteLength);
      let rest = value < 0 ? Math.trunc(value) + 2 ** (8 * byteLength) : Math.trunc(value);
      for (let i = 0; i < byteLength; i++) {
        target.setUint8(order === "BE" ? byteLength - 1 - i : i, rest % 256);
        rest = Math.floor(rest / 256);
      }
      return offset + byteLength;
    };
  methods["readUInt" + order] = methods["readUint" + order] = readUnsigned;
  methods["readInt" + order] = readSigned;
  methods["writeUInt" + order] = methods["writeUint" + order] = write(false);
  methods["writeInt" + order] = write(true);
}

for (const name of Object.keys(methods)) {
  Object.defineProperty(Buffer.prototype, name, { value: methods[name], configurable: true, enumerable: false, writable: true });
}

Object.defineProperty(Buffer.prototype, "parent", { get() { return this.buffer; }, configurable: true });
Object.defineProperty(Buffer.prototype, "offset", { get() { return this.byteOffset; }, configurable: true });
Object.defineProperty(Buffer.prototype, Symbol.for("nodejs.util.inspect.custom"), { value: methods.inspect, configurable: true, writable: true });

exports.Buffer = Buffer;
exports.SlowBuffer = Buffer;
exports.INSPECT_MAX_BYTES = 50;
exports.kMaxLength = kMaxLength;
exports.constants = { MAX_LENGTH: kMaxLength, MAX_STRING_LENGTH: 0x1fffffe8 };
exports.Blob = globalThis.Blob;
exports.File = globalThis.File;
exports.atob = (value) => globalThis.atob(value);
exports.btoa = (value) => globalThis.btoa(value);
