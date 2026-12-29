namespace NetPack.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using Xunit;
using Node = NetPack.Syntax.Ast.Node;

/// <summary>
/// The syntax for older targets. Whatever is lowered has to do the same as before, so programs
/// are run as they are as well as bundled for several targets, and have to print the same.
/// </summary>
public class SyntaxLoweringTests
{
    // Each of them lacks something else.
    private static readonly string[] Targets = ["es2018", "es2020", "es2021", "chrome75", "chrome85", "safari14.1", "safari15"];

    private static async Task HasSameOutput(string source)
    {
        using var project = new TestProject(("main.js", source));
        var original = Path.Combine(project.Root, "original.mjs");
        await File.WriteAllTextAsync(original, source);

        if (await NodeProcess.RunAsync(original) is not { } expected)
        {
            return;
        }

        Assert.NotEmpty(expected);
        Assert.DoesNotContain("EXIT", expected);

        await Task.WhenAll(Targets.SelectMany(m => new[] { (m, false), (m, true) }).Select(async m =>
        {
            var (target, minify) = m;
            var result = await Bundler.BundleAsync(project.PathOf("main.js"), new() { Platform = Platform.Node, Minify = minify, Target = [target] });
            Assert.True(result.Success, string.Join('\n', result.Messages));
            var code = Encoding.UTF8.GetString(result.Outputs["main.js"]);
            var file = Path.Combine(project.Root, $"{target}{minify}.mjs");
            await File.WriteAllTextAsync(file, code);
            Assert.Equal([], NewSyntaxFinder.Find(code, SyntaxTarget.Parse([target])));
            var actual = await NodeProcess.RunAsync(file);
            var differences = expected.Split('\n').Zip(actual!.Split('\n')).Where(m => m.First != m.Second).Take(3).Select(m => $"{m.First}\n  became {m.Second}");
            Assert.True(expected == actual, $"{target}, minify: {minify}\n{string.Join('\n', differences)}\n{actual.Split('\n')[^1]}");
        }));
    }

