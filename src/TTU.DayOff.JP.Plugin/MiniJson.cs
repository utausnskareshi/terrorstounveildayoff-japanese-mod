using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TTU.DayOff.JP
{
    /// <summary>
    /// Minimal strict JSON reader (objects, arrays, strings, numbers, true/false/null).
    /// Objects become Dictionary&lt;string, object&gt;, arrays List&lt;object&gt;, numbers double.
    /// Every error is a FormatException with the position, so a damaged ja.json only disables the translation.
    /// </summary>
    internal static class MiniJson
    {
        /// <summary>ja.json nests three levels; anything this deep is damaged (and would overflow the stack).</summary>
        private const int MaxDepth = 64;

        public static object Parse(string json)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));
            var p = new Parser(json);
            p.SkipWs();
            object v = p.ReadValue(0);
            p.SkipWs();
            if (!p.End) throw p.Error("Unexpected trailing characters");
            return v;
        }

        private sealed class Parser
        {
            private readonly string _s;
            private int _i;

            public Parser(string s)
            {
                _s = s;
                _i = s.Length > 0 && s[0] == '﻿' ? 1 : 0;
            }

            public bool End => _i >= _s.Length;

            public FormatException Error(string msg) => new FormatException($"JSON parse error at {_i}: {msg}");

            public void SkipWs()
            {
                while (_i < _s.Length)
                {
                    char c = _s[_i];
                    if (c == ' ' || c == '\t' || c == '\n' || c == '\r') _i++;
                    else break;
                }
            }

            public object ReadValue(int depth)
            {
                if (End) throw Error("Unexpected end");
                char c = _s[_i];
                switch (c)
                {
                    case '{': return ReadObject(depth + 1);
                    case '[': return ReadArray(depth + 1);
                    case '"': return ReadString();
                    case 't': Expect("true"); return true;
                    case 'f': Expect("false"); return false;
                    case 'n': Expect("null"); return null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber();
                        throw Error($"Unexpected character '{c}'");
                }
            }

            private void Expect(string word)
            {
                if (string.CompareOrdinal(_s, _i, word, 0, word.Length) != 0) throw Error($"Expected '{word}'");
                _i += word.Length;
            }

            private Dictionary<string, object> ReadObject(int depth)
            {
                if (depth > MaxDepth) throw Error("Nesting too deep");
                var d = new Dictionary<string, object>(StringComparer.Ordinal);
                _i++; // {
                SkipWs();
                if (!End && _s[_i] == '}') { _i++; return d; }
                while (true)
                {
                    SkipWs();
                    if (End || _s[_i] != '"') throw Error("Expected property name");
                    string key = ReadString();
                    SkipWs();
                    if (End || _s[_i] != ':') throw Error("Expected ':'");
                    _i++;
                    SkipWs();
                    d[key] = ReadValue(depth);
                    SkipWs();
                    if (End) throw Error("Unterminated object");
                    if (_s[_i] == ',') { _i++; continue; }
                    if (_s[_i] == '}') { _i++; return d; }
                    throw Error("Expected ',' or '}'");
                }
            }

            private List<object> ReadArray(int depth)
            {
                if (depth > MaxDepth) throw Error("Nesting too deep");
                var list = new List<object>();
                _i++; // [
                SkipWs();
                if (!End && _s[_i] == ']') { _i++; return list; }
                while (true)
                {
                    SkipWs();
                    list.Add(ReadValue(depth));
                    SkipWs();
                    if (End) throw Error("Unterminated array");
                    if (_s[_i] == ',') { _i++; continue; }
                    if (_s[_i] == ']') { _i++; return list; }
                    throw Error("Expected ',' or ']'");
                }
            }

            private string ReadString()
            {
                _i++; // opening quote
                var sb = new StringBuilder();
                while (true)
                {
                    if (End) throw Error("Unterminated string");
                    char c = _s[_i++];
                    if (c == '"') return sb.ToString();
                    if (c < 0x20) { _i--; throw Error("Control character in string"); }
                    if (c != '\\') { sb.Append(c); continue; }
                    if (End) throw Error("Unterminated escape");
                    char e = _s[_i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            int code = 0;
                            for (int k = 0; k < 4; k++, _i++)
                            {
                                int digit = End ? -1 : HexValue(_s[_i]);
                                if (digit < 0) throw Error("Bad unicode escape");
                                code = code * 16 + digit;
                            }
                            sb.Append((char)code);
                            break;
                        default: throw Error($"Bad escape '\\{e}'");
                    }
                }
            }

            private static int HexValue(char c)
            {
                if (c >= '0' && c <= '9') return c - '0';
                if (c >= 'a' && c <= 'f') return c - 'a' + 10;
                if (c >= 'A' && c <= 'F') return c - 'A' + 10;
                return -1;
            }

            /// <summary>-? (0 | [1-9][0-9]*) (. [0-9]+)? ([eE] [+-]? [0-9]+)?</summary>
            private double ReadNumber()
            {
                int start = _i;
                if (_s[_i] == '-') _i++;
                if (End || !IsDigit(_s[_i])) throw Error("Bad number");
                if (_s[_i] == '0') _i++;
                else SkipDigits();
                if (!End && _s[_i] == '.')
                {
                    _i++;
                    if (End || !IsDigit(_s[_i])) throw Error("Bad number");
                    SkipDigits();
                }
                if (!End && (_s[_i] == 'e' || _s[_i] == 'E'))
                {
                    _i++;
                    if (!End && (_s[_i] == '+' || _s[_i] == '-')) _i++;
                    if (End || !IsDigit(_s[_i])) throw Error("Bad number");
                    SkipDigits();
                }
                double value;
                try
                {
                    value = double.Parse(_s.Substring(start, _i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
                }
                catch (OverflowException)
                {
                    throw Error("Number out of range");
                }
                if (double.IsInfinity(value)) throw Error("Number out of range");
                return value;
            }

            private static bool IsDigit(char c) => c >= '0' && c <= '9';

            private void SkipDigits()
            {
                while (!End && IsDigit(_s[_i])) _i++;
            }
        }
    }
}
