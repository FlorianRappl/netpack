namespace NetPack.Tests;

using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xunit;

public class NestedCssTests
{
    [Fact]
    public async Task Nested_rules_in_many_files_can_be_parsed_in_parallel()
    {
        var styles = Enumerable.Range(0, 60).Select(i => ($"s{i}.css", $".a{i} {{ color: red; &:hover {{ color: blue; }} }}")).ToArray();
        using var project = new TestProject([("index.html", string.Concat(styles.Select(m => $"<link rel=\"stylesheet\" href=\"{m.Item1}\">"))), .. styles]);

        for (var i = 0; i < 15; i++)
        {
            var result = await Bundler.BundleAsync(project.PathOf("index.html"));
            Assert.Empty(result.Messages);
            Assert.Equal(60, result.Outputs.Where(m => m.Key.EndsWith(".css")).Sum(m => Encoding.UTF8.GetString(m.Value).Split(":hover").Length - 1));
        }
    }
}
