using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace LocalGameCatalog.Core
{
    public static class CatalogJsonl
    {
        public static IReadOnlyList<CatalogGame> Read(string path)
        {
            var games = new List<CatalogGame>();
            var lineNumber = 0;
            foreach (var line in File.ReadLines(path))
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                CatalogGame game;
                try
                {
                    game = CatalogJson.ReadGame(line);
                    CatalogValidation.EnsureValid(game);
                }
                catch (Exception exception) when (exception is CatalogValidationException || exception is InvalidDataException || exception is FormatException)
                {
                    throw new InvalidDataException("Invalid catalog line " + lineNumber.ToString(CultureInfo.InvariantCulture) + ": " + exception.Message, exception);
                }

                games.Add(game);
            }

            CatalogValidation.EnsureUniqueIds(games);
            return games;
        }

        public static void WriteAtomic(string path, IReadOnlyList<CatalogGame> games)
        {
            CatalogValidation.EnsureUniqueIds(games);
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(directory))
            {
                throw new InvalidDataException("Output directory could not be resolved.");
            }

            Directory.CreateDirectory(directory);
            var temporary = path + ".tmp";
            var builder = new StringBuilder();
            foreach (var game in games)
            {
                builder.Append(CatalogJson.WriteGame(game));
                builder.Append('\n');
            }

            try
            {
                File.WriteAllText(temporary, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                if (File.Exists(path))
                {
                    File.Replace(temporary, path, null);
                }
                else
                {
                    File.Move(temporary, path);
                }
            }
            catch
            {
                if (File.Exists(temporary))
                {
                    try
                    {
                        File.Delete(temporary);
                    }
                    catch
                    {
                        // Best-effort cleanup of temp file.
                    }
                }

                throw;
            }
        }
    }

    public static class CatalogMerge
    {
        public static IReadOnlyList<CatalogGame> PreserveFailures(
            IReadOnlyList<CatalogGame> previous,
            IReadOnlyDictionary<string, CatalogGame> succeededById,
            IReadOnlyList<string> requestedIds,
            ISet<string> failedIds)
        {
            var previousById = new Dictionary<string, CatalogGame>(StringComparer.Ordinal);
            foreach (var game in previous)
            {
                previousById[game.Id] = game;
            }

            var merged = new List<CatalogGame>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in requestedIds)
            {
                if (!seen.Add(id))
                {
                    continue;
                }

                if (succeededById.TryGetValue(id, out var succeeded))
                {
                    if (previousById.TryGetValue(id, out var existing))
                    {
                        merged.Add(PreserveInitialSeedFields(existing, succeeded));
                    }
                    else
                    {
                        merged.Add(succeeded);
                    }

                    continue;
                }

                if (failedIds.Contains(id) && previousById.TryGetValue(id, out var kept))
                {
                    merged.Add(kept);
                }
            }

            CatalogValidation.EnsureUniqueIds(merged);
            return merged;
        }

        public static IReadOnlyList<CatalogGame> MergeIncremental(
            IReadOnlyList<CatalogGame> previous,
            IReadOnlyDictionary<string, CatalogGame> succeededById,
            IReadOnlyList<string> requestedIds,
            ISet<string> failedIds)
        {
            var merged = new List<CatalogGame>();
            var emitted = new HashSet<string>(StringComparer.Ordinal);

            foreach (var existing in previous)
            {
                if (!emitted.Add(existing.Id))
                {
                    continue;
                }

                if (succeededById.TryGetValue(existing.Id, out var updated))
                {
                    merged.Add(PreserveInitialSeedFields(existing, updated));
                    continue;
                }

                // 未指定または取得失敗の既存レコードはそのまま保持する。
                merged.Add(existing);
            }

            foreach (var id in requestedIds)
            {
                if (!emitted.Add(id))
                {
                    continue;
                }

                if (succeededById.TryGetValue(id, out var added))
                {
                    merged.Add(added);
                }
            }

            CatalogValidation.EnsureUniqueIds(merged);
            return merged;
        }

        private static CatalogGame PreserveInitialSeedFields(CatalogGame existing, CatalogGame incoming)
        {
            return new CatalogGame
            {
                SchemaVersion = incoming.SchemaVersion,
                Source = incoming.Source,
                SourceId = incoming.SourceId,
                Id = incoming.Id,
                Name = incoming.Name,
                ProductUrl = incoming.ProductUrl,
                CoverImage = incoming.CoverImage,
                BackgroundImage = incoming.BackgroundImage,
                Developer = incoming.Developer,
                ReleaseDate = incoming.ReleaseDate,
                PurchaseDate = !string.IsNullOrWhiteSpace(incoming.PurchaseDate) ? incoming.PurchaseDate : existing.PurchaseDate,
                InitialUserScore = incoming.InitialUserScore ?? existing.InitialUserScore,
                InitialFavorite = incoming.InitialFavorite ?? existing.InitialFavorite,
                InitialCategories = incoming.InitialCategories != null && incoming.InitialCategories.Count > 0
                    ? incoming.InitialCategories
                    : existing.InitialCategories,
                InitialTags = incoming.InitialTags != null && incoming.InitialTags.Count > 0
                    ? incoming.InitialTags
                    : existing.InitialTags,
                InitialInstallDirectory = !string.IsNullOrWhiteSpace(incoming.InitialInstallDirectory)
                    ? incoming.InitialInstallDirectory
                    : existing.InitialInstallDirectory
            };
        }
    }

    internal static class CatalogJson
    {
        public static string WriteGame(CatalogGame game)
        {
            var builder = new StringBuilder();
            builder.Append('{');
            AppendProperty(builder, "schemaVersion", game.SchemaVersion.ToString(CultureInfo.InvariantCulture), first: true, quote: false);
            AppendProperty(builder, "source", game.Source, first: false, quote: true);
            AppendProperty(builder, "sourceId", game.SourceId, first: false, quote: true);
            AppendProperty(builder, "id", game.Id, first: false, quote: true);
            AppendProperty(builder, "name", game.Name, first: false, quote: true);
            AppendProperty(builder, "productUrl", game.ProductUrl, first: false, quote: true);
            AppendProperty(builder, "coverImage", game.CoverImage ?? "", first: false, quote: true);
            if (!string.IsNullOrWhiteSpace(game.BackgroundImage))
            {
                AppendProperty(builder, "backgroundImage", game.BackgroundImage, first: false, quote: true);
            }

            if (!string.IsNullOrWhiteSpace(game.Developer))
            {
                AppendProperty(builder, "developer", game.Developer!, first: false, quote: true);
            }

            if (!string.IsNullOrWhiteSpace(game.ReleaseDate))
            {
                AppendProperty(builder, "releaseDate", game.ReleaseDate!, first: false, quote: true);
            }

            if (!string.IsNullOrWhiteSpace(game.PurchaseDate))
            {
                AppendProperty(builder, "purchaseDate", game.PurchaseDate!, first: false, quote: true);
            }

            if (game.InitialUserScore.HasValue)
            {
                AppendProperty(builder, "initialUserScore", game.InitialUserScore.Value.ToString(CultureInfo.InvariantCulture), first: false, quote: false);
            }

            if (game.InitialFavorite.HasValue)
            {
                AppendProperty(builder, "initialFavorite", game.InitialFavorite.Value ? "true" : "false", first: false, quote: false);
            }

            if (game.InitialCategories != null && game.InitialCategories.Count > 0)
            {
                AppendStringArray(builder, "initialCategories", game.InitialCategories);
            }

            if (game.InitialTags != null && game.InitialTags.Count > 0)
            {
                AppendStringArray(builder, "initialTags", game.InitialTags);
            }

            if (!string.IsNullOrWhiteSpace(game.InitialInstallDirectory))
            {
                AppendProperty(builder, "initialInstallDirectory", game.InitialInstallDirectory!, first: false, quote: true);
            }

            builder.Append('}');
            return builder.ToString();
        }

        public static CatalogGame ReadGame(string line)
        {
            var parser = new JsonObjectReader(line);
            var values = parser.ReadFlatObject();
            var game = new CatalogGame
            {
                SchemaVersion = RequireInt(values, "schemaVersion"),
                Source = RequireString(values, "source"),
                SourceId = RequireString(values, "sourceId"),
                Id = RequireString(values, "id"),
                Name = RequireString(values, "name"),
                ProductUrl = RequireString(values, "productUrl"),
                CoverImage = OptionalString(values, "coverImage") ?? "",
                BackgroundImage = OptionalString(values, "backgroundImage") ?? "",
                Developer = OptionalString(values, "developer"),
                ReleaseDate = OptionalString(values, "releaseDate"),
                PurchaseDate = OptionalString(values, "purchaseDate"),
                InitialUserScore = OptionalInt(values, "initialUserScore"),
                InitialFavorite = OptionalBool(values, "initialFavorite"),
                InitialCategories = OptionalStringArray(values, "initialCategories"),
                InitialTags = OptionalStringArray(values, "initialTags"),
                InitialInstallDirectory = OptionalString(values, "initialInstallDirectory")
            };
            return game;
        }

        private static void AppendProperty(StringBuilder builder, string name, string value, bool first, bool quote)
        {
            if (!first)
            {
                builder.Append(',');
            }

            builder.Append('"').Append(name).Append("\":");
            if (quote)
            {
                builder.Append(Quote(value));
            }
            else
            {
                builder.Append(value);
            }
        }

        private static void AppendStringArray(StringBuilder builder, string name, IReadOnlyList<string> items)
        {
            builder.Append(",\"").Append(name).Append("\":[");
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                builder.Append(Quote(items[i]));
            }

            builder.Append(']');
        }

        private static string Quote(string value)
        {
            var builder = new StringBuilder(value.Length + 2);
            builder.Append('"');
            foreach (var ch in value)
            {
                switch (ch)
                {
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (ch < 0x20)
                        {
                            builder.Append("\\u");
                            builder.Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(ch);
                        }

                        break;
                }
            }

            builder.Append('"');
            return builder.ToString();
        }

        private static string RequireString(IReadOnlyDictionary<string, JsonParsedValue> values, string name)
        {
            if (!values.TryGetValue(name, out var value) || value.Kind != JsonValueKindSimple.String)
            {
                throw new InvalidDataException("Missing or non-string " + name + ".");
            }

            return value.StringValue!;
        }

        private static string? OptionalString(IReadOnlyDictionary<string, JsonParsedValue> values, string name)
        {
            if (!values.TryGetValue(name, out var value) || value.Kind == JsonValueKindSimple.Null)
            {
                return null;
            }

            if (value.Kind != JsonValueKindSimple.String)
            {
                throw new InvalidDataException(name + " must be a string.");
            }

            return value.StringValue;
        }

        private static int RequireInt(IReadOnlyDictionary<string, JsonParsedValue> values, string name)
        {
            if (!values.TryGetValue(name, out var value) || value.Kind != JsonValueKindSimple.Number)
            {
                throw new InvalidDataException(name + " must be an integer.");
            }

            if (!int.TryParse(value.StringValue, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                throw new InvalidDataException(name + " must be an integer.");
            }

            return number;
        }

        private static int? OptionalInt(IReadOnlyDictionary<string, JsonParsedValue> values, string name)
        {
            if (!values.TryGetValue(name, out var value) || value.Kind == JsonValueKindSimple.Null)
            {
                return null;
            }

            if (value.Kind != JsonValueKindSimple.Number || !int.TryParse(value.StringValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
            {
                throw new InvalidDataException(name + " must be an integer.");
            }

            return number;
        }

        private static bool? OptionalBool(IReadOnlyDictionary<string, JsonParsedValue> values, string name)
        {
            if (!values.TryGetValue(name, out var value) || value.Kind == JsonValueKindSimple.Null)
            {
                return null;
            }

            if (value.Kind != JsonValueKindSimple.Boolean)
            {
                throw new InvalidDataException(name + " must be a boolean.");
            }

            return value.BoolValue;
        }

        private static IReadOnlyList<string> OptionalStringArray(IReadOnlyDictionary<string, JsonParsedValue> values, string name)
        {
            if (!values.TryGetValue(name, out var value) || value.Kind == JsonValueKindSimple.Null)
            {
                return Array.Empty<string>();
            }

            if (value.Kind != JsonValueKindSimple.StringArray)
            {
                throw new InvalidDataException(name + " must be an array of strings.");
            }

            return value.ArrayValue!;
        }
    }

    internal enum JsonValueKindSimple
    {
        Null,
        String,
        Number,
        Boolean,
        StringArray
    }

    internal readonly struct JsonParsedValue
    {
        public JsonParsedValue(JsonValueKindSimple kind, string? stringValue = null, bool boolValue = false, IReadOnlyList<string>? arrayValue = null)
        {
            Kind = kind;
            StringValue = stringValue;
            BoolValue = boolValue;
            ArrayValue = arrayValue;
        }

        public JsonValueKindSimple Kind { get; }

        public string? StringValue { get; }

        public bool BoolValue { get; }

        public IReadOnlyList<string>? ArrayValue { get; }
    }

    internal sealed class JsonObjectReader
    {
        private readonly string text;
        private int index;

        public JsonObjectReader(string text)
        {
            this.text = text ?? throw new ArgumentNullException(nameof(text));
        }

        public Dictionary<string, JsonParsedValue> ReadFlatObject()
        {
            SkipWhite();
            Expect('{');
            var values = new Dictionary<string, JsonParsedValue>(StringComparer.Ordinal);
            SkipWhite();
            if (Peek() == '}')
            {
                index++;
                SkipWhite();
                if (index != text.Length)
                {
                    throw new InvalidDataException("Unexpected trailing data in catalog JSON.");
                }

                return values;
            }

            while (true)
            {
                SkipWhite();
                var name = ReadString();
                SkipWhite();
                Expect(':');
                SkipWhite();
                values[name] = ReadValue();
                SkipWhite();
                var next = Read();
                if (next == '}')
                {
                    break;
                }

                if (next != ',')
                {
                    throw new InvalidDataException("Expected a comma in catalog JSON.");
                }
            }

            SkipWhite();
            if (index != text.Length)
            {
                throw new InvalidDataException("Unexpected trailing data in catalog JSON.");
            }

            return values;
        }

        private JsonParsedValue ReadValue()
        {
            var current = Peek();
            if (current == '"')
            {
                return new JsonParsedValue(JsonValueKindSimple.String, stringValue: ReadString());
            }

            if (current == '[')
            {
                return new JsonParsedValue(JsonValueKindSimple.StringArray, arrayValue: ReadStringArray());
            }

            var start = index;
            while (index < text.Length)
            {
                var ch = text[index];
                if (ch == ',' || ch == '}' || ch == ']' || char.IsWhiteSpace(ch))
                {
                    break;
                }

                index++;
            }

            if (start == index)
            {
                throw new InvalidDataException("Missing JSON value.");
            }

            var raw = text.Substring(start, index - start);
            if (raw == "null")
            {
                return new JsonParsedValue(JsonValueKindSimple.Null);
            }

            if (raw == "true")
            {
                return new JsonParsedValue(JsonValueKindSimple.Boolean, boolValue: true);
            }

            if (raw == "false")
            {
                return new JsonParsedValue(JsonValueKindSimple.Boolean, boolValue: false);
            }

            if (IsIntegerLiteral(raw))
            {
                return new JsonParsedValue(JsonValueKindSimple.Number, stringValue: raw);
            }

            throw new InvalidDataException("Unsupported JSON value: " + raw);
        }

        private IReadOnlyList<string> ReadStringArray()
        {
            Expect('[');
            SkipWhite();
            var items = new List<string>();
            if (Peek() == ']')
            {
                index++;
                return items;
            }

            while (true)
            {
                SkipWhite();
                if (Peek() != '"')
                {
                    throw new InvalidDataException("Array elements must be strings.");
                }

                items.Add(ReadString());
                SkipWhite();
                var next = Read();
                if (next == ']')
                {
                    return items;
                }

                if (next != ',')
                {
                    throw new InvalidDataException("Expected ',' or ']' in JSON array.");
                }
            }
        }

        private static bool IsIntegerLiteral(string raw)
        {
            if (raw.Length == 0)
            {
                return false;
            }

            var start = raw[0] == '-' ? 1 : 0;
            if (start >= raw.Length)
            {
                return false;
            }

            for (var i = start; i < raw.Length; i++)
            {
                if (raw[i] < '0' || raw[i] > '9')
                {
                    return false;
                }
            }

            return true;
        }

        private string ReadString()
        {
            Expect('"');
            var builder = new StringBuilder();
            while (index < text.Length)
            {
                var ch = Read();
                if (ch == '"')
                {
                    return builder.ToString();
                }

                if (ch != '\\')
                {
                    builder.Append(ch);
                    continue;
                }

                if (index >= text.Length)
                {
                    throw new InvalidDataException("Unfinished escape in catalog JSON.");
                }

                var escaped = Read();
                switch (escaped)
                {
                    case '"':
                    case '\\':
                    case '/':
                        builder.Append(escaped);
                        break;
                    case 'b':
                        builder.Append('\b');
                        break;
                    case 'f':
                        builder.Append('\f');
                        break;
                    case 'n':
                        builder.Append('\n');
                        break;
                    case 'r':
                        builder.Append('\r');
                        break;
                    case 't':
                        builder.Append('\t');
                        break;
                    case 'u':
                        builder.Append(ReadHex());
                        break;
                    default:
                        throw new InvalidDataException("Unsupported escape in catalog JSON.");
                }
            }

            throw new InvalidDataException("Unfinished string in catalog JSON.");
        }

        private char ReadHex()
        {
            if (index + 4 > text.Length)
            {
                throw new InvalidDataException("Unfinished unicode escape in catalog JSON.");
            }

            var hex = text.Substring(index, 4);
            index += 4;
            if (!ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            {
                throw new InvalidDataException("Invalid unicode escape in catalog JSON.");
            }

            return (char)value;
        }

        private void SkipWhite()
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }
        }

        private char Peek()
        {
            if (index >= text.Length)
            {
                throw new InvalidDataException("Unexpected end of catalog JSON.");
            }

            return text[index];
        }

        private char Read()
        {
            var ch = Peek();
            index++;
            return ch;
        }

        private void Expect(char expected)
        {
            var actual = Read();
            if (actual != expected)
            {
                throw new InvalidDataException("Expected '" + expected + "' in catalog JSON.");
            }
        }
    }
}
