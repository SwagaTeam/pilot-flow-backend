using System.Globalization;
using PilotFlow.Domain.Evaluation;

namespace PilotFlow.Application.Rules;

// Expressions contain only numbers, explicitly allowed variables, arithmetic and lazy if().
public sealed class ScoreFormula
{
    private delegate ExactRatio? Expression(ExactRatio?[] inputs);
    private readonly Expression evaluate;

    private ScoreFormula(Expression evaluate) => this.evaluate = evaluate;

    public static ScoreFormula Parse(string text, IReadOnlyList<string> variables)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 300)
        {
            throw new FormatException("Введите формулу длиной до 300 символов.");
        }

        var parser = new Parser(text, variables);
        var expression = parser.Sum(0);
        parser.End();
        return new ScoreFormula(expression);
    }

    public decimal? Evaluate(params ExactRatio?[] inputs) =>
        evaluate(inputs) is { } result && result >= ExactRatio.From(0m)
            && result.TryRoundForWire(out var points) && points <= 1_000_000m ? points : null;

    private sealed class Parser(string text, IReadOnlyList<string> variables)
    {
        private static readonly string[] Comparisons = [">=", "<=", "==", "!=", ">", "<"];
        private int index;

        public Expression Sum(int depth)
        {
            var left = Product(depth);
            while (Take('+') || Take('-'))
            {
                var op = text[index - 1];
                var first = left;
                var right = Product(depth);
                left = values => op == '+' ? first(values) + right(values) : first(values) - right(values);
            }
            return left;
        }

        private Expression Product(int depth)
        {
            var left = Atom(depth);
            while (Take('*') || Take('/'))
            {
                var op = text[index - 1];
                var first = left;
                var right = Atom(depth);
                left = values => op == '*' ? first(values) * right(values) : Divide(first(values), right(values));
            }
            return left;
        }

        private Expression Atom(int depth)
        {
            if (depth >= 20)
            {
                throw Error("Слишком много вложенных выражений");
            }

            if (Take('-'))
            {
                var operand = Atom(depth + 1);
                return values => ExactRatio.From(0m) - operand(values);
            }
            if (Take('('))
            {
                var grouped = Sum(depth + 1);
                Expect(')');
                return grouped;
            }

            var start = index;
            if (index < text.Length && char.IsAsciiLetter(text[index]))
            {
                while (index < text.Length && char.IsAsciiLetterOrDigit(text[index])) index++;
                var name = text[start..index];
                if (name == "if") return Conditional(depth + 1);
                if (name == "empty") return _ => null;
                for (var i = 0; i < variables.Count; i++)
                {
                    if (variables[i] != name) continue;
                    var slot = i;
                    return values => values[slot];
                }
                throw Error($"Неизвестная переменная «{name}»");
            }

            while (index < text.Length && (char.IsAsciiDigit(text[index]) || text[index] == '.')) index++;
            var literal = text.AsSpan(start, index - start);
            if (literal.Length > 15 || !decimal.TryParse(literal, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value))
            {
                throw Error("Ожидается число с десятичной точкой, переменная или выражение");
            }
            var number = ExactRatio.From(value);
            return _ => number;
        }

        private Expression Conditional(int depth)
        {
            Expect('(');
            var left = Sum(depth);
            SkipSpace();
            var comparison = Comparisons
                .FirstOrDefault(op => text.AsSpan(index).StartsWith(op, StringComparison.Ordinal))
                ?? throw Error("Ожидается оператор сравнения");
            index += comparison.Length;
            var right = Sum(depth);
            Expect(',');
            var yes = Sum(depth);
            Expect(',');
            var no = Sum(depth);
            Expect(')');
            return inputs =>
            {
                if (left(inputs) is not { } a || right(inputs) is not { } b) return null;
                var order = a.CompareTo(b);
                var condition = comparison switch
                {
                    ">=" => order >= 0,
                    "<=" => order <= 0,
                    "==" => order == 0,
                    "!=" => order != 0,
                    ">" => order > 0,
                    _ => order < 0,
                };
                return (condition ? yes : no)(inputs);
            };
        }

        public void End()
        {
            SkipSpace();
            if (index != text.Length) throw Error("Неожиданный символ");
        }

        private void SkipSpace()
        {
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
        }

        private bool Take(char character)
        {
            SkipSpace();
            if (index == text.Length || text[index] != character) return false;
            index++;
            return true;
        }

        private void Expect(char character)
        {
            if (!Take(character)) throw Error($"Ожидается «{character}»");
        }

        private FormatException Error(string message) => new($"{message} (позиция {index + 1}).");

        private static ExactRatio? Divide(ExactRatio? left, ExactRatio? right) =>
            left is { } dividend && right is { } divisor ? dividend.DivideBy(divisor) : null;
    }
}