    [Fact]
    public Task Operators() => HasSameOutput("""
        const log = (...args) => console.log(...args.map(m => typeof m === "bigint" ? `${m}n` : JSON.stringify(m) ?? String(m)));
        const trace = (name, value) => { log("eval", name); return value; };
        const attempt = fn => { try { return fn(); } catch (error) { return error.constructor.name; } };

        // nullish
        for (const value of [null, undefined, 0, "", false, NaN, "x"]) {
          log(value ?? "default", trace("a", value) ?? trace("b", 1));
        }
        log(null ?? undefined ?? trace("c", 0) ?? trace("never", 1), (null || undefined) ?? "z", (null ?? 0) || "y");

        // chains
        const obj = { a: { b: { c: 1 }, f() { return this === obj.a; }, g: null }, n: null, f() { return () => this === obj; } };
        const get = () => trace("get", obj);
        log(obj?.a?.b?.c, obj.n?.b.c.d, obj.x?.[trace("never", 0)].y, get()?.a?.b, get().n?.a(trace("never")));
        log(obj.a?.f(), obj.a.f?.(), obj.a?.f?.(), (obj?.a).f(), (obj.a?.f)(), (obj?.a.f)(), obj.a?.["f"](), get().a["f"]?.());
        log(obj.a.g?.(), obj.a.g?.().x.y, obj.nope?.(trace("never")), obj?.f()(), get().f?.()?.());
        log(attempt(() => (obj.n?.b).c), attempt(() => obj.a?.nope()), attempt(() => (obj.n?.f)()), attempt(() => missing?.x));
        log([..."abc"]?.map(m => obj?.a?.b?.[m]), Math.max?.(...[1, 5, 3], 2));
        const del = { a: { b: 1, c: 2 } };
        log(delete del?.a.b, delete del.x?.y.z, delete (del?.a.c), del);
        class Base { hi() { return this.v; } }
        class Sub extends Base { v = 7; run() { return [super.hi?.(), super.nope?.(), super.hi?.call({ v: 1 })]; } }
        log(new Sub().run());
        var x = "global"; { let x = "local"; log(eval?.("typeof log")); }
        let depth = 0;
        const recurse = n => n?.v ? get()?.a.b.c + recurse({ v: n.v - 1 }) + (get()?.a?.b?.c ?? 0) : 0;
        log(recurse({ v: 3 }));

        // assignments
        const box = { get a() { log("read a"); return this._a; }, set a(v) { log("write a", v); this._a = v; }, list: [0, null, 3] };
        const key = name => trace("key " + name, name);
        log(box.a ??= 1, box.a ??= trace("never", 2), box.a &&= 0, box.a ||= 5);
        const target = () => trace("target", box);
        log(target()[key("b")] ||= trace("value", 4), target()[key("b")] &&= trace("value", 6), target()[key("b")] ??= trace("never", 1), box.b);
        for (let i = 0; i < 3; i++) box.list[i] ||= i + 10;
        log(box.list);
        let v1, v2 = 1, v3 = 0;
        log(v1 ??= 3, v2 &&= 4, v3 ||= 5, v1, v2, v3);
        let fn; fn ??= () => {}; let fn2 = null; fn2 ||= function () {}; log(typeof fn, typeof fn2);
        ({ p: v1 = box?.nope ?? "dflt", ...v2 } = { q: 1 }); log(v1, v2);

        // where intermediate results go
        const inParams = (a, b = get()?.a?.b, c = (() => get()?.a.b.c)()) => [b, c, get()?.a.b.c];
        log(inParams(1));
        function* gen() { const r = (yield 1)?.x ?? (yield 2); log("r", r); yield* [get()?.a.b.c]; }
        const it = gen(); log(it.next(), it.next(null), it.next("late"), it.next());
        async function wait() { return (await Promise.resolve(obj))?.a.b.c + (await Promise.resolve({ y: 1 }))?.y; }
        wait().then(m => log("async", m));
        switch (get()?.a.b.c) { case obj?.a.b.c: log("matched"); }
        for (let i = get()?.a.b.c; i?.toFixed() < 3; i++) log("loop", i);

        // others
        try { throw 1; } catch { log("caught"); }
        try { null.x; } catch { try { throw 2; } catch { log("nested"); } }
        log(1_000_000, 0xff_ff, 0b1010_0001, .000_1, 1_0e1_0, { 1_000: 1 });
        log(/(?<=\$)\d+/.exec("a$42")[0], /(?<year>\d{4})/u.exec("in 2024").groups.year, /a.b/s.test("a\nb"), /\p{L}+/u.exec("1é/")[0], /\/"\\/.source);
        function f() { "use strict"; return [this, get()?.a.b.c]; } log(f());
        """);

