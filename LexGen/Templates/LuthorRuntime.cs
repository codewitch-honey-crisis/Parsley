using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

// The lexer runtime: public and in Parsley.Runtime when compiled into Parsley.Runtime.dll (LUTHOR_RUNTIME_PUBLIC),
// else internal to the project it's generated into, in Luthor.Runtime unless LexerEmitter.RuntimeSourceIn moves it
#if LUTHOR_RUNTIME_PUBLIC
namespace Parsley.Runtime
#else
namespace Luthor.Runtime
#endif
{
    // A source of code units for the matcher. Implemented by small structs so the JIT
    // specializes Match<T> for each input kind (no interface dispatch in the inner loop).
#if LUTHOR_RUNTIME_PUBLIC
    public interface ILuthorUnitSource
#else
    internal interface ILuthorUnitSource
#endif
    {
        /// <summary>Code unit at offset from the start of the current token, or -1 at end of input.</summary>
        int Peek(int offset);
    }

#if LUTHOR_RUNTIME_PUBLIC
    public static class LuthorRuntime
#else
    internal static class LuthorRuntime
#endif
    {
        public const int DefaultTabWidth = 4;

        // Flat table layout (see Luthor's Compiler.cs): dfa[0] is the newline code unit (for ^ and $),
        // then per state: a header h (h >= 0: range count h >> 4; h < 0: the count follows) whose
        // low bits say which of accept, bol and eol follow (1, 2, 4), then the ranges, sorted:
        // min, max, delta, or -(c + 1), delta for a single code unit c. Jumps are relative to the state.

        /// <summary>Decodes the header of the state at <paramref name="s"/>. Returns the offset of its first range.</summary>
        static int Header(int[] dfa, int s, out int count, out int accept, out int bol, out int eol)
        {
            int h = dfa[s], p = s + 1;
            count = h >= 0 ? h >> 4 : dfa[p++];
            accept = (h & 1) != 0 ? dfa[p++] : -1;
            bol = (h & 2) != 0 ? s + dfa[p++] : -1;
            eol = (h & 4) != 0 ? s + dfa[p++] : -1;
            return p;
        }

        /// <summary>Longest match at the start of <paramref name="text"/>. Returns (symbol or -1, length in units).</summary>
        public static (int Token, int Length) Match<T>(int[] dfa, ref T text, bool atLineStart) where T : struct, ILuthorUnitSource
        {
            int state = 1, accept = -1, length = 0, i = 0;
            bool bol = atLineStart;
            while (true)
            {
                int c = text.Peek(i);                                                          // -1 at end of input
                int r = Header(dfa, state, out int count, out int acc, out int toBol, out int toEol);
                if (bol && toBol != -1)                                                        // ^
                    r = Header(dfa, state = toBol, out count, out acc, out toBol, out toEol);
                if ((c == -1 || c == dfa[0]) && toEol != -1)                                   // $
                    r = Header(dfa, state = toEol, out count, out acc, out toBol, out toEol);
                if (acc != -1) { accept = acc; length = i; }
                if (c == -1) break;
                int next = -1;
                for (int k = 0; k < count; k++)
                {
                    int lo = dfa[r++], hi;
                    if (lo < 0) { lo = -lo - 1; hi = lo; } else hi = dfa[r++];
                    if (c < lo) break;
                    if (c <= hi) { next = state + dfa[r]; break; }
                    r++;
                }
                if (next == -1) break;
                state = next;
                bol = c == dfa[0];
                i++;
            }
            return (accept, length);
        }

        static void CheckArgs(int tabWidth, long position, int line, int column)
        {
            if (tabWidth < 1) throw new ArgumentOutOfRangeException(nameof(tabWidth), tabWidth, "Tab width must be at least 1.");
            if (position < 0) throw new ArgumentOutOfRangeException(nameof(position), position, "Position must be zero or greater.");
            if (line < 1) throw new ArgumentOutOfRangeException(nameof(line), line, "Line must be at least 1.");
            if (column < 1) throw new ArgumentOutOfRangeException(nameof(column), column, "Column must be at least 1.");
        }

        // ---------------------------------------------------------------- string

        /// <summary>
        /// Tokenizes <paramref name="text"/>. Position is the zero-based code-unit offset of the token start;
        /// Line and Column are one-based and also refer to the token start.
        /// </summary>
        /// <param name="position">Position reported for the first unit of <paramref name="text"/>.</param>
        /// <param name="line">Line reported for the first unit of <paramref name="text"/>.</param>
        /// <param name="column">Column reported for the first unit of <paramref name="text"/>. The input is treated
        /// as starting at the beginning of a line (for ^) only when this is 1.</param>
        public static IEnumerable<(long Position, int Line, int Column, int Symbol, string Text)> Tokenize(
            int[] dfa, string text, int tabWidth = DefaultTabWidth, long position = 0, int line = 1, int column = 1)
        {
            if (dfa is null) throw new ArgumentNullException(nameof(dfa));
            if (text is null) throw new ArgumentNullException(nameof(text));
            CheckArgs(tabWidth, position, line, column);
            return TokenizeString(dfa, text, tabWidth, position, line, column);
        }

        static IEnumerable<(long Position, int Line, int Column, int Symbol, string Text)> TokenizeString(
            int[] dfa, string text, int tabWidth, long position, int line, int column)
        {
            var lc = new LineColumnTracker(dfa[0], tabWidth, line, column);
            for (int i = 0; i < text.Length;)
            {
                var src = new StringSource(text, i);
                bool atLineStart = i == 0 ? column == 1 : text[i - 1] == dfa[0];
                var (tok, len) = Match(dfa, ref src, atLineStart);
                if (len == 0) { tok = -1; len = 1; }  // nothing matched (or only an empty match): skip one unit
                int tokLine = lc.Line, tokColumn = lc.Column;
                lc.Advance(text, i, len);
                yield return (position + i, tokLine, tokColumn, tok, text.Substring(i, len));
                i += len;
            }
        }

        readonly struct StringSource : ILuthorUnitSource
        {
            readonly string _text; readonly int _pos;
            public StringSource(string text, int pos) { _text = text; _pos = pos; }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Peek(int offset) => _pos + offset < _text.Length ? _text[_pos + offset] : -1;
        }

        // ---------------------------------------------------------------- TextReader

        /// <summary>
        /// Tokenizes the contents of <paramref name="reader"/>. Position is the zero-based code-unit offset of the
        /// token start; Line and Column are one-based and also refer to the token start.
        /// </summary>
        /// <param name="position">Position reported for the first unit read from <paramref name="reader"/>.</param>
        /// <param name="line">Line reported for the first unit read from <paramref name="reader"/>.</param>
        /// <param name="column">Column reported for the first unit read from <paramref name="reader"/>. The input is
        /// treated as starting at the beginning of a line (for ^) only when this is 1.</param>
        public static IEnumerable<(long Position, int Line, int Column, int Symbol, string Text)> Tokenize(
            int[] dfa, TextReader reader, int tabWidth = DefaultTabWidth, long position = 0, int line = 1, int column = 1)
        {
            if (dfa is null) throw new ArgumentNullException(nameof(dfa));
            if (reader is null) throw new ArgumentNullException(nameof(reader));
            CheckArgs(tabWidth, position, line, column);
            return TokenizeReader(dfa, reader, tabWidth, position, line, column);
        }

        static IEnumerable<(long Position, int Line, int Column, int Symbol, string Text)> TokenizeReader(
            int[] dfa, TextReader reader, int tabWidth, long position, int line, int column)
        {
            var window = new LuthorCharWindow(reader);
            var lc = new LineColumnTracker(dfa[0], tabWidth, line, column);
            long pos = position;
            bool atLineStart = column == 1;
            while (window.Peek(0) != -1)
            {
                var src = new CharWindowSource(window);
                var (tok, len) = Match(dfa, ref src, atLineStart);
                if (len == 0) { tok = -1; len = 1; }
                atLineStart = window.Peek(len - 1) == dfa[0];
                string s = window.Take(len);
                int tokLine = lc.Line, tokColumn = lc.Column;
                lc.Advance(s, 0, s.Length);
                yield return (pos, tokLine, tokColumn, tok, s);
                pos += len;
            }
        }

        readonly struct CharWindowSource : ILuthorUnitSource
        {
            readonly LuthorCharWindow _w;
            public CharWindowSource(LuthorCharWindow w) => _w = w;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Peek(int offset) => _w.Peek(offset);
        }
    }

    // Tracks one-based line and column across consecutive tokens.
    //  - The DFA's newline unit (dfa[0]) ends a line, so line counting agrees with ^ and $.
    //  - '\t' advances to the next tab stop (with width 4: columns 1..4 -> 5, 5..8 -> 9).
    //  - Other control characters (below U+0020) don't advance the column.
    //  - Columns count code points: the low half of a surrogate pair doesn't advance the column,
    //    even when the pair is split across two tokens.
#if LUTHOR_RUNTIME_PUBLIC
    public struct LineColumnTracker
#else
    internal struct LineColumnTracker
#endif
    {
        readonly int _newline;
        readonly int _tabWidth;
        bool _afterHighSurrogate;

        public int Line { get; private set; }
        public int Column { get; private set; }

        public LineColumnTracker(int newline, int tabWidth, int line = 1, int column = 1)
        {
            _newline = newline;
            _tabWidth = tabWidth;
            _afterHighSurrogate = false;
            Line = line;
            Column = column;
        }

        public void Advance(string text, int start, int length)
        {
            int line = Line, column = Column;
            bool afterHigh = _afterHighSurrogate;
            for (int i = start, end = start + length; i < end; i++)
            {
                char c = text[i];
                if (c == _newline)
                {
                    line++;
                    column = 1;
                    afterHigh = false;
                }
                else if (c == '\t')
                {
                    column = ((column - 1) / _tabWidth + 1) * _tabWidth + 1;
                    afterHigh = false;
                }
                else if (c < ' ')
                {
                    afterHigh = false;   // other control characters take no width
                }
                else if (char.IsLowSurrogate(c) && afterHigh)
                {
                    afterHigh = false;   // second half of a pair: already counted
                }
                else
                {
                    column++;
                    afterHigh = char.IsHighSurrogate(c);
                }
            }
            Line = line;
            Column = column;
            _afterHighSurrogate = afterHigh;
        }
    }

    // A growable window over a TextReader. Index 0 is the start of the current token.
    // Chars are read on demand; Take() consumes from the front. The buffer only grows
    // when a single token (plus its lookahead/overrun) doesn't fit.
#if LUTHOR_RUNTIME_PUBLIC
    public sealed class LuthorCharWindow
#else
    internal sealed class LuthorCharWindow
#endif
    {
        readonly TextReader _reader;
        char[] _buf;
        int _start, _end;
        bool _eof;

        public LuthorCharWindow(TextReader reader, int capacity = 4096)
        {
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _buf = new char[capacity];
        }

        /// <summary>Char at offset from the token start, or -1 at end of input.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Peek(int offset)
            => _start + offset < _end ? _buf[_start + offset] : PeekSlow(offset);

        [MethodImpl(MethodImplOptions.NoInlining)]
        int PeekSlow(int offset)
        {
            while (_start + offset >= _end)
            {
                if (_eof) return -1;
                Fill();
            }
            return _buf[_start + offset];
        }

        void Fill()
        {
            if (_end == _buf.Length)
            {
                if (_start == 0)
                {
                    Array.Resize(ref _buf, _buf.Length * 2);
                }
                else
                {
                    int count = _end - _start;
                    Array.Copy(_buf, _start, _buf, 0, count);   // overlap-safe
                    _start = 0;
                    _end = count;
                }
            }
            int n = _reader.Read(_buf, _end, _buf.Length - _end);
            if (n == 0) _eof = true;
            else _end += n;
        }

        public string Take(int length)
        {
            string s = new string(_buf, _start, length);
            _start += length;
            return s;
        }
    }
}
