using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// The Plot Studio expression engine. One grammar serves both uses:
///   - Curve math:      "[1] - [2]", "([1]+[2])/2", "[1]^2", "sqrt([1])*x"   ([n] = curve n)
///   - Equation fitting: "a + b*x", "a*exp(-x/t) + c"                        (free names = fit parameters)
/// Operators + - * / ^ (also × and −), parentheses, functions sin cos tan asin acos atan
/// exp ln log10 sqrt abs, constants pi and e, and the variable x.
/// </summary>
public sealed class PlotFormula
{
    /// <summary>Evaluate(x, curveValues, parameterValues) — curveValues align with <see cref="CurveRefs"/>,
    /// parameterValues with <see cref="Parameters"/>.</summary>
    private readonly Func<double, double[], double[], double> _eval;

    /// <summary>Distinct [n] curve numbers as typed (1-based), in order of first appearance.</summary>
    public IReadOnlyList<int> CurveRefs { get; }

    /// <summary>Free identifiers (fit parameters), in order of first appearance.</summary>
    public IReadOnlyList<string> Parameters { get; }

    public string Text { get; }

    private PlotFormula(string text, Func<double, double[], double[], double> eval, List<int> curves, List<string> pars)
    {
        Text = text;
        _eval = eval;
        CurveRefs = curves;
        Parameters = pars;
    }

    public double Evaluate(double x, double[] curveValues, double[] parameterValues)
        => _eval(x, curveValues, parameterValues);