    [Fact]
    public Task Fields() => HasSameOutput("""
        const log = (...args) => console.log(...args.map(m => typeof m === "function" ? `[${m.name}]` : JSON.stringify(m) ?? String(m)));
        const trace = (name, value = name) => { log("eval", name); return value; };
        const keys = o => Reflect.ownKeys(o).map(String);

        // order
        class A {
          [trace("k1")] = trace("v1");
          static [trace("k2")] = trace("v2");
          [trace("m1")]() { return "m1"; }
          b;
          "with space" = 1;
          3 = "three";
          static #p = trace("private static");
          static { trace("block"); this.fromBlock = this.k2 + A.k2; var local = 1; }
          static { log(typeof local); }
          [trace("k3")] = trace("v3");
          static [trace("m2")]() {}
          static last = trace("last");
          [trace("k4")] = 4;
        }
        log("defined"); const a = new A(); log(a, keys(a), keys(A), keys(A.prototype), a.m1(), A.fromBlock);
        log(Object.getOwnPropertyDescriptor(a, "b"), Object.getOwnPropertyDescriptor(A, "last"));

        // these define, and do not assign
        class Setter { set x(v) { log("never", v); } set y(v) { log("setter", v); } }
        class Shadow extends Setter { x = 1; constructor() { super(); this.y = 2; } }
        log(new Shadow(), Object.hasOwn(new Shadow(), "x"));
        class Proto { "__proto__" = 1; ["__proto__"] = 2; } log(keys(new Proto()));

        // scopes
        const name = "outer", other = "other";
        class Params { a = name; b = () => [name, this.c]; c = other; constructor(name) { const other = 1; this.d = name + other; } }
        log(new Params("inner"), new Params("x").b());
        class Args { a = typeof name; constructor() { log(arguments.length); } } new Args(1, 2, 3);
        class NewTarget { t = new.target; constructor() { this.u = new.target === NewTarget; } } log(new NewTarget());

        // constructors
        class Base { constructor(...args) { this.args = args; this.seen = keys(this); } hello() { return "hello " + this.x; } static s() { return "static"; } }
        class Implicit extends Base { x = 1; y = super.hello(); z = () => super.hello(); static t = super.s(); }
        log(new Implicit(1, 2), new Implicit().z(), Implicit.t);
        class Late extends Base { x = trace("x"); constructor(a) { log("before"); super(a); log("after", this.x); } } new Late(1);
        class Nested extends Base { x = trace("x"); constructor(a) { if (a) { super("yes"); } else { const s = () => super("no"); s(); } log(this.x, this.args); } } new Nested(1); new Nested(0);
        class Value extends Base { x = 5; constructor(p = super("param")) { log(p === this, p.x); } } new Value();
        class Two extends Implicit { w = this.x + 1; constructor() { const self = super(9); log(self === this); } } log(new Two());
        class Foreign extends (class { constructor(o) { return o; } }) { added = 1; } log(new Foreign({ orig: 1 }));

        // names
        class Names { a = () => {}; b = function () {}; c = class {}; ["d" + 1] = () => {}; e = function own() {}; static f = () => {}; 7 = () => {}; g = class { static name = "mine"; }; }
        const n = new Names(); log(n.a, n.b, n.c, n.d1, n.e, Names.f, n[7], n.g.name);
        const Anon = class { static x = 1; }; const obj = { Prop: class { y = 1; static z = 2; } }; log(Anon.name.length > 0, obj.Prop, new obj.Prop());
        log(class { static x = 1; }.name, (class Own { static self = Own; }).self.name);
        const fns = []; for (let i = 0; i < 3; i++) fns.push(class { static i = i; static get = () => this.i; v = i; }); log(fns.map(m => m.get()), fns.map(m => new m().v));

        // the name of the class within itself
        let Renamed = class Inner { static me = Inner; static make() { return new Inner(); } v = 1; }; const Old = Renamed; Renamed = null; log(Old.make(), Old.me === Old);
        class Rebound { static a = () => Rebound; v = 1; } const First = Rebound; Rebound = null; log(First.a() === First);
        function hoisted() { return new Later().v; } class Later { v = "later"; } log(hoisted());
        class Self { static instance = new Self(); v = 1; static after = Self.instance.v; } log(Self.after);
        class Dispatch { static map = { a: () => this.v }; static v = 3; } log(Dispatch.map.a());

        // where a class is
        switch (1) { case 1: class InCase { v = 1; static w = 2; } log(new InCase(), InCase.w); }
        function* gen() { const C = class extends (yield "heritage") { [yield "key"] = 1; static s = 2; }; log(new C(), C.s); } const it = gen(); log(it.next(), it.next(Base), it.next("k"));
        async function later() { const C = class { [await "k"] = 1; static s = 3; }; log("async", new C(), C.s); class D { static [await "z"] = this.name; } log(D.z.length > 0); } later();
        function Outer() { return class { static o = 1; [this.k] = 2; }; } log(new (Outer.call({ k: "fromThis" }))());
        const Mixin = B => class extends B { mixed = true; }; log(new (Mixin(Mixin(Base)))());
        class Opt { a = trace("o", null)?.b ?? "none"; static b = trace("p", { c: 1 })?.c; [trace("q", null)?.x ?? "dyn"] = 1; m(x = trace("r", null)?.y) { return x; } } log(new Opt(), Opt.b, new Opt().m());
        try { class Bad { static x = null.y; } } catch (e) { log(e.constructor.name); }
        class E extends Error { code = 1; name = "E"; } const e = new E("msg"); log(e.message, e.code, e.name, e instanceof E, String(e));
        class Arr extends Array { extra = 1; } log(Arr.from([1, 2]).length, new Arr(3).extra);
        """);

