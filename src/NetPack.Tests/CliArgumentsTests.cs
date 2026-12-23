namespace NetPack.Tests;

using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NetPack;
using Xunit;

public class CliArgumentsTests
{
    [Theory]
    // An option that is repeated is the same as one with several values.
    [InlineData("bundle a.js --define X=1 --define Y=2", "bundle a.js --define X=1 Y=2")]
    [InlineData("bundle a.js --define X=1 Y=2", "bundle a.js --define X=1 Y=2")]
    [InlineData("bundle a.js --define=X=1 --minify --define=Y=2", "bundle a.js --minify --define X=1 Y=2")]
    [InlineData("bundle a.js --external a --shared b --external c", "bundle a.js --external a c --shared b")]
    // The entry point can be anywhere.
    [InlineData("bundle --minify a.js", "bundle a.js --minify")]
    [InlineData("bundle --outdir dist a.js", "bundle a.js --outdir dist")]
    [InlineData("bundle --outdir=dist a.js", "bundle a.js --outdir=dist")]
    [InlineData("bundle --define X=1 a.js", "bundle a.js --define X=1")]
    [InlineData("bundle --alias a=b a.js --alias c=d", "bundle a.js --alias a=b c=d")]
    // What is on by default can be turned off.
    [InlineData("bundle a.js --no-preload", "bundle a.js --no-preload")]
    [InlineData("bundle a.js --preload false", "bundle a.js --no-preload")]
    [InlineData("bundle a.js --preload=false", "bundle a.js --no-preload")]
    [InlineData("bundle a.js --preload true", "bundle a.js --preload")]
    [InlineData("bundle --preload a.js", "bundle a.js --preload")]
    [InlineData("analyze --audit false a.js", "analyze a.js --no-audit")]
    // Nothing to do.
    [InlineData("bundle", "bundle")]
    [InlineData("--help", "--help")]
    [InlineData("help bundle", "help bundle")]
    [InlineData("bundle --help", "bundle --help")]
    [InlineData("bundle a.js --inline-limit -1", "bundle a.js --inline-limit -1")]
    [InlineData("bundle a.js --unknown x", "bundle a.js --unknown x")]
    [InlineData("bundle --define X=1 --external", "bundle --define X=1 --external")]
    public void Arguments_have_one_form(string args, string expected)
        => Assert.Equal(expected.Split(' '), Arguments.Normalize(args.Split(' ')));

    [Fact]
    public void Values_are_not_taken_apart()
        => Assert.Equal(
            ["bundle", "a.js", "--banner", "/* a = b */", "--define", "A=\"x y\"", "B=a=b"],
            Arguments.Normalize(["bundle", "--banner", "/* a = b */", "--define", "A=\"x y\"", "a.js", "--define", "B=a=b"]));

    [Fact]
    public void Entry_point_is_not_a_part_of_the_list_in_front_of_it()
    {
        var entry = typeof(CliArgumentsTests).Assembly.Location;

        Assert.Equal(["bundle", entry, "--external", "react", "vue"], Arguments.Normalize(["bundle", "--external", "react", "vue", entry]));
        Assert.Equal(["bundle", entry, "--external", "react", "--define", "X=1", "Y=1"], Arguments.Normalize(["bundle", "--external", "react", entry, "--define", "X=1", "Y=1"]));
        // The only value of an option, or one next to a real entry point.
        Assert.Equal(["bundle", "--external", entry], Arguments.Normalize(["bundle", "--external", entry]));
        Assert.Equal(["bundle", "a.js", "--external", "react", entry], Arguments.Normalize(["bundle", "a.js", "--external", "react", entry]));
    }

    [Fact]
    public void Presets_with_several_values_can_be_parsed()
    {
        using var project = new TestProject();
        project.Edit("p.json", """{ "define": { "X": "1", "Y": "2" }, "external": ["a", "b"], "minify": true }""");

        var args = Arguments.Normalize(Assert.Single(PresetArgs.Apply(["bundle", "a.js", "--preset", project.PathOf("p.json"), "--external", "c"])));

        Assert.Equal(["bundle", "a.js", "--minify", "--external", "c", "--define", "X=1", "Y=2"], args);
    }

    /// <summary>The kinds of options are listed by name, which must not get out of sync.</summary>
    [Fact]
    public void All_options_of_the_commands_are_known()
    {
        var found = 0;

        foreach (var file in Directory.GetFiles(Path.Combine(GetSourceFolder(), "..", "NetPack.Cli", "Commands"), "*Command.cs"))
        {
            foreach (Match option in Regex.Matches(File.ReadAllText(file), """\[Option\("([\w-]+)"(.*?)\)\]\s*public (\S+)""", RegexOptions.Singleline))
            {
                var name = option.Groups[1].Value;
                var isSwitch = option.Groups[3].Value == "bool";
                Assert.True(Arguments.Lists.Contains(name) == (option.Groups[3].Value == "IEnumerable<string>"), $"{name} in {file}");
                Assert.True(Arguments.Switches.Contains(name) == isSwitch, $"{name} in {file}");
                Assert.True(Arguments.Defaults.Contains(name) == (isSwitch && option.Groups[2].Value.Contains("Default = true")), $"{name} in {file}");
                found++;
            }
        }

        Assert.True(found > 40);
    }

    private static string GetSourceFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
