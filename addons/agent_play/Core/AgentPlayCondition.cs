using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AgentPlay.Core;

/// <summary>
/// Pure boolean condition over an <see cref="AgentPlayObservation"/> used by <c>run_until</c> and
/// scenario definitions. Metric names and kinds come from the adapter manifest.
/// </summary>
/// <remarks>
/// Grammar: <c>expression := term ("or" term)*</c>, <c>term := factor ("and" factor)*</c>,
/// <c>factor := "(" expression ")" | comparison</c>, <c>comparison := metric operator value</c>.
/// Text metrics support <c>==</c>/<c>!=</c> with a bare or quoted value (case-insensitive); numeric
/// metrics support <c>==</c>, <c>!=</c>, <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> and <c>&gt;=</c>
/// with an invariant-culture number. <c>and</c> binds tighter than <c>or</c>; keywords and metric
/// names are case-insensitive.
/// </remarks>
public sealed class AgentPlayCondition
{
    private const int MaxDepth = 32;

    private readonly Node _root;

    private AgentPlayCondition(string source, Node root)
    {
        Source = source;
        _root = root;
    }

    public string Source { get; }

    public static AgentPlayCondition Parse(string text, IReadOnlyList<AgentPlayMetricDescriptor> metrics)
    {
        if (text == null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new FormatException("Condition must not be empty.");
        }

        ArgumentNullException.ThrowIfNull(metrics);
        var metricMap = new Dictionary<string, AgentPlayMetricDescriptor>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < metrics.Count; i++)
        {
            AgentPlayMetricDescriptor? metric = metrics[i];
            if (metric == null || string.IsNullOrWhiteSpace(metric.Name))
            {
                throw new ArgumentException("Every metric must have a name.", nameof(metrics));
            }

            if (!metricMap.TryAdd(metric.Name, metric))
            {
                throw new ArgumentException($"Duplicate metric '{metric.Name}'.", nameof(metrics));
            }
        }