    [Fact]
    public Task Private_members() => HasSameOutput("""
        const log = (...args) => console.log(...args.map(m => typeof m === "function" ? `[${m.name}]` : typeof m === "bigint" ? `${m}n` : JSON.stringify(m) ?? String(m)));
        const trace = (name, value = name) => { log("eval", name); return value; };
        const attempt = fn => { try { return fn(); } catch (error) { return error.constructor.name; } };

        class A {
          #x = 1; #y; #big = BigInt(5); #o = { p: { q: 1 }, f() { return this === undefined ? "no" : this.p?.q; } }; #fn = function () { return this instanceof A; }; static #count = 0; static #reg = new Map();
          get x() { return this.#x; } set x(v) { this.#x = v; }
          ops() {
            const self = () => trace("self", this);
            log(self().#x += 2, self().#x++, ++self().#x, self().#x--, --this.#x, this.#x **= 3, this.#x <<= 1, this.#x);
            log(this.#big++, ++this.#big, this.#big, this.#big *= BigInt(2));
            log(this.#y ??= trace("set", 0), this.#y ||= 4, this.#y &&= 5, self().#y ??= trace("never"), this.#y);
            log(this.#o.p.q, this.#o?.p?.q, this?.#o.p, self()?.#o?.f(), this.#o.f(), this.#fn(), this.#fn?.(), (this.#fn)(), null?.#x, undefined?.#o.p.q);
            this.#x++; for (let i = 0; i < 2; i++, this.#x++); log(this.#x);
            [this.#x, self().#y = 9] = [10]; log(this.#x, this.#y);
            ({ a: this.#x, b: { c: this.#y }, ...this.#o } = { a: 1, b: { c: 2 }, d: 3 }); log(this.#x, this.#y, this.#o);
            for (this.#x of [7, 8]) log(this.#x); for (this.#y in { k: 1 }) log(this.#y);
            [this.#o.z] = ["member"]; log(this.#o); const _ = this; [_.#x] = [77]; log(this.#x);
            return delete this.#o.z;
          }
          static make() { A.#count++; A.#reg.set("k", A.#count); return [A.#count, A.#reg.get("k"), this.#count]; }
          static is(o) { return #x in o; }
          static both(o) { return #x in o === true && !(#y in {}); }
          static read(o) { return o.#x; } static write(o) { o.#x = 1; } static opt(o) { return o?.#x; }
        }
        const a = new A(); log(a.ops(), a.x, (a.x = 3), a.x, A.make(), A.make());
        log(A.is(a), A.is({}), A.both(a), attempt(() => A.is(1)), attempt(() => A.read({})), attempt(() => A.write({})), attempt(() => A.opt({})), A.opt(null), Reflect.ownKeys(a).length);

        // methods and accessors
        class Base { greet() { return "base " + this.id; } static sg() { return "sbase"; } }
        class M extends Base {
          id = this.#init(1);
          #secret = 5;
          #init(v) { return "id" + v; }
          #m(a, b = this.#secret) { return [a, b, super.greet()]; }
          async #am() { return this.#secret; } *#gm() { yield this.#secret; yield* [1]; } async *#agm() { yield this.#secret; }
          get #acc() { return trace("get", this.#secret); } set #acc(v) { trace("set", v); this.#secret = v; }
          get #ro() { return 1; } set #wo(v) {}
          static #sm(x) { return [x, super.sg(), this === M]; } static get #sa() { return "sa"; } static set #sa(v) { log("sa", v); }
          static #cache = [M.#sm(0), new M().id]; static { log("block", M.#cache, this.#sa, M.#sa = 3); }
          run() {
            log(this.#m(1), this.#m?.(2, 3), this?.#m(4), (this.#m)(5), this.#m.call({ id: "other", __proto__: Base.prototype }, 1, 2), this.#acc, this.#acc = 8, this.#acc += 1, this.#acc++, this.#acc ||= 1);
            log([...this.#gm()], this.#m, this.#am, this.#m === new M().#m, this.#tag`a${1}b`, #m in this, #m in {}, #sm in M, #acc in this);
            log(attempt(() => { this.#ro = 1; }), attempt(() => this.#wo), attempt(() => { this.#m = 1; }), attempt(() => M.prototype.run2.call({})), attempt(() => new this.#m()));
            this.#am().then(m => log("async", m)); (async () => { for await (const m of this.#agm()) log("agm", m); })();
            return M.#sm("s");
          }
          run2() { return this.#m(); }
          #tag(s, v) { return s.join("-") + v + this.#secret; }
        }
        log(new M().run(), Reflect.ownKeys(M.prototype), Reflect.ownKeys(M));

        // nested classes, and names that are the same
        class Outer { #v = "outer"; #only = 1; make() { const outer = this; return new class { #v = "inner"; get() { return [this.#v, outer.#only, #only in outer]; } }().get(); } sub() { return class extends Outer { #v = "sub"; own() { return this.#v; } }; } }
        log(new Outer().make(), new (new Outer().sub())().own());
        const make = tag => class { #t = tag; static is = o => #t in o; }; const K1 = make(1), K2 = make(2); log(K1.is(new K1()), K1.is(new K2()));
        class Stack { #items = []; push(...m) { this.#items.push(...m); return this; } get size() { return this.#items.length; } [Symbol.iterator]() { return this.#items[Symbol.iterator](); } } log([...new Stack().push(1, 2).push(3)], new Stack().size);
        class Twice extends (class { constructor(o) { return o; } }) { #z = 1; static z(o) { return o.#z; } } const o = {}; new Twice(o); log(Twice.z(o), attempt(() => new Twice(o)));
        class Early extends (class { constructor() { this.hook(); } }) { #e = 1; hook() { log(attempt(() => this.#e)); } } new Early();
        class Names { #f = () => {}; f = this.#f; static #g = class {}; static g = this.#g; } log(new Names().f, Names.g);
        const Expr = class { #p = 1; static #q = 2; sum() { return this.#p + Expr.#q; } }; log(new Expr().sum());
        class Chain { #next = null; v; constructor(v, n) { this.v = v; this.#next = n; } third() { return this.#next?.#next?.v; } far() { return this.#next?.#next?.#next?.#next.v; } call() { return this.#next?.call?.(); } } log(new Chain(1, new Chain(2, new Chain(3))).third(), new Chain(1, new Chain(2)).far(), new Chain(1).call());
        """);

