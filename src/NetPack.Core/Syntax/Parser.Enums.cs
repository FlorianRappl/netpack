namespace NetPack.Syntax;

using System;
using System.Collections.Generic;
using System.Globalization;
using NetPack.Syntax.Ast;

public sealed partial class Parser
{
    /// <summary>
    /// Parses a TypeScript <c>enum</c> and lowers it to a runtime IIFE, mirroring
    /// what <c>tsc</c> emits:
    /// <code>
    /// const Color = (() =&gt; {
    ///     const Color = {};
    ///     Color[Color["Red"] = 0] = "Red";   // numeric members get a reverse map
    ///     Color["Name"] = "value";           // string members are forward-only
    ///     return Color;
    /// })();
    /// </code>
    /// Values that are known at compile time are computed, since the members that
    /// follow count on from them.
    /// </summary>
    private Statement ParseEnum(bool isConst)
    {
        var start = _current.Start;
        if (isConst)
        {
            Advance(); // const
        }
        Expect(TokenKind.EnumKeyword, "'enum'");
        var name = ParseBindingIdentifier();

        var members = new List<EnumMember>();
        Expect(TokenKind.OpenBrace, "'{'");
        while (!Check(TokenKind.CloseBrace) && !Check(TokenKind.EndOfFile))
        {
            string memberName;
            if (Check(TokenKind.StringLiteral))
            {
                memberName = _current.Value ?? string.Empty;
                Advance();
            }
            else
            {
                memberName = CurrentText();
                Advance();
            }

            Expression? initializer = null;
            if (Match(TokenKind.Equals))
            {
                initializer = ParseAssignment();
            }

            members.Add(new EnumMember(memberName, initializer));

            if (!Match(TokenKind.Comma))
            {
                break;
            }
        }
        var end = _current.End;
        Expect(TokenKind.CloseBrace, "'}'");

        return BuildEnum(name.Name, members, start, end);
    }

    private readonly record struct EnumMember(string Name, Expression? Initializer);

    private Statement BuildEnum(string enumName, List<EnumMember> members, int start, int end)
    {
        var body = new List<Statement>();

        // The members seen so far and their value: a double, a string, or null if it is
        // only known at runtime.
        var values = new Dictionary<string, object?>(System.StringComparer.Ordinal);
        object? previous = -1.0;

        foreach (var member in members)
        {
            var value = member.Initializer is null
                ? previous is double last ? last + 1 : null
                : EvaluateEnumValue(member.Initializer, enumName, values);

            var forwardTarget = new MemberExpression(
                new Identifier(enumName),
                new StringLiteral(member.Name, member.Name),
                computed: true, optional: false);

            var expression = value switch
            {
                string text => new StringLiteral(text, text),
                double number when double.IsFinite(number) => MakeNumber(number),
                // Without a value to count on from (an error in TypeScript).
                _ when member.Initializer is null => new UnaryExpression(TokenKind.VoidKeyword, new NumericLiteral("0")),
                _ => QualifyEnumMembers(member.Initializer, enumName, values),
            };

            values[member.Name] = previous = value;
            var assignment = new AssignmentExpression(TokenKind.Equals, forwardTarget, expression);

            // String member: forward mapping only, no reverse.
            // Others: <Enum>[<Enum>["Name"] = value] = "Name";
            body.Add(new ExpressionStatement(value is string
                ? assignment
                : new AssignmentExpression(TokenKind.Equals,
                    new MemberExpression(new Identifier(enumName), assignment, computed: true, optional: false),
                    new StringLiteral(member.Name, member.Name))));
        }

        return BuildMergeable(enumName, body, start, end);
    }

    private static Expression MakeNumber(double value)
    {
        var literal = new NumericLiteral(System.Math.Abs(value).ToString("R", CultureInfo.InvariantCulture));
        return value < 0 ? new UnaryExpression(TokenKind.Minus, literal) : literal;
    }

    /// <summary>
    /// Computes the value of an enum member the way TypeScript does. Returns null for
    /// anything that is not a constant expression, e.g. a function call.
    /// </summary>
    private static object? EvaluateEnumValue(Node? expression, string enumName, Dictionary<string, object?> values)
    {
        if (StackGuard.IsLow)
        {
            return StackGuard.Continue(static m => EvaluateEnumValue(m.expression, m.enumName, m.values), (expression, enumName, values));
        }

