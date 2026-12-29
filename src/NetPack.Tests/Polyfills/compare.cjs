// Evaluates the same expressions with the modules of Node and those for the browser, and
// prints where the results are different: node compare.cjs <directory of the polyfills>
const { join } = require("path");
const directory = process.argv[2];
const names = ["buffer", "util", "events", "path", "querystring"];
const load = (get) => Object.fromEntries(names.map((name) => [name, get(name)]));
// On Windows the default is the other kind of paths.
const theirs = load((name) => (name === "path" ? require("node:path").posix : require("node:" + name)));
const ours = load((name) => require(join(directory, name + ".cjs")));
const show = theirs.util.inspect;

// Node 26 has no SlowBuffer any more, packages may still use it.
const slowBuffer = theirs.buffer.SlowBuffer ? ["buffer.SlowBuffer(2).length"] : [];

const setup = `const { Buffer } = buffer; const B = (...m) => Buffer.from(...m); const E = events;`;
const expressions = String.raw`
B("héllo wörld €😀").toString()
B("héllo wörld €😀").toString("hex")
B("héllo wörld €😀").toString("base64")
B("héllo wörld €😀~~~???").toString("base64url")
B("héllo wörld €😀").toString("latin1")
B("héllo wörld €😀").toString("ascii")
B("héllo wörld €😀").toString("ucs2")
B("héllo wörld €😀").toString("utf8", 1, 7)
B("abc").toString("utf8", -5, 99)
B("abc").toString(undefined, 2, 1)
B("abc").toString("nope")
[..."ÿabc".repeat(5000)].length === B("ÿabc".repeat(5000), "binary").toString("binary").length
B("aGk", "base64").toString()
B("aGk=", "base64").toString()
B("a G\nk=", "base64").toString()
B("_-8", "base64").toString("hex")
B("_-8", "base64url").toString("hex")
B("a", "base64").length
B("0fxx11", "hex").toString("hex")
B("0F1", "hex").toString("hex")
B("ab", "utf16le").toString("hex")
B("\ud800").toString("hex")
B([255, 0x80, 65]).toString()
B([0xef, 0xbb, 0xbf, 65]).toString().length
B([1, 256, -1, 2.7, "5"]).toJSON()
B({ type: "Buffer", data: [1, 2] }).toJSON()
B({ length: 2, 0: 7, 1: 8 }).toJSON()
B(new String("x")).toString()
B(new Uint16Array([1, 500])).toJSON()
B(new Uint8Array([1, 2, 3, 4]).buffer, 1, 2).toJSON()
B(5)
B(null)
B(undefined)
new Buffer("abc").toString()
Buffer("abc").toString()
Buffer(3).toJSON()
Buffer.alloc(5, "ab").toString()
Buffer.alloc(3, 1).toJSON()
Buffer.alloc(4, "YQ==", "base64").toString()
Buffer.alloc(-1)
Buffer.alloc("5")
Buffer.of(1, 2).toJSON()
Buffer.byteLength("€")
Buffer.byteLength("€", "latin1")
Buffer.byteLength("YWI=", "base64")
Buffer.byteLength(new ArrayBuffer(3))
Buffer.concat([B("a"), B("bc"), new Uint8Array([100])]).toString()
Buffer.concat([B("abc"), B("def")], 4).toString()
Buffer.concat([B("a")], 3).toJSON()
Buffer.concat([])  .length
Buffer.concat("a")
Buffer.compare(B("a"), B("b"))
Buffer.compare(B("ab"), B("a"))
Buffer.isBuffer(B("a")) && !Buffer.isBuffer(new Uint8Array(1)) && !Buffer.isBuffer(null)
["utf8", "UTF-8", "hex", "nope", "", 5].map(Buffer.isEncoding)
B("a") instanceof Uint8Array && B("a") instanceof Buffer
B("abc").equals(B("abc"))
B("abc").equals(new Uint8Array([97, 98, 99]))
B("abcdef").compare(B("xbcd"), 1, 3, 1, 3)
B("abcabc").indexOf("c")
B("abcabc").indexOf("c", 3)
B("abcabc").indexOf("c", -2)
B("abcabc").indexOf(B("ca"))
B("abcabc").indexOf(98)
B("abcabc").indexOf("")
B("abcabc").indexOf("x")
B("abcabc").indexOf("6263", "hex")
B("abcabc").lastIndexOf("b")
B("abcabc").lastIndexOf("b", 3)
B("abcabc").lastIndexOf("b", -3)
B("abcabc").includes("ca")
B("abcdef").slice(1, -1).toString()
B("abcdef").slice(-2).toString()
B("abcdef").subarray(4, 2).length
(() => { const b = B("abc"); b.slice(1)[0] = 120; return b.toString(); })()
(() => { const b = Buffer.alloc(4); return [B("abcdef").copy(b, 1, 2), b.toString("hex")]; })()
(() => { const b = B("abcdef"); b.copy(b, 2, 0, 4); return b.toString(); })()
(() => { const b = Buffer.alloc(5); return [b.write("€€"), b.toString("hex")]; })()
(() => { const b = Buffer.alloc(5); return [b.write("abc", 3), b.write("ff", 0, "hex"), b.write("xyz", 1, 1), b.toString("hex")]; })()
(() => { const b = Buffer.alloc(3); return b.write("a", 4); })()
B("abcdef").fill("xy", 1, 4).toString()
B("abcdef").fill(0).toString("hex")
B("abcdef").fill("").toString("hex")
B("abcd").swap16().toString()
B("abcd").swap32().toString()
B("abc").swap16()
B("abc").map((m) => m + 1).toString()
Buffer.isBuffer(B("abc").filter((m) => m > 97))
[...B("ab").entries()]
JSON.stringify(B("ab"))
B("ab") + "c"
B([1, 2, 3, 4, 5, 6, 7, 200]).readUInt8(7)
B([1, 2, 3, 4, 5, 6, 7, 200]).readInt8(7)
B([1, 2, 3, 4, 5, 6, 7, 200]).readUInt16LE()
B([1, 2, 3, 4, 5, 6, 7, 200]).readUint16BE(1)
B([1, 2, 3, 4, 5, 6, 7, 200]).readInt32LE(4)
B([1, 2, 3, 4, 5, 6, 7, 200]).readUInt32BE(4)
B([1, 2, 3, 4, 5, 6, 7, 200]).readBigInt64LE()
B([1, 2, 3, 4, 5, 6, 7, 200]).readBigUInt64LE()
B([1, 2, 3, 4, 5, 6, 7, 200]).readUIntBE(0, 3)
B([1, 2, 3, 4, 5, 6, 7, 200]).readUIntLE(2, 6)
B([1, 2, 3, 4, 5, 6, 7, 200]).readIntLE(5, 3)
B([200, 2, 3, 4, 5, 6]).readIntBE(0, 6)
B([1, 2, 3, 4]).readFloatBE()
B([1, 2, 3, 4, 5, 6, 7, 8]).readDoubleLE()
B([1]).readUInt16LE()
B([1]).readUInt8(1.5)
(() => { const b = Buffer.alloc(8); return [b.writeUInt16BE(500, 1), b.writeInt32LE(-5, 3), b.toString("hex")]; })()
(() => { const b = Buffer.alloc(8); return [b.writeDoubleBE(1.5), b.toString("hex")]; })()
(() => { const b = Buffer.alloc(8); return [b.writeFloatLE(-1.5, 2), b.toString("hex")]; })()
(() => { const b = Buffer.alloc(8); return [b.writeBigInt64BE(-5n), b.toString("hex")]; })()
(() => { const b = Buffer.alloc(8); return [b.writeUIntBE(0x123456, 0, 3), b.writeIntLE(-300, 3, 5), b.toString("hex")]; })()
Buffer.alloc(2).writeUInt8(256)
Buffer.alloc(2).writeInt8(-129)
util.inspect(B("abc"))
util.inspect({ b: B("") })
buffer.kMaxLength > 1000
util.format("%s %d %i %f %j %O %%", "a", "4.5", "4.5", "4.5", { a: 1 }, { b: { c: 1 } })
util.format("%s", null, undefined, 5, "x", { a: 1 })
util.format("a", "b", 3)
util.format("%s %s", "a")
util.format("%x %s", "a")
util.format(1, "2", { a: "3" })
util.format("%c text", "color: red")
util.format("%s %s %s", 5n, Symbol("a"), -0)
util.format("%s", { toString() { return "own"; } })
util.format("%d", "x")
util.format("100%", 1)
util.format("%s", [1, [2]])
util.inspect("it's")
util.inspect('it\'s "both"')
util.inspect("a\nb\\c\u0001")
util.inspect([1, "a", null, undefined, true, 5n, -0, Symbol("x")])
util.inspect({ a: 1, "b-c": 2, [Symbol("d")]: 3 })
util.inspect({ a: { b: { c: { d: 1 } } } })
util.inspect({ a: { b: { c: { d: 1 } } } }, { depth: 0 })
util.inspect({ a: [[[[]]], [[[1]]]] })
util.inspect(new Map([["a", { b: 1 }], [1, 2]]))
util.inspect(new Set([1, "a"]))
util.inspect(new Map())
util.inspect([])
util.inspect({})
util.inspect(Object.create(null))
util.inspect(Object.assign(Object.create(null), { a: 1 }))
util.inspect(new (class Foo { constructor() { this.a = 1; } })())
util.inspect(new (class Foo {})())
util.inspect(class Foo {})
util.inspect(class Foo extends Map {})
util.inspect(function foo() {})
util.inspect(() => {})
util.inspect(async () => {})
util.inspect(Object.assign(function foo() {}, { a: 1 }))
util.inspect(/a/g)
util.inspect(new Date(0))
util.inspect(new Date(NaN))
util.inspect([, 1, , , 2])
util.inspect(Object.assign([1], { a: 2 }))
util.inspect(new Uint8Array([1, 2]))
util.inspect(new Number(5))
util.inspect(new String("abc"))
util.inspect((() => { const a = { b: 1 }; a.self = a; return a; })())
util.inspect({ get a() { return 1; }, set a(b) {}, get c() { return 1; }, set d(e) {} })
util.inspect({ [util.inspect.custom]: () => "own" })
util.inspect(Object.assign(new Error("oops"), { stack: "Error: oops\n    at a", code: "E" }))
util.inspect((function () { return arguments; })(1, 2))
util.inspect(Array.from({ length: 101 }, () => 1), { breakLength: Infinity }).endsWith("... 1 more item ]") || util.inspect(Array.from({ length: 101 }, () => 1)).includes("... 1 more item")
util.isDeepStrictEqual({ a: [1, { b: 2 }] }, { a: [1, { b: 2 }] })
util.isDeepStrictEqual({ a: 1 }, { a: "1" })
util.isDeepStrictEqual({ a: undefined }, {})
util.isDeepStrictEqual([1, 2], [1, 2, 3])
util.isDeepStrictEqual([1], { 0: 1 })
util.isDeepStrictEqual(NaN, NaN) && !util.isDeepStrictEqual(0, -0)
util.isDeepStrictEqual(new Set([{ a: 1 }, 2]), new Set([2, { a: 1 }]))
util.isDeepStrictEqual(new Map([[{ a: 1 }, 2]]), new Map([[{ a: 1 }, 2]]))
util.isDeepStrictEqual(new Map([["a", 2]]), new Map([["a", 3]]))
util.isDeepStrictEqual(new Date(1), new Date(2))
util.isDeepStrictEqual(/a/g, /a/i)
util.isDeepStrictEqual(new Error("a"), new Error("b"))
util.isDeepStrictEqual(new Uint8Array([1]), new Uint8Array([2]))
util.isDeepStrictEqual((() => { const a = {}; a.a = a; return a; })(), (() => { const a = {}; a.a = a; return a; })())
[new Date(), /a/, new Map(), new Set(), new Error(), Promise.resolve(), new Uint8Array(), new ArrayBuffer(1), new DataView(new ArrayBuffer(1)), async () => {}, function* () {}, new Number(1), {}, null].map((m) => Object.keys(util.types).filter((k) => !/External|Proxy|Crypto|KeyObject|Namespace|EventTarget|Float16/.test(k) && util.types[k](m)).sort().join())
util.stripVTControlCharacters("\u001b[31mred\u001b[0m")
util.toUSVString("a\ud800b😀\udc00")
util.promisify((a, cb) => cb(null, a + 1))(1)
util.promisify((cb) => cb(new Error("no")))()
util.promisify(Object.assign(() => {}, { [util.promisify.custom]: () => "own" }))()
new Promise((done) => util.callbackify(async (a) => a + 1)(1, (e, v) => done([e, v])))
new Promise((done) => util.callbackify(async () => { throw new Error("no"); })((e) => done(e.message)))
(() => { function A() {} function C() {} C.prototype.x = 5; util.inherits(A, C); return [new A().x, A.super_ === C, new A().constructor === A]; })()
util.inherits(function () {}, null)
util.deprecate((a) => a + 1, "old")(1)
(() => { const log = []; const e = new E(); e.on("a", (...m) => log.push(m)); e.once("a", () => log.push("once")); e.prependListener("a", () => log.push("first")); const r = [e.emit("a", 1, 2), e.emit("a", 3), e.emit("b")]; return [log, r, e.listenerCount("a"), e.eventNames()]; })()
(() => { function A() { E.call(this); } util.inherits(A, E); const log = []; const a = new A(), b = new A(); a.on("x", () => log.push("a")); b.emit("x"); a.emit("x"); return log; })()
(() => { function A() {} util.inherits(A, E); const log = []; const a = new A(), b = new A(); a.on("x", () => log.push("a")); b.emit("x"); a.emit("x"); return log; })()
(() => { class A extends E {} const a = new A(); let that; a.on("x", function () { that = this; }); a.emit("x"); return that === a && a instanceof E; })()
(() => { const log = []; const o = Object.assign({}, E.prototype); o.on("x", (m) => log.push(m)); o.emit("x", 5); return log; })()
new E().emit("error", new TypeError("bad"))
(() => { const e = new E(), f = () => {}; e.on("a", f).on("a", f).off("a", f); return [e.listenerCount("a"), e.listeners("a").length, e.removeAllListeners().eventNames()]; })()
(() => { const e = new E(), f = () => {}; e.once("a", f); return [e.listeners("a")[0] === f, e.rawListeners("a")[0].listener === f, e.off("a", f).listenerCount("a")]; })()
(() => { const e = new E(), log = []; e.on("newListener", (n) => log.push("+" + n)); e.on("removeListener", (n) => log.push("-" + n)); const f = () => {}; e.on("a", f).off("a", f); return log; })()
(() => { const e = new E(); const p = E.once(e, "a"); e.emit("a", 1, 2); return p; })()
new E().on("a", 5)
new E().getMaxListeners() + new E().setMaxListeners(3).getMaxListeners()
E.EventEmitter === E
path.join("/a", "..", "b", "./c.txt") + path.extname("a.b.c") + path.relative("/a/b", "/a/c")
querystring.stringify({ a: [1, 2], b: "c d" })
querystring.parse("a=1&a=2&b=c+d")
`.trim().split("\n").concat(slowBuffer);

// Node 24 prints { Symbol(a): 1 }, while earlier versions print { [Symbol(a)]: 1 }.
const normalize = (text) => text.replace(/\[(Symbol\([^)]*\))\]:/g, "$1:");

async function run(modules, code) {
  try {
    return normalize(show(await new Function(...names, `${setup} return ${code}`)(...names.map((name) => modules[name])), { depth: 9 }));
  } catch (error) {
    return "throws " + error.name;
  }
}

process.removeAllListeners("warning").on("warning", () => {});
console.warn = () => {};

(async () => {
  let differences = 0;
  for (const code of expressions) {
    const [expected, actual] = [await run(theirs, code), await run(ours, code)];
    if (expected !== actual) {
      differences++;
      console.log(`${code}\n  Node:    ${expected}\n  Browser: ${actual}`);
    }
  }
  console.log(`${expressions.length} expressions, ${differences} differences`);
})();