    [Theory]
    [InlineData("es2018", false)]
    [InlineData("es2018", true)]
    [InlineData("chrome85", false)]
    [InlineData("esnext", false)]
    public async Task Classes_are_exported_and_shared(string target, bool minify)
    {
        using var project = new TestProject(
            ("main.js", """
                import Default, { Named, count } from "./a.js"; import * as ns from "./a.js"; import Anonymous from "./b.js"; import { Common } from "./c.cjs";
                console.log(new Default().run(), new Named().v, Named.s, count, new Anonymous().get(), new Common().get(), Common.all, Object.keys(ns).sort().join());
                import("./lazy.js").then(({ Lazy }) => console.log(new Lazy().get()));
                """),
            ("a.js", """
                export let count = 0;
                export class Named { v = ++count; static s = new Named().v; }
                export default class Main extends Named { #x = this.v; run() { return [this.#x, Main.name.length > 0]; } }
                """),
            ("b.js", "import { Named } from './a.js'; export default class extends Named { #y = super.toString === Object.prototype.toString; static #z = 1; get() { return this.#y; } }"),
            ("c.cjs", "class Common { #c = require('./d.cjs')?.d ?? 0; static all = []; static { this.all.push('c'); } get() { return this.#c; } } exports.Common = Common;"),
            ("d.cjs", "exports.d = 4;"),
            ("lazy.js", "export class Lazy { #l = 'lazy'; get() { return this.#l; } }"));
        var output = Path.Combine(project.Root, "out");
        await Bundler.WriteToDirectoryAsync(project.PathOf("main.js"), output, new() { Platform = Platform.Node, Minify = minify, Target = [target] });
        await File.WriteAllTextAsync(Path.Combine(output, "package.json"), """{ "type": "module" }""");

        if (await NodeProcess.RunAsync(Path.Combine(output, "main.js")) is { } text)
        {
            Assert.Equal("[ 2, true ] 3 1 3 true 4 [ 'c' ] Named,count,default\nlazy", text);
        }
    }

