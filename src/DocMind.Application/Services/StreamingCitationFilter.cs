using System.Globalization;
using System.Text;

namespace DocMind.Application.Services;

/// <summary>
/// Stateful streaming filter that removes standalone out-of-range citation brackets ([0] or [k] with k &gt; maxCitationIndex)
/// across arbitrary token chunk boundaries while preserving code blocks, array subscripts (arr[99]), and Markdown links ([2](url)).
/// </summary>
public sealed class StreamingCitationFilter(int maxCitationIndex)
{
    private const int MaxBracketLength = 64;

    private enum BufferState { Normal, CollectingCitation, AfterClosingBracket }

    private BufferState _state = BufferState.Normal;
    private readonly StringBuilder _buffer = new(16);
    private bool _hasDigit;
    private bool _inFencedCode;
    private bool _inInlineCode;
    private int _backtickRun;
    private char _lastEmittedChar;

    public string Process(string? delta)
    {
        if (string.IsNullOrEmpty(delta)) return string.Empty;

        var output = new StringBuilder(delta.Length);
        foreach (var ch in delta)
        {
            ProcessChar(ch, output);
        }
        return output.ToString();
    }

    public string Flush()
    {
        var output = new StringBuilder();
        FlushBacktickRun(output);
        if (_state == BufferState.AfterClosingBracket)
        {
            EmitFilteredCitation(output);
            _buffer.Clear();
            _hasDigit = false;
            _state = BufferState.Normal;
        }
        else if (_state == BufferState.CollectingCitation)
        {
            EmitString(output, _buffer.ToString());
            _buffer.Clear();
            _hasDigit = false;
            _state = BufferState.Normal;
        }
        return output.ToString();
    }

    private void ProcessChar(char ch, StringBuilder output)
    {
        if (_state == BufferState.CollectingCitation)
        {
            if ((ch is >= '0' and <= '9' or ',' or ' ') && _buffer.Length < MaxBracketLength)
            {
                _buffer.Append(ch);
                if (ch is >= '0' and <= '9') _hasDigit = true;
                return;
            }
            if (ch == ']' && _hasDigit)
            {
                _buffer.Append(']');
                _state = BufferState.AfterClosingBracket;
                return;
            }

            EmitString(output, _buffer.ToString());
            _buffer.Clear();
            _hasDigit = false;
            _state = BufferState.Normal;
            // Fall through to process current char normally.
        }
        else if (_state == BufferState.AfterClosingBracket)
        {
            if (ch == '(')
            {
                EmitString(output, _buffer.ToString());
                _buffer.Clear();
                _hasDigit = false;
                _state = BufferState.Normal;
                EmitChar(output, '(');
                return;
            }

            EmitFilteredCitation(output);
            _buffer.Clear();
            _hasDigit = false;
            _state = BufferState.Normal;
            // Fall through to process current char normally.
        }

        if (ch == '`')
        {
            _backtickRun++;
            return;
        }

        FlushBacktickRun(output);

        if (!_inFencedCode && !_inInlineCode && ch == '['
            && !char.IsLetterOrDigit(_lastEmittedChar) && _lastEmittedChar != '_')
        {
            _buffer.Append('[');
            _hasDigit = false;
            _state = BufferState.CollectingCitation;
            return;
        }

        EmitChar(output, ch);
    }

    private void FlushBacktickRun(StringBuilder output)
    {
        if (_backtickRun == 0) return;

        if (_backtickRun >= 3)
        {
            _inFencedCode = !_inFencedCode;
            if (_inFencedCode) _inInlineCode = false;
        }
        else if (!_inFencedCode)
        {
            _inInlineCode = !_inInlineCode;
        }

        for (var i = 0; i < _backtickRun; i++)
            EmitChar(output, '`');
        _backtickRun = 0;
    }

    private void EmitFilteredCitation(StringBuilder output)
    {
        if (_buffer.Length < 3 || _buffer[0] != '[' || _buffer[^1] != ']')
        {
            EmitString(output, _buffer.ToString());
            return;
        }

        var raw = _buffer.ToString();
        var inner = raw[1..^1];
        if (!inner.Contains(','))
        {
            if (int.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out var single))
            {
                if (single >= 1 && single <= maxCitationIndex)
                    EmitString(output, raw);
            }
            else
            {
                EmitString(output, raw);
            }
            return;
        }

        var parts = inner.Split(',');
        var valid = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            var trimmed = part.Trim();
            if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                // Not a pure numeric citation list (e.g. prose inside brackets) — emit unchanged.
                EmitString(output, raw);
                return;
            }
            if (value >= 1 && value <= maxCitationIndex)
                valid.Add(trimmed);
        }

        if (valid.Count > 0)
            EmitString(output, $"[{string.Join(", ", valid)}]");
    }

    private void EmitChar(StringBuilder output, char ch)
    {
        output.Append(ch);
        _lastEmittedChar = ch;
    }

    private void EmitString(StringBuilder output, string text)
    {
        if (text.Length == 0) return;
        output.Append(text);
        _lastEmittedChar = text[^1];
    }
}
