using System.Text;

namespace AiProviderRouter.Core.Sessions;

/// <summary>
/// Incrementally splits a server-sent-events byte stream into event payloads while the
/// original bytes are forwarded untouched to the client.
/// </summary>
public sealed class SseEventAccumulator
{
    private readonly List<byte> _line = new();
    private readonly StringBuilder _data = new();
    private bool _hasData;

    public void Feed(ReadOnlySpan<byte> chunk, Action<string> onEvent)
    {
        foreach (var b in chunk)
        {
            if (b == (byte)'\n')
            {
                ProcessLine(onEvent);
            }
            else
            {
                _line.Add(b);
            }
        }
    }

    public void Complete(Action<string> onEvent)
    {
        if (_line.Count > 0)
        {
            ProcessLine(onEvent);
        }

        Dispatch(onEvent);
    }

    private void ProcessLine(Action<string> onEvent)
    {
        var length = _line.Count;
        if (length > 0 && _line[length - 1] == (byte)'\r')
        {
            length--;
        }

        if (length == 0)
        {
            Dispatch(onEvent);
            _line.Clear();
            return;
        }

        var lineBytes = new byte[length];
        _line.CopyTo(0, lineBytes, 0, length);
        _line.Clear();

        // Strip a UTF-8 BOM on the first line, if present.
        var start = 0;
        if (length >= 3 && lineBytes[0] == 0xEF && lineBytes[1] == 0xBB && lineBytes[2] == 0xBF)
        {
            start = 3;
        }

        var line = Encoding.UTF8.GetString(lineBytes, start, length - start);
        if (line.StartsWith("data:", StringComparison.Ordinal))
        {
            var value = line.AsSpan(5);
            if (value.Length > 0 && value[0] == ' ')
            {
                value = value[1..];
            }

            if (_hasData)
            {
                _data.Append('\n');
            }

            _data.Append(value);
            _hasData = true;
        }
    }

    private void Dispatch(Action<string> onEvent)
    {
        if (!_hasData)
        {
            return;
        }

        var payload = _data.ToString().Trim();
        _data.Clear();
        _hasData = false;
        if (payload.Length > 0)
        {
            onEvent(payload);
        }
    }
}
