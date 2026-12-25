using System.Globalization;
using System.Text;

namespace DocMind.Application.Services;

/// <summary>
/// Stateful streaming filter that removes standalone out-of-range citation brackets ([0] or [k] with k &gt; maxCitationIndex)
/// across arbitrary token chunk boundaries while preserving code blocks, array subscripts (arr[99]), and Markdown links ([2](url)).
/// </summary>
public sealed class StreamingCitationFilter(int maxCitationIndex)
{
    private const int MaxDigits = 6;

    private enum BufferState { Normal, CollectingDigits, AfterClosingBracket }

    private BufferState _state = BufferState.Normal;
    private readonly StringBuilder _buffer = new(10);
    private int _digitCount;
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
            if (IsInRangeCitation())
                EmitString(output, _buffer.ToString());
            _buffer.Clear();
            _digitCount = 0;
            _state = BufferState.Normal;
        }
        else if (_state == BufferState.CollectingDigits)
        {
            EmitString(output, _buffer.ToString());
            _buffer.Clear();
            _digitCount = 0;
            _state = BufferState.Normal;
        }
        return output.ToString();
    }

    private void ProcessChar(char ch, StringBuilder output)
    {
        if (_state == BufferState.CollectingDigits)
        {
            if (ch is >= '0' and <= '9' && _digitCount < MaxDigits)
            {
                _buffer.Append(ch);
                _digitCount++;
                return;
            }
            if (ch == ']' && _digitCount >= 1)
            {
                _buffer.Append(']');
                _state = BufferState.AfterClosingBracket;
                return;
            }

            EmitString(output, _buffer.ToString());
            _buffer.Clear();
            _digitCount = 0;
            _state = BufferState.Normal;
            // Fall through to process current char normally.
        }
        else if (_state == BufferState.AfterClosingBracket)
        {
            if (ch == '(')
            {
                EmitString(output, _buffer.ToString());
                _buffer.Clear();
                _digitCount = 0;
                _state = BufferState.Normal;
                EmitChar(output, '(');
                return;
            }

            if (IsInRangeCitation())
                EmitString(output, _buffer.ToString());
            _buffer.Clear();
            _digitCount = 0;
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
            _digitCount = 0;
            _state = BufferState.CollectingDigits;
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

    private bool IsInRangeCitation()
    {
        if (_buffer.Length < 3 || _buffer[0] != '[' || _buffer[^1] != ']') return true;
        var span = _buffer.ToString(1, _buffer.Length - 2);
        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value >= 1 && value <= maxCitationIndex;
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