        var parser = new Parser(text, metricMap);
        Node root = parser.ParseExpression(0);
        parser.ExpectEnd();
        return new AgentPlayCondition(text.Trim(), root);
    }

    public bool Evaluate(AgentPlayObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        return _root.Evaluate(observation);
    }

    private abstract class Node
    {
        public abstract bool Evaluate(AgentPlayObservation observation);
    }

    private sealed class OrNode : Node
    {
        private readonly Node _left;
        private readonly Node _right;

        public OrNode(Node left, Node right)
        {
            _left = left;
            _right = right;
        }

        public override bool Evaluate(AgentPlayObservation observation)
        {
            return _left.Evaluate(observation) || _right.Evaluate(observation);
        }
    }

    private sealed class AndNode : Node
    {
        private readonly Node _left;
        private readonly Node _right;

        public AndNode(Node left, Node right)
        {
            _left = left;
            _right = right;
        }

        public override bool Evaluate(AgentPlayObservation observation)
        {
            return _left.Evaluate(observation) && _right.Evaluate(observation);
        }
    }

    private sealed class TextComparisonNode : Node
    {
        private readonly string _metric;
        private readonly string _expected;
        private readonly bool _negated;

        public TextComparisonNode(string metric, string expected, bool negated)
        {
            _metric = metric;
            _expected = expected;
            _negated = negated;
        }

        public override bool Evaluate(AgentPlayObservation observation)
        {
            if (!observation.Texts.TryGetValue(_metric, out string? actual))
            {
                throw new InvalidOperationException(
                    $"Observation is missing text metric '{_metric}'.");
            }

            bool equal = string.Equals(actual, _expected, StringComparison.OrdinalIgnoreCase);
            return _negated ? !equal : equal;
        }
    }

    private sealed class NumberComparisonNode : Node
    {
        private readonly string _metric;
        private readonly ComparisonOperator _comparison;
        private readonly double _value;

        public NumberComparisonNode(string metric, ComparisonOperator comparison, double value)
        {
            _metric = metric;
            _comparison = comparison;
            _value = value;
        }

        public override bool Evaluate(AgentPlayObservation observation)
        {
            if (!observation.Numbers.TryGetValue(_metric, out double actual))
            {
                throw new InvalidOperationException(
                    $"Observation is missing numeric metric '{_metric}'.");
            }

            return _comparison switch
            {
                ComparisonOperator.Equal => actual == _value,
                ComparisonOperator.NotEqual => actual != _value,
                ComparisonOperator.Less => actual < _value,
                ComparisonOperator.LessOrEqual => actual <= _value,
                ComparisonOperator.Greater => actual > _value,
                ComparisonOperator.GreaterOrEqual => actual >= _value,
                _ => false,
            };
        }
    }

    private enum ComparisonOperator
    {
        Equal,
        NotEqual,
        Less,
        LessOrEqual,
        Greater,
        GreaterOrEqual,
    }

    private enum TokenKind
    {
        Identifier,
        QuotedString,
        Number,
        Operator,
        OpenParen,
        CloseParen,
        End,
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Position);

    private sealed class Parser
    {
        private readonly List<Token> _tokens = new();
        private readonly Dictionary<string, AgentPlayMetricDescriptor> _metrics;
        private int _index;

        public Parser(string text, Dictionary<string, AgentPlayMetricDescriptor> metrics)
        {
            _metrics = metrics;
            Tokenize(text);
        }

        public Node ParseExpression(int depth)
        {
            if (depth > MaxDepth)
            {
                throw new FormatException($"Condition is nested deeper than {MaxDepth} levels.");
            }

            Node left = ParseTerm(depth);
            while (TryConsumeKeyword("or"))
            {
                Node right = ParseTerm(depth);
                left = new OrNode(left, right);
            }

            return left;
        }

        public void ExpectEnd()
        {
            Token token = Current;
            if (token.Kind != TokenKind.End)
            {
                throw Error($"Unexpected token '{token.Text}'", token.Position);
            }
        }

        private Node ParseTerm(int depth)
        {
            Node left = ParseFactor(depth);
            while (TryConsumeKeyword("and"))
            {
                Node right = ParseFactor(depth);
                left = new AndNode(left, right);
            }

            return left;
        }

        private Node ParseFactor(int depth)
        {
            if (Current.Kind == TokenKind.OpenParen)
            {
                _index++;
                Node inner = ParseExpression(depth + 1);
                Token close = Current;
                if (close.Kind != TokenKind.CloseParen)
                {
                    throw Error("Expected ')'", close.Position);
                }

                _index++;
                return inner;
            }

            return ParseComparison();
        }

        private Node ParseComparison()
        {
            Token metricToken = Current;
            if (metricToken.Kind != TokenKind.Identifier)
            {
                throw Error("Expected a metric name", metricToken.Position);
            }

            _index++;
            if (!_metrics.TryGetValue(metricToken.Text, out AgentPlayMetricDescriptor? metric))
            {
                throw Error($"Unknown metric '{metricToken.Text}'", metricToken.Position);
            }

            Token operatorToken = Current;
            if (operatorToken.Kind != TokenKind.Operator)
            {
                throw Error("Expected a comparison operator", operatorToken.Position);
            }

            _index++;
            string operatorText = operatorToken.Text;
            Token valueToken = Current;
            if (metric.Kind == AgentPlayMetricKind.Text)
            {
                if (operatorText != "==" && operatorText != "!=")
                {
                    throw new FormatException(
                        $"Text metric '{metric.Name}' supports only '==' and '!=' "
                        + $"(position {metricToken.Position}).");
                }

                if (valueToken.Kind is not (TokenKind.Identifier or TokenKind.QuotedString))
                {
                    throw Error(
                        $"Text metric '{metric.Name}' comparison requires a value",
                        valueToken.Position);
                }

                _index++;
                return new TextComparisonNode(metric.Name, valueToken.Text, operatorText == "!=");
            }

            if (valueToken.Kind != TokenKind.Number)
            {
                throw Error($"Metric '{metric.Name}' requires a number", valueToken.Position);
            }

            if (!double.TryParse(
                    valueToken.Text,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double value)
                || !double.IsFinite(value))
            {
                throw Error($"Invalid number '{valueToken.Text}'", valueToken.Position);
            }

            _index++;
            ComparisonOperator comparison = operatorText switch
            {
                "==" => ComparisonOperator.Equal,
                "!=" => ComparisonOperator.NotEqual,
                "<" => ComparisonOperator.Less,
                "<=" => ComparisonOperator.LessOrEqual,
                ">" => ComparisonOperator.Greater,
                ">=" => ComparisonOperator.GreaterOrEqual,
                _ => throw new FormatException(
                    $"Invalid operator '{operatorText}' for metric '{metric.Name}' "
                    + $"(position {metricToken.Position})."),
            };
            return new NumberComparisonNode(metric.Name, comparison, value);
        }

        private Token Current => _index < _tokens.Count ? _tokens[_index] : _tokens[^1];

        private bool TryConsumeKeyword(string keyword)
        {
            Token token = Current;
            if (token.Kind == TokenKind.Identifier
                && string.Equals(token.Text, keyword, StringComparison.OrdinalIgnoreCase))
            {
                _index++;
                return true;
            }

            return false;
        }

        private static FormatException Error(string message, int position)
        {
            return new FormatException($"{message} at position {position}.");
        }

        private void Tokenize(string text)
        {
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                if (c == '(')
                {
                    _tokens.Add(new Token(TokenKind.OpenParen, "(", i));
                    i++;
                    continue;
                }

                if (c == ')')
                {
                    _tokens.Add(new Token(TokenKind.CloseParen, ")", i));
                    i++;
                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    int start = i;
                    i++;
                    var builder = new StringBuilder();
                    while (i < text.Length && text[i] != c)
                    {
                        builder.Append(text[i]);
                        i++;
                    }

                    if (i >= text.Length)
                    {
                        throw new FormatException($"Unterminated string literal at position {start}.");
                    }

                    i++;
                    _tokens.Add(new Token(TokenKind.QuotedString, builder.ToString(), start));
                    continue;
                }

                if (char.IsDigit(c) || (c == '-' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
                {
                    int start = i;
                    i++;
                    while (i < text.Length && char.IsDigit(text[i]))
                    {
                        i++;
                    }

                    if (i < text.Length && text[i] == '.')
                    {
                        i++;
                        if (i >= text.Length || !char.IsDigit(text[i]))
                        {
                            throw new FormatException($"Invalid number at position {start}.");
                        }

                        while (i < text.Length && char.IsDigit(text[i]))
                        {
                            i++;
                        }
                    }

                    _tokens.Add(new Token(TokenKind.Number, text.Substring(start, i - start), start));
                    continue;
                }

                if (char.IsLetter(c) || c == '_')
                {
                    int start = i;
                    i++;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                    {
                        i++;
                    }

                    _tokens.Add(new Token(TokenKind.Identifier, text.Substring(start, i - start), start));
                    continue;
                }

                if (c is '>' or '<' or '=' or '!')
                {
                    int start = i;
                    if (i + 1 < text.Length && text[i + 1] == '=')
                    {
                        string two = text.Substring(i, 2);
                        if (two is ">=" or "<=" or "==" or "!=")
                        {
                            _tokens.Add(new Token(TokenKind.Operator, two, start));
                            i += 2;
                            continue;
                        }
                    }

                    if (c is '>' or '<')
                    {
                        _tokens.Add(new Token(TokenKind.Operator, c.ToString(), start));
                        i++;
                        continue;
                    }

                    throw new FormatException($"Unexpected operator character '{c}' at position {start}.");
                }

                throw new FormatException($"Unexpected character '{c}' at position {i}.");
            }

            _tokens.Add(new Token(TokenKind.End, string.Empty, text.Length));
        }
    }
}