    [Theory]
    [InlineData("await x;", "main.js:1:1", "\"await\"")]
    [InlineData("\nfor await (const a of b) c(a);", "main.js:2:1", "\"await\"")]
    [InlineData("f(1, 10n);", "main.js:1:6", "BigInt")]
    [InlineData("async function f() { await 1; for await (const x of y); } const g = async () => await f(); class A { async m() { await 1; } }", null, null)]
    public async Task What_has_no_replacement_is_an_error(string code, string? position, string? text)
    {
        using var project = new TestProject(("main.js", code));
        using var graph = await Traverse.From(project.PathOf("main.js"), [], [], quiet: true, target: SyntaxTarget.Parse(["es2019"]));
        Assert.Equal(position is not null, graph.Context.HasErrors);

        if (position is not null)
        {
            var message = Assert.Single(graph.Context.Messages);
            Assert.Contains(text!, message.Text);
            Assert.EndsWith(position, $"{message.FileName}:{message.Line}:{message.Column}");
        }
    }

    [Theory]
    [InlineData("es2022")]
    [InlineData("es2025")]
    [InlineData("esnext")]
    [InlineData("chrome125")]
    [InlineData("ES2022, node22")]
    public void Recent_targets_know_all_classes(string target)
        => Assert.Equal(SyntaxFeatures.None, SyntaxTarget.Parse([target]).Missing & (SyntaxFeatures.ClassFields | SyntaxFeatures.PrivateMembers | SyntaxFeatures.StaticBlocks | SyntaxFeatures.TopLevelAwait));

    [Fact]
    public void All_targets_count()
    {
        var both = SyntaxTarget.Parse(["chrome90", "safari15"]).Missing;
        Assert.Equal(SyntaxTarget.Parse(["chrome90"]).Missing | SyntaxTarget.Parse(["safari15"]).Missing, both);
        Assert.Equal(both, SyntaxTarget.Parse(["chrome90,safari15"]).Missing);
        Assert.Same(SyntaxTarget.Latest, SyntaxTarget.Parse(null));
        Assert.Same(SyntaxTarget.Latest, SyntaxTarget.Parse(["esnext"]));
        Assert.False(SyntaxTarget.Parse(["node16.11.0"]).Missing.HasFlag(SyntaxFeatures.StaticBlocks));
        Assert.True(SyntaxTarget.Parse(["node16.10"]).Missing.HasFlag(SyntaxFeatures.StaticBlocks));
    }

    [Theory]
    [InlineData("es5", "es2018, es2019")]
    [InlineData("es2017", "es2018, es2019")]
    [InlineData("es", "es2018, es2019")]
    [InlineData("chrome", "chrome100")]
    [InlineData("ie11", "firefox, safari")]
    [InlineData("chrome50", "chrome64")]
    [InlineData("es2020,nope1", "nope1")]
    public void Unknown_targets_are_rejected(string target, string hint)
        => Assert.Contains(hint, Assert.Throws<ArgumentException>(() => SyntaxTarget.Parse([target])).Message);

    [Fact]
    public async Task Without_a_target_nothing_changes()
    {
        const string code = "class A { #x = 1; static { a?.b ?? 1_000; } } a ||= new A(); try { } catch { }";
        using var project = new TestProject(("main.js", code));
        var plain = await Bundler.BundleAsync(project.PathOf("main.js"));
        var next = await Bundler.BundleAsync(project.PathOf("main.js"), new() { Target = ["esnext"] });
        Assert.Equal(plain.Outputs["main.js"], next.Outputs["main.js"]);
        Assert.Contains("#x", Encoding.UTF8.GetString(plain.Outputs["main.js"]));
    }

