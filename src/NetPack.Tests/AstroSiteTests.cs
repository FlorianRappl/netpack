namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NetPack;
using NetPack.Graph;
using NetPack.Graph.Astro;
using NetPack.Graph.Writers;
using NetPack.Syntax;
using Xunit;

/// <summary>Sites, i.e. where the entry point is a directory with pages.</summary>
public class AstroSiteTests
{
    private const string Layout = "---\nconst { title } = Astro.props;\n---\n<html><head><title>{title}</title></head><body><slot /></body></html>";

    /// <summary>Creates a project whose sources are in a directory <c>src</c>, as usual.</summary>
    private static TestProject Create(params (string Name, string Content)[] files)
        => new([.. files.Select(m => (m.Name.StartsWith('/') ? m.Name[1..] : $"src/{m.Name}", m.Content))]);

    private static Task<IReadOnlyDictionary<string, string>> Build(TestProject project, BundleOptions? options = null)
        => project.Bundle("src/pages", options);

    private static async Task<IReadOnlyList<BuildMessage>> GetMessages(TestProject project)
    {
        using var graph = await Traverse.From(project.PathOf("src/pages"), [], [], quiet: true);
        return graph.Context.Messages;
    }

    [Fact]
    public async Task Each_page_is_a_file()
    {
        using var project = Create(
            ("layouts/Layout.astro", Layout),
            ("pages/index.astro", "---\nimport Layout from '../layouts/Layout.astro';\n---\n<Layout title=\"Home\"><a href=\"/about\">{Astro.url.pathname}</a></Layout>"),
            ("pages/about.astro", "---\nimport Layout from '../layouts/Layout.astro';\n---\n<Layout title=\"About\">{Astro.url.pathname}</Layout>"),
            ("pages/blog/index.astro", "<p>Blog</p>"),
            ("pages/404.astro", "<p>Lost</p>"),
            ("pages/plain.html", "<p>{plain}</p>"),
            ("pages/_draft.astro", "<p>Draft</p>"),
            ("pages/_parts/a.astro", "<p>Part</p>"),
            ("/public/robots.txt", "User-agent: *"),
            ("/public/img/a.txt", "a"));

        var files = await Build(project);

        Assert.Equal(["404.html", "about/index.html", "blog/index.html", "img/a.txt", "index.html", "plain/index.html", "robots.txt"], files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("<!DOCTYPE html><html><head><title>Home</title></head><body><a href=\"/about\">/</a></body></html>", files["index.html"]);
        Assert.Contains("<title>About</title>", files["about/index.html"]);
        Assert.Contains("<body>/about/</body>", files["about/index.html"]);
        Assert.Equal("<!DOCTYPE html><p>Blog</p>", files["blog/index.html"]);
        Assert.Equal("<!DOCTYPE html><p>{plain}</p>", files["plain/index.html"]);
    }

    [Theory]
    [InlineData("src/pages", "index.astro", true)]
    [InlineData("src/pages", "blog/a.astro", true)]
    [InlineData("src/other", "index.astro", true)]
    [InlineData("src/other", "about.astro", false)]
    [InlineData("src/pages", "index.html", false)]
    [InlineData("src/pages/index.astro", "index.astro", false)]
    public void The_entry_point_decides(string entry, string file, bool expected)
    {
        using var project = new TestProject(($"{(entry.EndsWith(".astro") ? "src/pages" : entry)}/{file}", ""));

        Assert.Equal(expected, AstroSite.FindPages([project.PathOf(entry)]) is not null);
    }

    [Fact]
    public async Task A_component_as_the_entry_point_is_a_function()
    {
        using var project = Create(("pages/index.astro", "<p>1</p>"));
        var files = await project.Bundle("src/pages/index.astro");

        Assert.Equal(["index.js"], files.Keys);

        if (await project.Run("import App from './index.js';\nconsole.log(String(await App()));") is { } output)
        {
            Assert.Equal("<p>1</p>", output);
        }
    }

    [Fact]
    public async Task Pages_can_depend_on_data()
    {
        using var project = Create(
            ("pages/index.astro", "<p>1</p>"),
            ("pages/[lang]/[...path].astro", """
                ---
                import type { GetStaticPaths } from "astro";
                export const getStaticPaths = (async () => [
                  { params: { lang: "en", path: "a/b" }, props: { text: "x" } },
                  { params: { lang: "de", path: undefined }, props: { text: "y" } },
                ]) satisfies GetStaticPaths;
                const { lang, path } = Astro.params;
                ---
                <p>{lang} {path} {Astro.props.text} {Astro.url.pathname}</p>
                """),
            ("pages/en/a/b.astro", "<p>more specific</p>"),
            ("pages/list/[page].astro", """
                ---
                export function getStaticPaths({ paginate }) {
                  return paginate([1, 2, 3], { pageSize: 2 });
                }
                const { page } = Astro.props;
                ---
                <p>{page.data.join()} {page.currentPage}/{page.lastPage} {page.url.prev} {page.url.next}</p>
                """));

        var files = await Build(project);

        Assert.Equal(["de/index.html", "en/a/b/index.html", "index.html", "list/1/index.html", "list/2/index.html"], files.Keys.Order(StringComparer.Ordinal));
        Assert.EndsWith("<p>de  y /de/</p>", files["de/index.html"]);
        Assert.EndsWith("<p>more specific</p>", files["en/a/b/index.html"]);
        Assert.EndsWith("<p>1,2 1/2  /list/2/</p>", files["list/1/index.html"]);
        Assert.EndsWith("<p>3 2/2 /list/1/ </p>", files["list/2/index.html"]);
    }

    [Fact]
    public async Task Endpoints_are_files()
    {
        using var project = Create(
            ("pages/index.astro", "<p>1</p>"),
            ("pages/data.json.ts", "import type { APIRoute } from 'astro';\nexport const GET: APIRoute = ({ url }) => new Response(JSON.stringify({ path: url.pathname }));"),
            ("pages/[name].txt.js", "export const getStaticPaths = () => ['a', 'b'].map((name) => ({ params: { name } }));\nexport const GET = async ({ params }) => new Response(params.name);"));

        var files = await Build(project);

        Assert.Equal("""{"path":"/data.json"}""", files["data.json"]);
        Assert.Equal("a", files["a.txt"]);
        Assert.Equal("b", files["b.txt"]);
    }

    [Fact]
    public async Task Styles_and_scripts_are_bundled()
    {
        using var project = Create(
            ("components/Counter.astro", """
                <button>0</button>
                <style lang="css">button { color: red; background: url("./a.png") }</style>
                <script>
                  import { add } from "./add";
                  const button: HTMLElement = document.querySelector("button")!;
                  button.textContent = String(add(1));
                </script>
                """),
            ("components/add.ts", "export const add = (n: number): number => n + 1;"),
            ("components/a.png", "image"),
            ("global.css", "p { margin: 0 }"),
            ("layouts/Layout.astro", $"---\nimport '../global.css';\n{Layout[4..]}"),
            ("pages/index.astro", "---\nimport Layout from '../layouts/Layout.astro';\nimport Counter from '../components/Counter.astro';\n---\n<Layout title=\"a\"><Counter /><Counter /></Layout>"),
            ("pages/deep/other.astro", "---\nimport Layout from '../../layouts/Layout.astro';\n---\n<Layout title=\"b\" />"));

        var files = await Build(project);
        var index = files["index.html"];
        var style = Regex.Match(index, "<link rel=\"stylesheet\" href=\"/([^\"]+)\"></head>").Groups[1].Value;
        var script = Assert.Single(Regex.Matches(index, "<script type=\"module\" src=\"/([^\"]+)\"></script>")).Groups[1].Value;

        Assert.Equal(3, index.Split("<button ").Length);
        Assert.Contains("p {", files[style]);
        Assert.Matches("button\\[data-astro-cid-\\w+\\]", files[style]);
        Assert.Matches("url\\(\"/a\\.\\w+\\.png\"\\)", files[style]);
        Assert.Contains("querySelector", files[script]);
        Assert.DoesNotContain("import", files[script]);
        // The other page does not have the component.
        var other = Regex.Match(files["deep/other/index.html"], "<link rel=\"stylesheet\" href=\"/([^\"]+)\"></head>").Groups[1].Value;
        Assert.NotEqual(style, other);
        Assert.DoesNotContain("button", files[other]);
        Assert.DoesNotContain("<script", files["deep/other/index.html"]);
        Assert.DoesNotContain(files.Values, m => m.Contains("__netpack_"));
    }

    [Fact]
    public async Task Scripts_share_their_modules()
    {
        using var project = Create(
            ("shared.js", "globalThis.log = [...(globalThis.log ?? []), 'shared'];"),
            ("pages/index.astro", "<p>1</p><script>import '../shared.js'; globalThis.log.push('a');</script><script>import '../shared.js'; globalThis.log.push('b');</script>"));

        var files = await Build(project, new BundleOptions { Minify = true, PublicPath = "." });
        var scripts = Regex.Matches(files["index.html"], "<script type=\"module\" src=\"\\./([^\"]+)\">").Select(m => m.Groups[1].Value).ToList();
        var output = await project.Run($"{string.Concat(scripts.Select(m => $"await import('./{m}');\n"))}console.log(globalThis.log.join());");

        Assert.Equal(2, scripts.Count);

        if (output is not null)
        {
            Assert.Equal("shared,a,b", output);
        }
    }

    [Fact]
    public async Task Configuration_is_respected()
    {
        using var project = Create(
            ("/astro.config.ts", """
                import { defineConfig } from "astro/config";
                import { site } from "./site";
                export default defineConfig({
                  site, base: "/docs", publicDir: "static", build: { format: "file" },
                  redirects: { "/old": "/docs/about.html" },
                });
                """),
            ("/site.ts", "export const site: string = 'https://example.com';"),
            ("/static/a.txt", "a"),
            ("pages/index.astro", "<a href={import.meta.env.BASE_URL}>{Astro.site} {Astro.url.href} {import.meta.env.SITE}</a><script>console.log(import.meta.env.BASE_URL)</script>"),
            ("pages/about.astro", "<link rel=\"canonical\" href={new URL(Astro.url.pathname, Astro.site)}>"),
            ("pages/away.astro", "---\nreturn Astro.redirect('/docs');\n---\n"));

        var files = await Build(project);

        Assert.Equal("a", files["a.txt"]);
        Assert.Contains("<a href=\"/docs\">https://example.com/ https://example.com/docs/ https://example.com</a>", files["index.html"]);
        Assert.Contains("src=\"/docs/index.script.js\"", files["index.html"]);
        Assert.Contains("console.log(\"/docs\")", files["index.script.js"]);
        Assert.Contains("href=\"https://example.com/docs/about.html\"", files["about.html"]);
        Assert.Contains("content=\"0;url=/docs/about.html\"", files["old.html"]);
        Assert.Contains("content=\"0;url=/docs\"", files["away.html"]);
    }

    [Fact]
    public async Task Public_path_wins()
    {
        using var project = Create(("pages/index.astro", "<p>1</p><style>p { color: red }</style>"));
        var files = await Build(project, new BundleOptions { PublicPath = "https://cdn.example.com/x", EntryNames = "[name]-[hash]" });

        var name = Assert.Single(files.Keys, m => m.EndsWith(".css"));
        Assert.Matches("^index-\\w+\\.css$", name);
        Assert.Contains($"href=\"https://cdn.example.com/x/{name}\"", files["index.html"]);
    }

    [Fact]
    public async Task Images_have_a_size()
    {
        using var project = Create(
            ("logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 20 10\"><path d=\"M0 0\"/></svg>"),
            ("font.woff2", "font"),
            ("pages/index.astro", """
                ---
                import { Image } from "astro:assets";
                import logo from "../logo.svg";
                import font from "../font.woff2";
                const all = import.meta.glob("../*.svg", { eager: true });
                ---
                <img src={logo.src} width={logo.width} height={logo.height}>
                <Image src={logo} alt="Logo" width={40} class="x" />
                <link rel="preload" href={font}>
                <p>{Object.keys(all).join()}</p>
                """));

        var files = await Build(project);
        var index = files["index.html"];
        var logo = Assert.Single(files.Keys, m => m.EndsWith(".svg"));

        Assert.Contains($"<img src=\"/{logo}\" width=\"20\" height=\"10\">", index);
        Assert.Contains($"<img src=\"/{logo}\" alt=\"Logo\" class=\"x\" width=\"40\" height=\"20\" loading=\"lazy\" decoding=\"async\">", index);
        Assert.Matches("href=\"/font\\.\\w+\\.woff2\"", index);
        Assert.Contains("<p>../logo.svg</p>", index);
    }

    [Fact]
    public async Task White_space_is_reduced()
    {
        using var project = Create(("pages/index.astro", "<p>\n    a   b\n</p>\n\n<pre>\n  a  b\n</pre><textarea>  c  </textarea>"));

        Assert.Equal("<!DOCTYPE html><p>\na b\n</p>\n<pre>\n  a  b\n</pre><textarea>  c  </textarea>", (await Build(project))["index.html"]);
        project.Edit("astro.config.mjs", "export default { compressHTML: false };");
        Assert.Contains("<p>\n    a   b\n</p>\n\n<pre>", (await Build(project))["index.html"]);
    }

    [Theory]
    [InlineData("---\nthrow new Error('broken');\n---\n", "broken", "index.astro")]
    [InlineData("---\nimport A from '../A.astro';\n---\n<A />", "Cannot read properties of undefined (reading 'x') (in src/A.astro)", "index.astro")]
    [InlineData("---\nconst A = undefined;\n---\n<A />", "<A> cannot be rendered", "index.astro")]
    [InlineData("---\nimport { x } from 'astro:actions';\n---\n{x}", "'astro:actions' is not supported", "index.astro")]
    [InlineData("---\nimport A from '../A.astro';\n---\n<A client:sometimes />", "'client:sometimes' is not known", "index.astro")]
    [InlineData("---\nimport A from '../A.astro';\n---\n<A client:load />", "cannot be used with 'client:load'", "index.astro")]
    public async Task Errors_tell_what_is_wrong(string page, string text, string file)
    {
        using var project = Create(("pages/index.astro", page), ("A.astro", "<p>{Astro.props.a.x}</p>"));
        var messages = await GetMessages(project);

        Assert.Contains(messages, m => m.Severity == DiagnosticSeverity.Error && m.Text.Contains(text) && m.FileName?.EndsWith(file) == true);
        await Assert.ThrowsAsync<BuildFailedException>(() => Build(project));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Errors_have_the_file_if_the_project_is_linked(bool hasModules)
    {
        // As on macOS, where the temporary directory is behind a link. Without the modules
        // the pages run in there, otherwise within the project.
        using var project = Create(("pages/index.astro", "---\nimport A from '../A.astro';\n---\n<A />"), ("A.astro", "<p>{Astro.props.a.x}</p>"));
        var link = Path.Combine(project.Root, "link");
        Directory.CreateSymbolicLink(link, project.Source);

        if (hasModules)
        {
            Directory.CreateDirectory(project.PathOf("node_modules"));
        }

        using var graph = await Traverse.From(Path.Combine(link, "src", "pages"), [], [], quiet: true);
        var message = Assert.Single(graph.Context.Messages, m => m.Severity == DiagnosticSeverity.Error);

        Assert.EndsWith("(in src/A.astro)", message.Text);
        Assert.Equal(Path.Combine(link, "src", "pages", "index.astro"), message.FileName);
    }

    [Theory]
    [InlineData("[slug].astro", "<p>1</p>", "getStaticPaths")]
    [InlineData("[slug].astro", "---\nexport const getStaticPaths = () => [{ params: {} }];\n---\n", "'slug'")]
    [InlineData("[slug].astro", "---\nexport const getStaticPaths = () => [{ params: { slug: '../../x' } }];\n---\n", "'slug'")]
    [InlineData("a.mdx", "# a", "MDX")]
    [InlineData("a.js", "export const POST = 1;", "GET")]
    public async Task Pages_that_are_not_possible_are_errors(string name, string content, string text)
    {
        using var project = Create(("pages/index.astro", "<p>1</p>"), ($"pages/{name}", content));

        Assert.Contains(await GetMessages(project), m => m.Severity == DiagnosticSeverity.Error && m.Text.Contains(text) && m.FileName?.EndsWith(name) == true);
    }

    [Fact]
    public async Task Everything_that_is_ignored_leads_to_a_warning()
    {
        using var project = Create(
            ("/astro.config.mjs", "export default { output: 'server', integrations: [{ name: 'custom', hooks: {} }, { name: '@astrojs/react' }], vite: { plugins: [{ name: 'my-plugin' }], define: {}, server: {} }, prefetch: true, experimental: undefined, build: { format: 'directory', assets: 'x' } };"),
            ("pages/index.astro", "---\nimport { ViewTransitions } from 'astro:transitions';\n---\n<ViewTransitions /><p transition:animate=\"slide\">1</p>"),
            ("pages/api.js", "export const prerender = false;\nexport const GET = () => new Response('');"),
            ("pages/cookie.astro", "---\nAstro.cookies.set('a', 'b');\n---\n"),
            ("middleware.ts", "export const onRequest = (_, next) => next();"),
            ("pages/notes.txt", "note"));

        var messages = await GetMessages(project);

        Assert.All(messages, m => Assert.Equal(DiagnosticSeverity.Warning, m.Severity));

        foreach (var text in new[] { "'custom'", "'my-plugin'", "on a server", "View transitions", "'transition:animate'", "'prerender'", "not a page", "'vite.define'", "'prefetch'", "'build.assets'", "Cookies", "middleware" })
        {
            Assert.Single(messages, m => m.Text.Contains(text));
        }

        Assert.Equal(12, messages.Count);
    }

    // Does what is necessary to tell that it has been used.
    private static readonly (string Name, string Content)[] Marked =
    [
        ("/node_modules/marked/package.json", """{"name":"marked","version":"1.0.0","type":"module","exports":"./index.js"}"""),
        ("/node_modules/marked/index.js", "export const marked = { parse: (text) => text.trim().split(/\\n+/).map((m) => m.startsWith('# ') ? `<h1>${m.slice(2)}</h1>` : m.startsWith('![') ? `<img src=\"${/\\((.*)\\)/.exec(m)[1]}\" alt=\"\">` : `<p>${m}</p>`).join('') };"),
    ];

    [Fact]
    public async Task Markdown_can_be_a_page()
    {
        using var project = Create([.. Marked,
            ("a.svg", "<svg width=\"4\" height=\"2\"></svg>"),
            ("Layout.astro", "---\nconst { frontmatter, headings, url } = Astro.props;\n---\n<html><head><title>{frontmatter.title}</title></head><body data-url={url}>{headings.map((m) => <a href={`#${m.slug}`}>{m.text}</a>)}<slot /></body></html>"),
            ("pages/index.astro", """
                ---
                import { Content, frontmatter, getHeadings } from "./notes/first.md";
                const all = await Astro.glob("./notes/*.md");
                ---
                <p>{frontmatter.title} {getHeadings().length} {all.map((m) => m.url).join()}</p><Content />
                """),
            ("pages/notes/first.md", "---\nlayout: ../../Layout.astro\ntitle: \"The: first\"\ntags:\n  - a\n  - b\n---\n\n# Hi `${x}` & you\n\nText\n\n![](../../a.svg)\n"),
            ("pages/plain.md", "Text")]);

        var files = await Build(project);

        Assert.Matches("^<!DOCTYPE html><html><head><title>The: first</title></head><body data-url=\"/notes/first\"><a href=\"#hi-x--you\">Hi `\\$\\{x\\}` &amp; you</a><h1 id=\"hi-x--you\">Hi `\\$\\{x\\}` & you</h1><p>Text</p><img src=\"/a\\.\\w+\\.svg\" width=\"4\" height=\"2\" [^>]*></body></html>$", files["notes/first/index.html"]);
        Assert.Contains("<p>The: first 1 /notes/first</p>", files["index.html"]);
        Assert.Equal("<!DOCTYPE html><p>Text</p>", files["plain/index.html"]);
    }

    [Fact]
    public async Task Markdown_needs_a_package()
    {
        using var project = Create(("pages/index.astro", "<p>1</p>"), ("pages/a.md", "Text"));

        Assert.Contains(await GetMessages(project), m => m.Severity == DiagnosticSeverity.Error && m.Text.Contains("npm install"));
    }

    [Fact]
    public async Task Collections_provide_entries()
    {
        using var project = Create([.. Marked,
            ("content.config.ts", """
                import { defineCollection, reference } from "astro:content";
                import { glob, file } from "astro/loaders";
                const posts = defineCollection({ loader: glob({ pattern: "**/*.md", base: "./src/posts" }) });
                const people = defineCollection({ loader: file("src/people.json") });
                const numbers = defineCollection({ loader: async () => [{ id: "one", value: 1 }, { id: "two", value: 2 }] });
                export const collections = { posts, people, numbers };
                """),
            ("people.json", """[{ "id": "jo", "name": "Jo" }]"""),
            ("posts/b.md", "---\ndraft: true\ntitle: B\n---\n# B"),
            ("posts/Deep Dir/A one.md", "---\ntitle: A\nauthor: jo\n---\n# A\n"),
            ("pages/index.astro", """
                ---
                import { getCollection, getEntry } from "astro:content";
                const all = await getCollection("posts");
                const published = await getCollection("posts", ({ data }) => !data.draft);
                const numbers = await getCollection("numbers");
                ---
                <p>{all.map((m) => m.id).join()} {published.length} {(await getEntry("people", "jo")).data.name} {numbers.map((m) => m.data.value).join()} {String(await getEntry("people", "x"))}</p>
                """),
            ("pages/[...id].astro", """
                ---
                import { getCollection, getEntry, render } from "astro:content";
                export const getStaticPaths = async () => (await getCollection("posts")).map((post) => ({ params: { id: post.id }, props: { post } }));
                const { Content, headings } = await render(Astro.props.post);
                ---
                <title>{Astro.props.post.data.title} {headings[0].slug}</title><Content />
                """)]);

        var files = await Build(project);

        Assert.EndsWith("<p>deep-dir/a-one,b 1 Jo 1,2 undefined</p>", files["index.html"]);
        Assert.EndsWith("<title>A a</title><h1 id=\"a\">A</h1>", files["deep-dir/a-one/index.html"]);

        // New entries belong to it as well.
        using var graph = await Traverse.From(project.PathOf("src/pages"), [], [], quiet: true);
        var index = new SourcePathIndex(graph.Context);
        Assert.True(index.ContainsFile(project.PathOf("src/people.json")));
        Assert.True(index.ContainsFile(project.PathOf("src/posts/b.md")));
        Assert.True(index.ContainsDirectory(project.PathOf("src/posts/Deep Dir")));
    }

    [Fact]
    public async Task Warnings_of_the_rendering_are_messages()
    {
        using var project = Create(
            ("a.png", ""),
            ("pages/index.astro", """
                ---
                import { Picture } from "astro:assets";
                import { getCollection } from "astro:content";
                import a from "../a.png";
                console.log("something of the page itself");
                await getCollection("unknown");
                ---
                <Picture src={a} alt="" formats={["avif"]} />
                """));
        // The smallest one there is, 1 x 1.
        File.WriteAllBytes(project.PathOf("src/a.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));

        Assert.Equal([
            "The collection 'unknown' does not exist.",
            "The image 'src/a.png' cannot be converted to 'avif', so it is not available in this format.",
        ], (await GetMessages(project)).Select(m => m.Text.Replace('\\', '/')).Order(StringComparer.Ordinal));
        Assert.Matches("<picture><img src=\"/a\\.\\w+\\.png\" alt=\"\" width=\"1\" height=\"1\"", (await Build(project))["index.html"]);
    }

    [Fact]
    public async Task Variables_of_styles_reach_the_whole_page()
    {
        using var project = Create(("pages/index.astro", "<html><head></head><body><p>1</p></body></html><style define:vars={{ color: 'red' }}>p { color: var(--color) }</style>"));

        Assert.Contains("<html style=\"--color: red\">", (await Build(project))["index.html"]);
    }

    [Fact]
    public async Task All_sources_are_watched()
    {
        using var project = Create(
            ("/astro.config.mjs", "export default {};"),
            ("A.astro", "<p>1</p>"),
            ("a.js", "export default 1;"),
            ("pages/index.astro", "---\nimport A from '../A.astro';\nimport a from '../a.js';\n---\n<A />{a}"),
            ("pages/deep/a.astro", "<p>1</p>"));
        using var graph = await Traverse.From(project.PathOf("src/pages"), [], [], quiet: true);
        var index = new SourcePathIndex(graph.Context);

        foreach (var file in new[] { "astro.config.mjs", "src/A.astro", "src/a.js", "src/pages/index.astro", "src/pages/deep/a.astro" })
        {
            Assert.True(index.ContainsFile(project.PathOf(file)), file);
        }

        Assert.True(index.ContainsDirectory(project.PathOf("src/pages")));
        Assert.True(index.ContainsDirectory(project.PathOf("src/pages/deep")));
    }

    [Fact]
    public async Task Nothing_is_left_behind()
    {
        using var project = Create(("pages/index.astro", "<p>1</p>"));
        Directory.CreateDirectory(project.PathOf("node_modules"));
        await Build(project);

        Assert.Empty(Directory.GetFileSystemEntries(project.PathOf("node_modules")));
    }

    [Fact]
    public async Task Dev_server_reloads_the_page()
    {
        using var project = Create(("pages/index.astro", "<html><body><p>1</p></body></html>"));
        using var graph = await Traverse.From(project.PathOf("src/pages"), [], [], devServer: true, quiet: true);
        var writer = new MemoryResultWriter(graph.Context);
        await writer.WriteOut(new OutputOptions { IsOptimizing = false, IsReloading = true });
        var html = System.Text.Encoding.UTF8.GetString(writer.GetFile("index.html")!);

        Assert.Matches("<p>1</p><script>.*EventSource.*</script></body></html>$", html);
    }

    [Theory]
    [InlineData("<html lang=\"en\"><head><title>a</title></head><body></body></html>", "<html lang=\"en\"><head><title>a</title>|</head><body></body></html>")]
    [InlineData("<!DOCTYPE html><html data-a='>'><body></body></html>", "<!DOCTYPE html><html data-a='>'>|<body></body></html>")]
    [InlineData("<!-- a --> <!doctype html>\n<header></header>", "<!-- a --> <!doctype html>|\n<header></header>")]
    [InlineData("<p>1</p>", "|<p>1</p>")]
    [InlineData("", "|")]
    public void Styles_are_added_to_the_head(string html, string expected)
        => Assert.Equal(expected, NetPack.Graph.Bundles.PageBundle.InsertInHead(html, "|"));

    [Theory]
    [InlineData("/a b/ü.png", null, null, null)]
    [InlineData("C:\\a\\b.png", 10, 20, "webp")]
    public void Placeholders_keep_the_path(string path, int? width, int? height, string? format)
    {
        var token = new AstroToken(path, width, height, format);

        Assert.Matches("^/__netpack_[0-9a-f]+__$", token.ToString());
        Assert.True(AstroToken.TryParse(token.ToString(), out var result));
        Assert.Equal(token, result);
        Assert.False(AstroToken.TryParse($"{token}x", out _));
        Assert.False(AstroToken.TryParse("./a.png", out _));
        Assert.Equal("<img src=\"x\" srcset=\"x 1x\">", AstroToken.Replace($"<img src=\"{token}\" srcset=\"{token} 1x\">", _ => "x"));
    }

    /// <summary>Components of other frameworks, whose packages are part of the corpus.</summary>
    [Trait("Category", "Corpus")]
    public class Islands
    {
        private const string React = """
            import { useState, type ReactNode } from "react";
            import "./counter.css";
            export default function Counter({ start, children, footer }: { start: Date, children?: ReactNode, footer?: ReactNode }) {
              const [n, setN] = useState(start.getUTCFullYear());
              return <div><button onClick={() => setN(n + 1)}>{n}</button>{children}{footer}</div>;
            }
            """;

        private const string Vue = """
            <script setup lang="ts">
            import { ref } from "vue";
            const props = defineProps<{ start: Date }>();
            const n = ref(props.start.getUTCFullYear());
            </script>
            <template><div><button @click="n++">{{ n }}</button><slot></slot><slot name="footer"></slot></div></template>
            <style>button { color: red }</style>
            """;

        private const string Svelte = """
            <script lang="ts">
              let { start, children, footer }: { start: Date } = $props();
              let n = $state(start.getUTCFullYear());
            </script>
            <div><button onclick={() => n++}>{n}</button>{@render children?.()}{@render footer?.()}</div>
            <style>button { color: red }</style>
            """;

        private const string Solid = """
            import { createSignal } from "solid-js";
            import "./counter.css";
            export default function Counter(props: { start: Date; children?: any; footer?: any }) {
              const [n, setN] = createSignal(props.start.getUTCFullYear());
              return <div><button onClick={() => setN(n() + 1)}>{n()}</button>{props.children}{props.footer}</div>;
            }
            """;

        private static TestProject Create(string package, params (string Name, string Content)[] files)
        {
            Assert.True(Corpus.IsInstalled, "The packages are not installed, run ./corpus.sh");
            return AstroSiteTests.Create([("/package.json", $$$"""{"dependencies":{"{{{package}}}":"*"}}"""), .. files]).WithPackages(Corpus.NodeModules);
        }

        /// <summary>Loads the page and provides what the script prints.</summary>
        private static async Task<string?> Open(TestProject project, string check, bool minify = false)
        {
            // The page is opened from the disk, where a path with a slash is another one.
            await Build(project, new BundleOptions { PublicPath = ".", Minify = minify });
            await File.WriteAllTextAsync(Path.Combine(project.Output, "package.json"), """{"type":"module"}""");
            var file = Path.Combine(project.Output, "__check.js");
            await File.WriteAllTextAsync(file, check);
            return await NodeProcess.RunAsync(Path.Combine(Corpus.Root, "run.mjs"), project.Output, "index.html", file);
        }

        [CorpusTheory]
        [InlineData("react", "react", "tsx", React, false)]
        [InlineData("react", "react", "tsx", React, true)]
        [InlineData("vue", "vue", "vue", Vue, false)]
        [InlineData("vue", "vue", "vue", Vue, true)]
        [InlineData("svelte", "svelte", "svelte", Svelte, false)]
        [InlineData("svelte", "svelte", "svelte", Svelte, true)]
        [InlineData("solid", "solid-js", "tsx", Solid, false)]
        [InlineData("solid", "solid-js", "tsx", Solid, true)]
        public async Task Components_become_interactive(string framework, string package, string extension, string component, bool minify)
        {
            using var project = Create(package, ($"Counter.{extension}", component), ("counter.css", "button { color: red }"), ("pages/index.astro", $$"""
                ---
                import Counter from "../Counter.{{extension}}";
                const start = new Date("2020-01-01");
                ---
                <html><head><title>x</title></head><body>
                <Counter client:load start={start}><p>Child</p><em slot="footer">Foot</em></Counter>
                <Counter client:only="{{framework}}" start={start}><p>Only</p></Counter>
                <Counter start={start}><p>Static</p></Counter>
                </body></html>
                """));
            var output = await Open(project, """
                const all = (selector) => [...document.querySelectorAll(selector)];
                const [button] = all("button");
                const child = document.querySelector("p");
                console.log(all("button").map((m) => m.textContent).join());
                await until(() => all("astro-island button").length === 2 && !document.querySelector("astro-island[ssr]"));
                all("button").forEach((m) => m.click());
                await until(() => button.textContent === "2021");
                await until(() => all("button")[1].textContent === "2021");
                console.log(all("button").map((m) => m.textContent).join(), all("button")[0] === button, document.querySelector("p") === child);
                console.log(all("p").map((m) => m.textContent).join(), all("em").length, document.querySelectorAll("head style").length);
                """, minify);
            var html = File.ReadAllText(Path.Combine(project.Output, "index.html"));

            // The second one is not a part of the page.
            Assert.Matches("^2020,2020(,2020)?\n2021,2021,2020 true true\nChild,Only,Static 1 0$", output);
            Assert.Single(Regex.Matches(html, "<script type=\"module\""));
            Assert.Contains("color:", File.ReadAllText(Path.Combine(project.Output, "index.css")));
        }

        [CorpusFact]
        public async Task Directives_decide_when_it_happens()
        {
            using var project = Create("react",
                ("Name.jsx", "import { useEffect } from 'react';\nexport default ({ name, children }) => { useEffect(() => { globalThis.log.push(name); }, []); return <b>{name}{children}</b>; };"),
                ("pages/index.astro", """
                    ---
                    import Name from "../Name.jsx";
                    ---
                    <script is:inline>
                      globalThis.log = [];
                      globalThis.queries = [];
                      globalThis.matchMedia = window.matchMedia = (query) => ({ matches: false, addEventListener: (_, f) => queries.push([query, f]) });
                      globalThis.observers = [];
                      globalThis.IntersectionObserver = class { constructor(f, o) { observers.push([f, o]); } observe() {} disconnect() {} };
                    </script>
                    <Name client:visible={{ rootMargin: "9px" }} name="visible" />
                    <Name client:media="(min-width: 5px)" name="media" />
                    <Name client:idle name="idle" />
                    <Name client:load name="outer"><Name client:load name="inner" /></Name>
                    """));
            var output = await Open(project, """
                await until(() => log.length === 3);
                console.log(log.filter((m) => m !== "idle").join(), log.includes("idle"));
                queries.forEach(([query, f]) => (console.log(query), f()));
                await until(() => log.length === 4);
                observers.forEach(([f, options]) => (console.log(options.rootMargin), f([{ isIntersecting: false }])));
                observers.forEach(([f]) => f([{ isIntersecting: true }]));
                await until(() => log.length === 5);
                console.log(log.slice(3).join());
                """);

            Assert.Equal("outer,inner true\n(min-width: 5px)\n9px\nmedia,visible", output);
        }

        [CorpusFact]
        public async Task Exports_other_than_the_default_are_possible()
        {
            using var project = Create("react",
                ("parts.jsx", "export const A = () => <b onClick={(e) => { e.target.title = 'a'; }}>A</b>;\nexport const Menu = { Item: () => <i onClick={(e) => { e.target.title = 'i'; }}>I</i> };"),
                ("pages/index.astro", "---\nimport { A as First, Menu } from '../parts.jsx';\nimport * as All from '../parts.jsx';\n---\n<First client:load /><Menu.Item client:load /><All.A client:load />"));
            var output = await Open(project, """
                await until(() => !document.querySelector("astro-island[ssr]"));
                document.querySelectorAll("b, i").forEach((m) => m.click());
                console.log([...document.querySelectorAll("b, i")].map((m) => m.title).join());
                """);

            Assert.Equal("a,i,a", output);
        }

        [CorpusFact]
        public async Task Styles_of_the_browser_only_are_added_by_the_script()
        {
            using var project = Create("react",
                ("a.css", "b { color: red }"),
                ("Only.jsx", "import './a.css';\nexport default () => <b>1</b>;"),
                ("pages/index.astro", "---\nimport Only from '../Only.jsx';\n---\n<Only client:only=\"react\" />"));
            var output = await Open(project, "await until(() => document.querySelector('b'));\nconsole.log(getComputedStyle(document.querySelector('b')).color);");

            Assert.Equal("rgb(255, 0, 0)", output);
        }

        [CorpusTheory]
        [InlineData("<A client:load f={() => 1} />", "'f' of <A> is a function")]
        [InlineData("<A client:only />", "client:only=\"react\"")]
        [InlineData("<A client:only=\"preact\" />", "'preact', which is not installed")]
        [InlineData("<A client:media />", "requires a media query")]
        public async Task Mistakes_are_errors(string markup, string text)
        {
            using var project = Create("react", ("A.jsx", "export default () => <b>1</b>;"), ("pages/index.astro", $"---\nimport A from '../A.jsx';\n---\n{markup}"));

            Assert.Contains(await GetMessages(project), m => m.Severity == DiagnosticSeverity.Error && m.Text.Contains(text));
        }

        [CorpusTheory]
        [InlineData("2020-01-02", "Date 2020 Jo svg 4")]
        [InlineData("soon", "The entry 'a' of the collection 'posts' does not match its schema (src/content/posts/a.json):\n  date: ")]
        public async Task Entries_are_checked_by_a_schema(string date, string expected)
        {
            // This is also how collections were defined before there were loaders.
            using var project = Create("zod",
                ("content/config.ts", """
                    import { defineCollection, reference, z } from "astro:content";
                    export const collections = {
                      posts: defineCollection({ type: "data", schema: ({ image }) => z.object({ date: z.coerce.date(), author: reference("people"), cover: image() }) }),
                      people: defineCollection({ type: "data", schema: z.object({ name: z.string() }) }),
                    };
                    """),
                ("content/posts/a.json", $$"""{ "date": "{{date}}", "author": "jo", "cover": "./a.svg" }"""),
                ("content/posts/a.svg", "<svg width=\"4\" height=\"2\"></svg>"),
                ("content/people/jo.json", """{ "name": "Jo" }"""),
                ("pages/index.astro", """
                    ---
                    import { getEntry } from "astro:content";
                    const { data } = await getEntry("posts", "a");
                    const author = await getEntry(data.author);
                    ---
                    <p>{data.date.constructor.name} {data.date.getUTCFullYear()} {author.data.name} {data.cover.format} {data.cover.width}</p>
                    """));

            if (date == "soon")
            {
                Assert.Contains(await GetMessages(project), m => m.Text.StartsWith(expected));
            }
            else
            {
                Assert.EndsWith($"<p>{expected}</p>", (await Build(project))["index.html"]);
            }
        }

        [CorpusFact]
        public async Task Properties_keep_their_type()
        {
            using var project = Create("react",
                ("Types.jsx", """
                    const show = (value) => value instanceof Date ? `Date ${value.getTime()}` : value instanceof Map ? `Map ${[...value].map(([k, v]) => `${show(k)}=${show(v)}`)}`
                      : value instanceof Set ? `Set ${[...value].map(show)}` : value instanceof URL ? `URL ${value}` : value instanceof RegExp ? `RegExp ${value}` : ArrayBuffer.isView(value) ? `${value.constructor.name} ${value}`
                      : Array.isArray(value) ? `[${value.map(show)}]` : value && typeof value === "object" ? `{${Object.entries(value).map(([k, v]) => `${k}:${show(v)}`)}}` : `${typeof value} ${String(value)}`;
                    export default (props) => <b>{show(props)}</b>;
                    """),
                ("pages/index.astro", """
                    ---
                    import Types from "../Types.jsx";
                    const props = {
                      a: [1, "2", null, undefined, true, -Infinity, 3n], b: { "c-d": [["o", 1]] }, d: new Date(5), m: new Map([["k", new Set([1, new Date(6)])]]),
                      u: new URL("https://example.com/?a=1&b=2"), r: /a"b/gi, t: new Uint8Array([1, 2]), s: "</script>'\"&amp;", __proto__: null,
                    };
                    ---
                    <Types {...props} /><Types client:only="react" {...props} />
                    """));
            var output = await Open(project, "await until(() => document.querySelectorAll('b').length === 2);\nconst [a, b] = [...document.querySelectorAll('b')].map((m) => m.textContent);\nconsole.log(a === b, a);");

            Assert.StartsWith("true {a:[number 1,string 2,object null,undefined undefined,boolean true,number -Infinity,bigint 3],b:{c-d:[[string o,number 1]]},d:Date 5,m:Map string k=Set number 1,Date 6,", output);
        }
    }
}