    /// <summary>Parses the formula; throws <see cref="FormatException"/> with a readable message.</summary>
    public static PlotFormula Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new FormatException("Empty formula.");
        var p = new Parser(text);
        var root = p.ParseExpression();
        p.ExpectEnd();
        return new PlotFormula(text.Trim(), root, p.Curves, p.Pars);
    }

    private sealed class Parser
    {
        private readonly string _s;
        private int _i;
        public readonly List<int> Curves = new();
        public readonly List<string> Pars = new();

        private static readonly Dictionary<string, Func<double, double>> Funcs = new(StringComparer.OrdinalIgnoreCase)
        {
            ["sin"] = Math.Sin,
            ["cos"] = Math.Cos,
            ["tan"] = Math.Tan,
            ["asin"] = Math.Asin,
            ["acos"] = Math.Acos,
            ["atan"] = Math.Atan,
            ["exp"] = Math.Exp,
            ["ln"] = v => Math.Log(v),
            ["log"] = v => Math.Log(v),
            ["log10"] = Math.Log10,
            ["sqrt"] = Math.Sqrt,
            ["abs"] = Math.Abs,
        };

        public Parser(string s) => _s = s;

        private void SkipWs()
        {
            while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++;
        }

        private char Peek()
        {
            SkipWs();
            return _i < _s.Length ? _s[_i] : '\0';
        }

        public void ExpectEnd()
        {
            if (Peek() != '\0') throw new FormatException($"Unexpected '{_s[_i]}' at position {_i + 1}.");
        }

        public Func<double, double[], double[], double> ParseExpression()
        {
            var left = ParseTerm();
            while (true)
            {
                char c = Peek();
                if (c == '+' || c == '-' || c == '−')
                {
                    _i++;
                    var l = left;
                    var r = ParseTerm();
                    left = c == '+' ? (x, cv, pv) => l(x, cv, pv) + r(x, cv, pv)
                                    : (x, cv, pv) => l(x, cv, pv) - r(x, cv, pv);
                }
                else
                {
                    return left;
                }
            }
        }

        private Func<double, double[], double[], double> ParseTerm()
        {
            var left = ParseUnary();
            while (true)
            {
                char c = Peek();
                if (c == '*' || c == '×' || c == '/')
                {
                    _i++;
                    var l = left;
                    var r = ParseUnary();
                    left = c == '/' ? (x, cv, pv) => l(x, cv, pv) / r(x, cv, pv)
                                    : (x, cv, pv) => l(x, cv, pv) * r(x, cv, pv);
                }
                else
                {
                    return left;
                }
            }
        }

        private Func<double, double[], double[], double> ParseUnary()
        {
            char c = Peek();
            if (c == '-' || c == '−')
            {
                _i++;
                var v = ParseUnary();
                return (x, cv, pv) => -v(x, cv, pv);
            }

            if (c == '+')
            {
                _i++;
                return ParseUnary();
            }

            return ParsePower();
        }

        private Func<double, double[], double[], double> ParsePower()
        {
            var b = ParseAtom();
            if (Peek() == '^')
            {
                _i++;
                var e = ParseUnary();   // right-associative: 2^3^2 = 2^(3^2)
                return (x, cv, pv) => Math.Pow(b(x, cv, pv), e(x, cv, pv));
            }

            return b;
        }

        private Func<double, double[], double[], double> ParseAtom()
        {
            char c = Peek();

            if (c == '(')
            {
                _i++;
                var inner = ParseExpression();
                if (Peek() != ')') throw new FormatException("Missing ')'.");
                _i++;
                return inner;
            }

            if (c == '[')
            {
                _i++;
                int start = _i;
                while (_i < _s.Length && char.IsDigit(_s[_i])) _i++;
                if (_i == start || Peek() != ']')
                    throw new FormatException("Curve references look like [1], [2], ...");
                int number = int.Parse(_s.AsSpan(start, _i - start));
                _i++;   // ']'
                if (number < 1) throw new FormatException("Curve numbers start at [1].");
                int slot = Curves.IndexOf(number);
                if (slot < 0)
                {
                    Curves.Add(number);
                    slot = Curves.Count - 1;
                }

                int cap = slot;
                return (_, cv, _) => cv[cap];
            }

            if (char.IsDigit(c) || c == '.')
            {
                SkipWs();
                int start = _i;
                while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.')) _i++;
                if (_i < _s.Length && (_s[_i] == 'e' || _s[_i] == 'E'))
                {
                    int save = _i;
                    _i++;
                    if (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-')) _i++;
                    if (_i < _s.Length && char.IsDigit(_s[_i]))
                    {
                        while (_i < _s.Length && char.IsDigit(_s[_i])) _i++;
                    }
                    else
                    {
                        _i = save;   // the 'e' was an identifier (Euler), not an exponent
                    }
                }

                string num = _s[start.._i];
                if (!double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    throw new FormatException($"Bad number '{num}'.");
                return (_, _, _) => value;
            }

            if (char.IsLetter(c) || c == '_')
            {
                SkipWs();
                int start = _i;
                while (_i < _s.Length && (char.IsLetterOrDigit(_s[_i]) || _s[_i] == '_')) _i++;
                string name = _s[start.._i];

                if (Peek() == '(')
                {
                    if (!Funcs.TryGetValue(name, out var fn))
                        throw new FormatException($"Unknown function '{name}'.");
                    _i++;
                    var arg = ParseExpression();
                    if (Peek() != ')') throw new FormatException($"Missing ')' after {name}(...).");
                    _i++;
                    return (x, cv, pv) => fn(arg(x, cv, pv));
                }

                if (string.Equals(name, "x", StringComparison.OrdinalIgnoreCase))
                    return (x, _, _) => x;
                if (string.Equals(name, "pi", StringComparison.OrdinalIgnoreCase))
                    return (_, _, _) => Math.PI;
                if (name == "e" || name == "E")
                    return (_, _, _) => Math.E;

                int idx = Pars.IndexOf(name);
                if (idx < 0)
                {
                    Pars.Add(name);
                    idx = Pars.Count - 1;
                }

                int cap = idx;
                return (_, _, pv) => pv[cap];
            }

            throw new FormatException(c == '\0' ? "Formula ends unexpectedly." : $"Unexpected '{c}'.");
        }
    }
}

/// <summary>Levenberg–Marquardt fit of a <see cref="PlotFormula"/> (no curve refs) to (x, y) data.
/// The LM engine itself lives in <see cref="LmCurveFit"/> (delegate-based, shared with the
/// Factory Setup LED lineshape fit); this wrapper keeps Plot Studio's formula-fit call site.</summary>
public static class CurveFitter
{
    private static readonly double[] NoCurves = Array.Empty<double>();

    public static (double[] P, double R2, bool Ok) Fit(PlotFormula f, double[] x, double[] y, double[] p0, int maxIter = 300)
        => LmCurveFit.Fit((xi, pars) => f.Evaluate(xi, NoCurves, pars), x, y, p0, maxIter);
}