    [Fact]
    public async Task Everything_else_is_lowered_as_well()
    {
        // TypeScript, JSX, decorators with their helpers, CommonJS and plain scripts.
        using var project = new TestProject(
            ("tsconfig.json", """{ "compilerOptions": { "jsx": "react", "jsxFactory": "h" } }"""),
            ("index.html", """<script type="module" src="main.tsx"></script><script src="plain.js"></script>"""),
            ("main.tsx", """
                import common from "./common.cjs"; import data from "./data.json";
                const h = (...a: any[]) => a; const log = (v: any) => (_: any, c: any) => v?.x;
                @log(1) class A { @log(2) accessor b: number = 1; constructor(private readonly q = data?.k ?? 2) { } #m() { return this.q!; } }
                console.log(<div {...common?.props} on={() => common?.x ?? new A()}>{common?.y}</div>);
                """),
            ("common.cjs", "class C { #x = exports?.y; } exports.x ??= new C();"),
            ("plain.js", "window.x ??= 1; class P { #a = 1; b = this.#a; } var p = new P()?.b;"),
            ("data.json", """{ "k": 1 }"""));

        foreach (var minify in new[] { false, true })
        {
            var result = await Bundler.BundleAsync(project.PathOf("index.html"), new() { Minify = minify, Target = ["es2018"] });
            Assert.True(result.Success, string.Join('\n', result.Messages));
            var scripts = result.Outputs.Where(m => m.Key.EndsWith(".js")).Select(m => Encoding.UTF8.GetString(m.Value)).ToList();
            Assert.NotEmpty(scripts);
            Assert.All(scripts, m => Assert.Equal([], NewSyntaxFinder.Find(m, SyntaxTarget.Parse(["es2018"]))));
        }
    }

    [Theory]
    [InlineData("es2018", false)]
    [InlineData("es2019", true)]
    [InlineData("esnext", true)]
    public async Task Separators_in_strings_are_escaped(string target, bool isKept)
    {
        using var project = new TestProject(("main.js", "import d from './d.json'; console.log(d, 'a\u2028b');"), ("d.json", "[\"c\u2029d\"]"));
        var result = await Bundler.BundleAsync(project.PathOf("main.js"), new() { Target = [target] });
        var code = Encoding.UTF8.GetString(result.Outputs["main.js"]);
        Assert.Contains(isKept ? "a\u2028b" : "a\\u2028b", code);
        Assert.Contains(isKept ? "c\u2029d" : "c\\u2029d", code);
    }

    [Fact]
    public async Task References_within_chains_are_still_found()
    {
        using var project = new TestProject(("main.js", """
            navigator?.serviceWorker?.register(new URL("./sw.js", import.meta.url));
            navigator.serviceWorker?.register("./sw.js");
            import("./lazy.js")?.then(m => m?.x);
            """), ("sw.js", "self.x ??= 1;"), ("lazy.js", "export const x = 1;"));
        var result = await Bundler.BundleAsync(project.PathOf("main.js"), new() { Target = ["es2018"] });
        Assert.True(result.Success, string.Join('\n', result.Messages));
        Assert.Equal(3, result.Outputs.Count);
        Assert.All(result.Outputs.Values, m => Assert.Equal([], NewSyntaxFinder.Find(Encoding.UTF8.GetString(m), SyntaxTarget.Parse(["es2018"]))));
    }

    [Fact]
    public async Task Long_chains_do_not_overflow_the_stack()
    {
        var code = $"x = {string.Join(" ?? ", Enumerable.Range(0, 5000).Select(m => $"a{m}"))}; y = a{string.Concat(Enumerable.Repeat("?.b", 5000))}; z = {string.Join(" + ", Enumerable.Repeat("a?.b", 5000))};";
        using var project = new TestProject(("main.js", code));
        var result = await Bundler.BundleAsync(project.PathOf("main.js"), new() { Target = ["es2018"] });
        Assert.DoesNotContain("?.", Encoding.UTF8.GetString(result.Outputs["main.js"]));
    }

    [Fact]
    public async Task Changing_the_target_does_not_reuse_the_previous_build()
    {
        using var project = new TestProject(("main.js", "console.log(a?.b);"));
        var cache = new BuildCache();

        foreach (var (target, isLowered) in new[] { ("esnext", false), ("es2018", true), ("es2020", false), ("es2018", true) })
        {
            using var graph = await Traverse.From(project.PathOf("main.js"), [], [], buildCache: cache, quiet: true, target: SyntaxTarget.Parse([target]));
            var fragment = graph.Context.JsFragments.Values.Single();
            Assert.Equal(isLowered, NewSyntaxFinder.Find(fragment.Ast, SyntaxTarget.Parse(["es2018"])).Length == 0);
        }
    }

