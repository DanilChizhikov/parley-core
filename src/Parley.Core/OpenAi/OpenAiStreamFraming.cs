using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.OpenAi
{
    internal sealed class OpenAiStreamFraming
    {
        private readonly StringBuilder _line = new();
        private readonly StringBuilder _data = new();
        private bool _previousCarriageReturn;
        private Framing _framing;

        public OpenAiStreamFraming(string? mediaType)
        {
            _framing = mediaType?.ToLowerInvariant() switch
            {
                "text/event-stream" => Framing.Sse,
                "application/x-ndjson" or "application/ndjson" => Framing.Ndjson,
                _ => Framing.Undetermined
            };
        }

        public bool IsDone { get; private set; }
        public bool RequiresTerminalMarker => _framing == Framing.Sse;

        public List<JObject> Feed(char[] buffer, int count)
        {
            var packets = new List<JObject>();
            for (var i = 0; i < count && !IsDone; i++)
            {
                var character = buffer[i];
                var pairedNewline = character == '\n' && _previousCarriageReturn;
                _previousCarriageReturn = character == '\r';
                if (pairedNewline)
                {
                    continue;
                }

                if (character == '\r' || character == '\n')
                {
                    ProcessLine(packets);
                    continue;
                }

                _line.Append(character);
            }

            if (count == 0 && !IsDone)
            {
                ProcessLine(packets);
                Dispatch(packets, true);
            }

            return packets;
        }

        private void ProcessLine(List<JObject> packets)
        {
            var line = _line.ToString().TrimStart();
            _line.Clear();
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                SetFraming(Framing.Sse);
                if (_data.Length > 0)
                {
                    _data.Append('\n');
                }

                var data = line.Substring(5).TrimStart();
                _data.Append(data);
                Dispatch(packets, false);
            }
            else if (line.Length == 0)
            {
                Dispatch(packets, true);
            }
            else if (line.StartsWith("{", StringComparison.Ordinal) || line == "[DONE]")
            {
                SetFraming(Framing.Ndjson);
                _data.Append(line);
                Dispatch(packets, true);
            }
            else if (line.StartsWith(":", StringComparison.Ordinal)
                || line.StartsWith("event:", StringComparison.Ordinal)
                || line.StartsWith("id:", StringComparison.Ordinal)
                || line.StartsWith("retry:", StringComparison.Ordinal))
            {
                SetFraming(Framing.Sse);
            }
            else
            {
                throw new JsonReaderException("Unexpected completion stream framing.");
            }
        }

        private void SetFraming(Framing framing)
        {
            if (_framing != Framing.Undetermined && _framing != framing)
            {
                throw new JsonReaderException("Inconsistent completion stream framing.");
            }

            _framing = framing;
        }

        private void Dispatch(List<JObject> packets, bool requireComplete)
        {
            if (_data.Length == 0)
            {
                return;
            }

            var data = _data.ToString();
            if (data.Trim() == "[DONE]")
            {
                IsDone = true;
                _data.Clear();
                return;
            }

            try
            {
                var packet = OpenAiJson.ParseObject(data);
                packets.Add(packet);
                _data.Clear();
            }
            catch (JsonException) when (!requireComplete)
            {
            }
        }

        private enum Framing
        {
            Undetermined,
            Sse,
            Ndjson
        }
    }
}
