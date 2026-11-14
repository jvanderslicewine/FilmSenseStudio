#nullable disable
using System;
using System.Collections.Concurrent;
using System.Globalization;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// Tiny expression evaluator for parameter coupling: value = f(x), where x is the master parameter's
/// value. Supports + - * / ^ (right-associative power), parentheses, unary minus, numeric literals
/// (invariant culture), the variable x, and the functions sqrt, abs, exp, ln, log10, sin, cos, tan
/// (radians). Parsed expressions compile to a delegate and are cached, so per-evaluation cost during a
/// fit is a single delegate call.
/// </summary>
public static class CouplingMath
{
    private static readonly ConcurrentDictionary<string, Func<double, double>> Cache =
        new(StringComparer.Ordinal);

    /// <summary>Evaluates <paramref name="expr"/> at x; false when the expression is invalid.</summary>
    public static bool TryEval(string expr, double x, out double result)
    {
        result = x;
        var f = GetCompiled(expr);
        if (f == null) return false;
        result = f(x);
        return true;
    }

    /// <summary>True when the expression parses (checked by compiling; cached).</summary>
    public static bool IsValid(string expr) => GetCompiled(expr) != null;

    private static Func<double, double> GetCompiled(string expr)
    {
        if (string.IsNullOrWhiteSpace(expr)) return null;
        return Cache.GetOrAdd(expr, static e =>
        {
            try
            {
                var p = new Parser(e);
                var f = p.ParseExpression();
                return p.AtEnd ? f : null;
            }
            catch
            {
                return null;
            }
        });
    }

    /// <summary>Recursive-descent parser producing a compiled Func&lt;double,double&gt; tree.</summary>
    private sealed class Parser
    {
        private readonly string _s;
        private int _i;

        public Parser(string s) => _s = s;

        public bool AtEnd { get { SkipWs(); return _i >= _s.Length; } }

        private void SkipWs() { while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++; }

        private bool Take(char c)
        {
            SkipWs();
            if (_i < _s.Length && _s[_i] == c) { _i++; return true; }
            return false;
        }

        // expr := term (('+'|'-') term)*
        public Func<double, double> ParseExpression()
        {
            var left = ParseTerm();
            while (true)
            {
                if (Take('+')) { var l = left; var r = ParseTerm(); left = x => l(x) + r(x); }
                else if (Take('-')) { var l = left; var r = ParseTerm(); left = x => l(x) - r(x); }
                else return left;
            }
        }

        // term := factor (('*'|'/') factor)*
        private Func<double, double> ParseTerm()
        {
            var left = ParseFactor();
            while (true)
            {
                if (Take('*')) { var l = left; var r = ParseFactor(); left = x => l(x) * r(x); }
                else if (Take('/')) { var l = left; var r = ParseFactor(); left = x => l(x) / r(x); }
                else return left;
            }
        }

        // factor := unary ('^' factor)?   (right-associative power)
        private Func<double, double> ParseFactor()
        {
            var b = ParseUnary();
            if (Take('^'))
            {
                var e = ParseFactor();
                return x => Math.Pow(b(x), e(x));
            }
            return b;
        }

        // unary := '-' unary | primary
        private Func<double, double> ParseUnary()
        {
            if (Take('-')) { var u = ParseUnary(); return x => -u(x); }
            Take('+');
            return ParsePrimary();
        }

        // primary := number | 'x' | func '(' expr ')' | '(' expr ')'
        private Func<double, double> ParsePrimary()
        {
            SkipWs();
            if (_i >= _s.Length) throw new FormatException("Unexpected end of expression.");

            char c = _s[_i];
            if (c == '(')
            {
                _i++;
                var inner = ParseExpression();
                if (!Take(')')) throw new FormatException("Missing ')'.");
                return inner;
            }

            if (char.IsDigit(c) || c == '.')
            {
                int start = _i;
                while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.'
                       || _s[_i] is 'e' or 'E'
                       || (_i > start && (_s[_i] is '+' or '-') && _s[_i - 1] is 'e' or 'E')))
                    _i++;
                double v = double.Parse(_s.Substring(start, _i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
                return _ => v;
            }

            if (char.IsLetter(c))
            {
                int start = _i;
                while (_i < _s.Length && char.IsLetter(_s[_i])) _i++;
                string name = _s.Substring(start, _i - start).ToLowerInvariant();

                if (name == "x") return x => x;
                if (name == "pi") return _ => Math.PI;

                if (!Take('(')) throw new FormatException($"Unknown symbol '{name}'.");
                var arg = ParseExpression();
                if (!Take(')')) throw new FormatException("Missing ')'.");
                return name switch
                {
                    "sqrt" => x => Math.Sqrt(arg(x)),
                    "abs" => x => Math.Abs(arg(x)),
                    "exp" => x => Math.Exp(arg(x)),
                    "ln" => x => Math.Log(arg(x)),
                    "log" => x => Math.Log10(arg(x)),
                    "sin" => x => Math.Sin(arg(x)),
                    "cos" => x => Math.Cos(arg(x)),
                    "tan" => x => Math.Tan(arg(x)),
                    _ => throw new FormatException($"Unknown function '{name}'."),
                };
            }

            throw new FormatException($"Unexpected character '{c}'.");
        }
    }
}