    [Fact]
    public async Task Source_maps_lead_to_the_original()
    {
        const string code = "class A {\n  #first = one();\n  second = two();\n}\nconst r = three()?.four(five());\n";
        using var project = new TestProject(("main.js", code + "console.log(new A(), r);"));
        var result = await Bundler.BundleAsync(project.PathOf("main.js"), new() { Target = ["es2018"], SourceMaps = SourceMapMode.Linked });
        var output = Encoding.UTF8.GetString(result.Outputs["main.js"]);
        var map = Encoding.UTF8.GetString(result.Outputs["main.js.map"]);
        var original = code.Split('\n');

        foreach (var name in new[] { "one", "two", "three", "five" })
        {
            var line = Array.FindIndex(original, m => m.Contains($"{name}("));
            Assert.Equal((line, original[line].IndexOf($"{name}(", StringComparison.Ordinal)), FindOriginal(map, output, $"{name}("));
        }
    }

    /// <summary>Follows a source map with a single source from some generated text.</summary>
    private static (int Line, int Column) FindOriginal(string map, string output, string text)
    {
        const string digits = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var before = output[..output.IndexOf(text, StringComparison.Ordinal)];
        var (line, column) = (before.Count(m => m == '\n'), before.Length - before.LastIndexOf('\n') - 1);
        var lines = System.Text.Json.JsonDocument.Parse(map).RootElement.GetProperty("mappings").GetString()!.Split(';');
        var state = new int[5];
        (int, int) result = (-1, -1);

        for (var i = 0; i <= line; i++)
        {
            state[0] = 0;

            foreach (var segment in lines[i].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var (field, value, shift) = (0, 0, 0);

                foreach (var digit in segment.Select(m => digits.IndexOf(m)))
                {
                    value |= (digit & 31) << shift;
                    shift += 5;

                    if ((digit & 32) == 0)
                    {
                        state[field++] += (value & 1) == 1 ? -(value >> 1) : value >> 1;
                        (value, shift) = (0, 0);
                    }
                }

                if (i == line && state[0] <= column)
                {
                    result = (state[2], state[3]);
                }
            }
        }

        return result;
    }

    /// <summary>Lists the syntax in some code that a target does not know.</summary>
    internal sealed class NewSyntaxFinder : AstRewriter
    {
        private readonly System.Collections.Generic.HashSet<SyntaxFeatures> _found = [];

        public static string[] Find(string code, SyntaxTarget target)
        {
            var ast = Parser.ParseModule(code, "main.js", ParserOptions.ForFile("main.js"));
            Assert.Empty(ast.Diagnostics);
            return Find(ast, target);
        }

        public static string[] Find(SourceFile ast, SyntaxTarget target)
        {
            var finder = new NewSyntaxFinder();
            finder.Visit(ast);
            return [.. finder._found.Where(m => (m & target.Missing) != 0).Select(m => m.ToString()).Order()];
        }

        protected override Node VisitLogicalExpression(LogicalExpression node)
        {
            for (Expression left = node; left is LogicalExpression part; left = part.Left)
            {
                if (part.Operator == TokenKind.QuestionQuestion) _found.Add(SyntaxFeatures.NullishCoalescing);
            }

            return base.VisitLogicalExpression(node);
        }

        protected override Node Dispatch(Node node)
        {
            SyntaxFeatures feature = node switch
            {
                MemberExpression { Optional: true } or CallExpression { Optional: true } => SyntaxFeatures.OptionalChaining,
                AssignmentExpression { Operator: TokenKind.QuestionQuestionEquals or TokenKind.BarBarEquals or TokenKind.AmpersandAmpersandEquals } => SyntaxFeatures.LogicalAssignment,
                CatchClause { Param: null } => SyntaxFeatures.OptionalCatchBinding,
                NumericLiteral { Raw: var raw } when raw.Contains('_') => SyntaxFeatures.NumericSeparators,
                BigIntLiteral => SyntaxFeatures.BigInt,
                PropertyDefinition => SyntaxFeatures.ClassFields,
                StaticBlock => SyntaxFeatures.StaticBlocks,
                PrivateIdentifier => SyntaxFeatures.PrivateMembers,
                RegExpLiteral { Raw: var raw } when raw.Contains("(?<=") => SyntaxFeatures.RegExpLookbehind,
                _ => SyntaxFeatures.None,
            };

            if (feature != SyntaxFeatures.None) _found.Add(feature);
            return base.Dispatch(node);
        }
    }
}
