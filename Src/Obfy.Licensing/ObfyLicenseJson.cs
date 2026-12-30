using System.Globalization;
using System.Text;

namespace Obfy.Licensing;

/// <summary>
/// Minimal, deterministic, zero-dependency JSON serializer/parser for <see cref="ObfyLicensePayload"/>
/// so <c>Obfy.Licensing</c> carries zero NuGet dependencies on <c>netstandard2.0</c>.
/// </summary>
internal static class ObfyLicenseJson
{
    public static string Serialize(ObfyLicensePayload payload)
    {
        var sb = new StringBuilder(256);
        sb.Append('{');
        var first = true;

        void WriteProp(string name)
        {
            if (!first) sb.Append(',');
            first = false;
            WriteString(sb, name);
            sb.Append(':');
        }

        WriteProp("v");
        sb.Append(payload.Version.ToString(CultureInfo.InvariantCulture));

        if (!string.IsNullOrEmpty(payload.Id))
        {
            WriteProp("id");
            WriteString(sb, payload.Id);
        }

        WriteProp("product");
        WriteString(sb, payload.Product ?? string.Empty);

        if (!string.IsNullOrEmpty(payload.Customer))
        {
            WriteProp("customer");
            WriteString(sb, payload.Customer!);
        }

        if (!string.IsNullOrEmpty(payload.Email))
        {
            WriteProp("email");
            WriteString(sb, payload.Email!);
        }

        if (payload.IssuedUtc.HasValue)
        {
            WriteProp("issuedUtc");
            WriteString(sb, payload.IssuedUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        }

        if (payload.ExpiresUtc.HasValue)
        {
            WriteProp("expiresUtc");
            WriteString(sb, payload.ExpiresUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        }

        if (payload.MaxMajorVersion.HasValue)
        {
            WriteProp("maxMajorVersion");
            sb.Append(payload.MaxMajorVersion.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (payload.Features is { Count: > 0 })
        {
            WriteProp("features");
            sb.Append('[');
            for (var i = 0; i < payload.Features.Count; i++)
            {
                if (i > 0) sb.Append(',');
                WriteString(sb, payload.Features[i]);
            }
            sb.Append(']');
        }

        if (!string.IsNullOrEmpty(payload.HardwareId))
        {
            WriteProp("hwid");
            WriteString(sb, payload.HardwareId!);
        }

        if (payload.Metadata is { Count: > 0 })
        {
            WriteProp("meta");
            sb.Append('{');
            var firstMeta = true;
            var keys = new List<string>(payload.Metadata.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                if (!firstMeta) sb.Append(',');
                firstMeta = false;
                WriteString(sb, key);
                sb.Append(':');
                WriteString(sb, payload.Metadata[key] ?? string.Empty);
            }
            sb.Append('}');
        }

        sb.Append('}');
        return sb.ToString();
    }

    public static ObfyLicensePayload Deserialize(string json)
    {
        var reader = new JsonCursor(json);
        reader.Expect('{');
        var payload = new ObfyLicensePayload();

        reader.SkipWhitespace();
        if (reader.Peek() == '}')
        {
            reader.ReadChar();
            return payload;
        }

        while (true)
        {
            var key = reader.ReadString();
            reader.Expect(':');

            switch (key)
            {
                case "v":
                    payload.Version = reader.ReadInt32();
                    break;
                case "id":
                    payload.Id = reader.ReadNullableString() ?? string.Empty;
                    break;
                case "product":
                    payload.Product = reader.ReadNullableString() ?? string.Empty;
                    break;
                case "customer":
                    payload.Customer = reader.ReadNullableString();
                    break;
                case "email":
                    payload.Email = reader.ReadNullableString();
                    break;
                case "issuedUtc":
                    payload.IssuedUtc = ParseOptionalDate(reader.ReadNullableString());
                    break;
                case "expiresUtc":
                    payload.ExpiresUtc = ParseOptionalDate(reader.ReadNullableString());
                    break;
                case "maxMajorVersion":
                    payload.MaxMajorVersion = reader.ReadNullableInt32();
                    break;
                case "features":
                    payload.Features = reader.ReadStringArray();
                    break;
                case "hwid":
                    payload.HardwareId = reader.ReadNullableString();
                    break;
                case "meta":
                    payload.Metadata = reader.ReadStringDictionary();
                    break;
                default:
                    reader.SkipValue();
                    break;
            }

            reader.SkipWhitespace();
            var next = reader.ReadChar();
            if (next == '}') break;
            if (next != ',') throw new FormatException("Expected ',' or '}' in license JSON.");
        }

        return payload;
    }

    private static DateTimeOffset? ParseOptionalDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        if (!DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            throw new FormatException($"Invalid UTC date in license payload: '{text}'.");
        }

        return dto;
    }

    private static void WriteString(StringBuilder sb, string value)
    {
        sb.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    private struct JsonCursor
    {
        private readonly string _text;
        private int _pos;

        public JsonCursor(string text)
        {
            _text = text ?? throw new FormatException("License JSON is null.");
            _pos = 0;
        }

        public void SkipWhitespace()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos]))
                _pos++;
        }

        public char Peek()
        {
            SkipWhitespace();
            if (_pos >= _text.Length)
                throw new FormatException("Unexpected end of license JSON.");
            return _text[_pos];
        }

        public char ReadChar()
        {
            SkipWhitespace();
            if (_pos >= _text.Length)
                throw new FormatException("Unexpected end of license JSON.");
            return _text[_pos++];
        }

        public void Expect(char expected)
        {
            var actual = ReadChar();
            if (actual != expected)
                throw new FormatException($"Expected '{expected}' but found '{actual}' in license JSON.");
        }

        public string? ReadNullableString()
        {
            if (Peek() == 'n')
            {
                ConsumeLiteral("null");
                return null;
            }
            return ReadString();
        }

        public string ReadString()
        {
            Expect('"');
            var sb = new StringBuilder();
            while (_pos < _text.Length)
            {
                var c = _text[_pos++];
                if (c == '"')
                    return sb.ToString();
                if (c == '\\')
                {
                    if (_pos >= _text.Length)
                        throw new FormatException("Unterminated escape in license JSON.");
                    var esc = _text[_pos++];
                    switch (esc)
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
                            if (_pos + 4 > _text.Length)
                                throw new FormatException("Invalid unicode escape in license JSON.");
                            var hex = _text.Substring(_pos, 4);
                            sb.Append((char)int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                            _pos += 4;
                            break;
                        default:
                            throw new FormatException($"Unknown JSON escape '\\{esc}'.");
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            throw new FormatException("Unterminated string in license JSON.");
        }

        public int? ReadNullableInt32()
        {
            if (Peek() == 'n')
            {
                ConsumeLiteral("null");
                return null;
            }
            return ReadInt32();
        }

        public int ReadInt32()
        {
            SkipWhitespace();
            var start = _pos;
            if (_pos < _text.Length && _text[_pos] == '-')
                _pos++;
            while (_pos < _text.Length && char.IsDigit(_text[_pos]))
                _pos++;
            if (_pos == start)
                throw new FormatException("Expected integer in license JSON.");
            return int.Parse(_text.Substring(start, _pos - start), CultureInfo.InvariantCulture);
        }

        public List<string> ReadStringArray()
        {
            var list = new List<string>();
            if (Peek() == 'n')
            {
                ConsumeLiteral("null");
                return list;
            }

            Expect('[');
            if (Peek() == ']')
            {
                ReadChar();
                return list;
            }

            while (true)
            {
                var item = ReadNullableString();
                if (!string.IsNullOrWhiteSpace(item))
                    list.Add(item!);

                var next = ReadChar();
                if (next == ']') break;
                if (next != ',') throw new FormatException("Expected ',' or ']' in features array.");
            }

            return list;
        }

        public Dictionary<string, string> ReadStringDictionary()
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Peek() == 'n')
            {
                ConsumeLiteral("null");
                return dict;
            }

            Expect('{');
            if (Peek() == '}')
            {
                ReadChar();
                return dict;
            }

            while (true)
            {
                var k = ReadString();
                Expect(':');
                var v = ReadNullableString() ?? string.Empty;
                dict[k] = v;

                var next = ReadChar();
                if (next == '}') break;
                if (next != ',') throw new FormatException("Expected ',' or '}' in metadata object.");
            }

            return dict;
        }

        public void SkipValue()
        {
            var c = Peek();
            if (c == '"') { ReadString(); return; }
            if (c == '{')
            {
                ReadChar();
                if (Peek() == '}') { ReadChar(); return; }
                while (true)
                {
                    ReadString();
                    Expect(':');
                    SkipValue();
                    var next = ReadChar();
                    if (next == '}') return;
                    if (next != ',') throw new FormatException("Invalid object in license JSON.");
                }
            }
            if (c == '[')
            {
                ReadChar();
                if (Peek() == ']') { ReadChar(); return; }
                while (true)
                {
                    SkipValue();
                    var next = ReadChar();
                    if (next == ']') return;
                    if (next != ',') throw new FormatException("Invalid array in license JSON.");
                }
            }
            if (c == 't') { ConsumeLiteral("true"); return; }
            if (c == 'f') { ConsumeLiteral("false"); return; }
            if (c == 'n') { ConsumeLiteral("null"); return; }
            while (_pos < _text.Length && ",}] \t\r\n".IndexOf(_text[_pos]) < 0)
                _pos++;
        }

        private void ConsumeLiteral(string literal)
        {
            SkipWhitespace();
            if (_pos + literal.Length > _text.Length ||
                string.CompareOrdinal(_text, _pos, literal, 0, literal.Length) != 0)
            {
                throw new FormatException($"Expected '{literal}' in license JSON.");
            }
            _pos += literal.Length;
        }
    }
}
