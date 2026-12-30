namespace NetPack.Tests;

using NetPack.Syntax;
using Xunit;

/// <summary>
/// The parser tells what a module does not contain, so that the passes looking for it can be
/// left out. Being wrong about it would leave code untouched that no engine understands.
/// </summary>
public class SkippedPassTests
{
    private static NetPack.Syntax.Ast.SourceFile Parse(string code, string fileName = "a.tsx")
        => Parser.ParseModule(code, fileName, ParserOptions.ForFile(fileName));

    [Theory]
    [InlineData("/** @param {string} a */ function f(a) { return 'a@b.c' + a; }")]
    [InlineData("const accessor = { accessor: 1 }; class A { accessor = 2; }")]
    public void What_only_looks_like_a_decorator_is_none(string code)
        => Assert.False(Parse(code).MayHaveDecorators);

    [Theory]
    [InlineData("@a class A {}")]
    [InlineData("export default @a class {}")]
    [InlineData("const f = () => { return class { @a b() {} }; };")]
    [InlineData("class A { constructor(@a b) {} }")]
    [InlineData("class A { static accessor b = 1; }")]
    [InlineData("const f = (a = class { @b c = 1; }) => a;")]
    [InlineData("const a = <A b={class { accessor c = 1; }} />;")]
    public void Decorators_and_accessors_are_found_anywhere(string code)
        => Assert.True(Parse(code).MayHaveDecorators);

    [Theory]
    [InlineData("const a = b < c / d;", false)]
    [InlineData("const f = <T,>(a: T) => a;", false)]
    [InlineData("const a = <A />;", true)]
    [InlineData("const a = () => [<></>];", true)]
    [InlineData("const f = (a = <b>c</b>) => a;", true)]
    [InlineData("const a = `${<A />}`;", true)]
    public void Jsx_is_found_anywhere(string code, bool expected)
        => Assert.Equal(expected, Parse(code).MayHaveJsx);
}