        switch (expression)
        {
            case ParenthesizedExpression paren:
                return EvaluateEnumValue(paren.Expression, enumName, values);
            case StringLiteral text:
                return text.Value;
            case NumericLiteral number:
                return TryEvaluateNumber(number.Raw, out var parsed) ? parsed : null;
            case Identifier id:
                return values.GetValueOrDefault(id.Name);
            case MemberExpression { Object: Identifier container, Optional: false } access when container.Name == enumName:
                return access.Property switch
                {
                    Identifier name when !access.Computed => values.GetValueOrDefault(name.Name),
                    StringLiteral name => values.GetValueOrDefault(name.Value),
                    _ => null,
                };
            case TemplateLiteral template:
            {
                var text = template.Quasis[0].Cooked;
                for (var i = 0; i < template.Expressions.Count; i++)
                {
                    if (EvaluateEnumValue(template.Expressions[i], enumName, values) is not { } part)
                    {
                        return null;
                    }

                    text += FormatEnumValue(part) + template.Quasis[i + 1].Cooked;
                }
                return text;
            }
            case UnaryExpression unary when EvaluateEnumValue(unary.Argument, enumName, values) is double operand:
                return unary.Operator switch
                {
                    TokenKind.Plus => operand,
                    TokenKind.Minus => -operand,
                    TokenKind.Tilde => (double)~ToInt32(operand),
                    _ => null,
                };
            case BinaryExpression binary:
                return (EvaluateEnumValue(binary.Left, enumName, values), EvaluateEnumValue(binary.Right, enumName, values)) switch
                {
                    (double left, double right) => EvaluateBinary(binary.Operator, left, right),
                    ({ } left, { } right) when binary.Operator == TokenKind.Plus => FormatEnumValue(left) + FormatEnumValue(right),
                    _ => null,
                };
            default:
                return null;
        }
    }

    private static object? EvaluateBinary(TokenKind op, double left, double right) => op switch
    {
        TokenKind.Plus => left + right,
        TokenKind.Minus => left - right,
        TokenKind.Asterisk => left * right,
        TokenKind.Slash => left / right,
        TokenKind.Percent => left % right,
        TokenKind.AsteriskAsterisk => System.Math.Pow(left, right),
        TokenKind.Bar => (double)(ToInt32(left) | ToInt32(right)),
        TokenKind.Ampersand => (double)(ToInt32(left) & ToInt32(right)),
        TokenKind.Caret => (double)(ToInt32(left) ^ ToInt32(right)),
        TokenKind.LessThanLessThan => (double)(ToInt32(left) << (ToInt32(right) & 31)),
        TokenKind.GreaterThanGreaterThan => (double)(ToInt32(left) >> (ToInt32(right) & 31)),
        TokenKind.GreaterThanGreaterThanGreaterThan => (double)((uint)ToInt32(left) >> (ToInt32(right) & 31)),
        _ => null,
    };

    // The conversion of bitwise operators in JavaScript: modulo 2^32.
    private static int ToInt32(double value)
        => double.IsFinite(value) ? unchecked((int)(uint)(long)(System.Math.Truncate(value) % 4294967296.0)) : 0;

    private static string FormatEnumValue(object value)
        => value is double number ? number.ToString("R", CultureInfo.InvariantCulture) : (string)value;

    /// <summary>
    /// Members refer to earlier ones by their plain name (<c>All = Read | Write</c>),
    /// which at runtime are properties of the enum.
    /// </summary>
    private static Expression QualifyEnumMembers(Expression expression, string enumName, Dictionary<string, object?> values)
        => (Expression)new EnumMemberQualifier(enumName, values).Visit(expression)!;

    private sealed class EnumMemberQualifier(string enumName, Dictionary<string, object?> values) : AstRewriter
    {
        protected override Node Dispatch(Node node)
            => node is Identifier id && values.ContainsKey(id.Name)
                ? new MemberExpression(new Identifier(enumName), new StringLiteral(id.Name, id.Name), computed: true, optional: false)
                : base.Dispatch(node);

        // The names of properties are no references.
        protected override Node VisitMemberExpression(MemberExpression node)
        {
            node.Object = (Expression)Visit(node.Object)!;
            node.Property = node.Computed ? Visit(node.Property)! : node.Property;
            return node;
        }

        protected override Node VisitProperty(Property node)
        {
            node.Key = node.Computed ? Visit(node.Key)! : node.Key;
            node.Value = Visit(node.Value);
            node.Shorthand = false;
            return node;
        }
    }

    private static bool TryEvaluateNumber(string raw, out double value)
    {
        var text = raw.Replace("_", string.Empty);
        var radix = text.Length > 2 && text[0] == '0'
            ? char.ToLowerInvariant(text[1]) switch { 'x' => 16, 'o' => 8, 'b' => 2, _ => 10 }
            : 10;

        if (radix == 10)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        value = 0;

        foreach (var digit in text.AsSpan(2))
        {
            value = (value * radix) + CharUtil.HexValue(digit);
        }

        return true;
    }
}
