using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using InstallerBuilder.App.Models;

namespace InstallerBuilder.App.Services;

public sealed class RegistryImportException(int line, string message)
    : FormatException(line > 0 ? $"Строка {line}: {message}" : message)
{
    public int Line { get; } = line;
}

public sealed record ImportedRegistryEntry(RegistrySetting Setting, int Line);

// Читает .reg как данные. Не запускает файл и не обращается к Windows Registry.
public static class RegistryImportService
{
    public const int MaximumFileBytes = 4 * 1024 * 1024;
    public const int MaximumEntries = 5000;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);

    public static IReadOnlyList<ImportedRegistryEntry> Load(string path)
    {
        // Запрещаем совместную запись: файл не должен меняться между проверкой размера и чтением.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumFileBytes)
            throw new RegistryImportException(0, "Файл .reg слишком большой. Максимальный размер — 4 МиБ.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return Parse(DecodeFile(bytes));
    }

    public static IReadOnlyList<ImportedRegistryEntry> Parse(string text)
    {
        if (text.Length > MaximumFileBytes)
            throw new RegistryImportException(0, "Текст .reg слишком большой. Максимальный размер — 4 МиБ.");
        var entries = new List<ImportedRegistryEntry>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(text.TrimStart('\uFEFF'));
        var lineNumber = 0;
        var headerFound = false;
        var legacy = false;
        string? hive = null, key = null;
        var sectionLine = 0;
        var sectionHasValues = false;
        string? physical;
        while ((physical = reader.ReadLine()) is not null)
        {
            lineNumber++;
            var line = StripComment(physical).Trim();
            if (line.Length == 0) continue;
            if (!headerFound)
            {
                legacy = line.Equals("REGEDIT4", StringComparison.OrdinalIgnoreCase);
                if (!legacy && !line.Equals("Windows Registry Editor Version 5.00", StringComparison.OrdinalIgnoreCase))
                    throw Error(lineNumber, "Ожидается заголовок Windows Registry Editor Version 5.00 или REGEDIT4.");
                headerFound = true;
                continue;
            }
            if (line.StartsWith('['))
            {
                if (sectionLine != 0 && !sectionHasValues) throw EmptySection(sectionLine);
                if (!line.EndsWith(']')) throw Error(lineNumber, "Раздел должен заканчиваться символом ].");
                var section = line[1..^1];
                if (section.StartsWith('-')) throw Error(lineNumber, "Удаление разделов не поддерживается моделью проекта.");
                var split = section.IndexOf('\\');
                if (split < 1) throw Error(lineNumber, "Укажите ветку и путь раздела, например HKEY_CURRENT_USER\\Software\\Demo.");
                hive = section[..split].ToUpperInvariant() switch
                {
                    "HKEY_CURRENT_USER" or "HKCU" => "HKCU",
                    "HKEY_LOCAL_MACHINE" or "HKLM" => "HKLM",
                    _ => throw Error(lineNumber, "Поддерживаются только ветки HKCU и HKLM.")
                };
                key = section[(split + 1)..];
                Validate(new RegistrySetting { Hive = hive, Key = key }, lineNumber);
                sectionLine = lineNumber;
                sectionHasValues = false;
                continue;
            }
            if (hive is null || key is null) throw Error(lineNumber, "Параметр указан до раздела реестра.");
            var startLine = lineNumber;
            var logical = new StringBuilder(line);
            while (line.EndsWith('\\'))
            {
                var beforeSlash = line[..^1].TrimEnd();
                if (!beforeSlash.EndsWith(',')) throw Error(lineNumber, "Продолжение hex-данных должно следовать после запятой.");
                logical.Length--; // Обратная косая черта — продолжение строки, а не часть данных.
                do
                {
                    physical = reader.ReadLine();
                    lineNumber++;
                    if (physical is null) throw Error(startLine, "Не завершена строка с продолжением hex-данных.");
                    line = StripComment(physical).Trim();
                } while (line.Length == 0);
                logical.Append(line);
            }
            var setting = ParseValue(logical.ToString(), hive, key, startLine, legacy);
            Validate(setting, startLine);
            if (!targets.Add(Target(setting))) throw Error(startLine, "Один параметр встречается в файле несколько раз. Удалите дубликат.");
            if (entries.Count >= MaximumEntries) throw Error(startLine, "В одном файле допускается не более 5000 параметров.");
            entries.Add(new(setting, startLine));
            sectionHasValues = true;
        }
        if (sectionLine != 0 && !sectionHasValues) throw EmptySection(sectionLine);
        if (!headerFound || entries.Count == 0) throw Error(0, "В файле нет параметров для импорта.");
        return entries;
    }

    public static string Target(RegistrySetting setting) => $"{setting.Hive}\0{setting.Key}\0{setting.Name}";

    private static RegistrySetting ParseValue(string line, string hive, string key, int number, bool legacy)
    {
        var position = 0;
        string name;
        if (line.StartsWith('@')) { name = ""; position = 1; }
        else name = ReadQuoted(line, ref position, number);
        while (position < line.Length && char.IsWhiteSpace(line[position])) position++;
        if (position >= line.Length || line[position++] != '=') throw Error(number, "После имени параметра ожидается =.");
        var data = line[position..].Trim();
        if (data == "-") throw Error(number, "Удаление параметров не поддерживается моделью проекта.");
        var entry = new RegistrySetting { Hive = hive, Key = key, Name = name };
        if (data.StartsWith('"'))
        {
            position = 0;
            entry.Value = ReadQuoted(data, ref position, number);
            if (!string.IsNullOrWhiteSpace(data[position..])) throw Error(number, "Лишний текст после строкового значения.");
            return entry;
        }
        if (data.StartsWith("dword:", StringComparison.OrdinalIgnoreCase))
        {
            var digits = data[6..].Trim();
            if (digits.Length is < 1 or > 8 || !uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
                throw Error(number, "DWORD должен содержать от 1 до 8 шестнадцатеричных цифр.");
            entry.Kind = "DWORD"; entry.Value = value.ToString(CultureInfo.InvariantCulture);
            return entry;
        }
        var colon = data.IndexOf(':');
        if (colon < 0) throw Error(number, "Ожидается строка, dword: или hex-значение.");
        var kind = data[..colon].ToLowerInvariant();
        if (kind is not ("hex" or "hex(1)" or "hex(2)" or "hex(4)" or "hex(7)" or "hex(b)"))
            throw Error(number, $"Тип «{data[..colon]}» не поддерживается. Данные не импортированы.");
        var bytes = ReadBytes(data[(colon + 1)..], number);
        switch (kind)
        {
            case "hex":
                entry.Kind = "BINARY"; entry.Value = Convert.ToHexString(bytes); break;
            case "hex(4)":
                if (bytes.Length != 4) throw Error(number, "hex(4) требует ровно 4 байта DWORD.");
                entry.Kind = "DWORD"; entry.Value = BinaryPrimitives.ReadUInt32LittleEndian(bytes).ToString(CultureInfo.InvariantCulture); break;
            case "hex(b)":
                if (bytes.Length != 8) throw Error(number, "hex(b) требует ровно 8 байт QWORD.");
                entry.Kind = "QWORD"; entry.Value = BinaryPrimitives.ReadUInt64LittleEndian(bytes).ToString(CultureInfo.InvariantCulture); break;
            default:
                string decoded;
                try { decoded = (legacy ? AnsiEncoding() : Utf16).GetString(bytes); }
                catch (DecoderFallbackException) { throw Error(number, "Hex-строка содержит некорректную кодировку."); }
                if (kind == "hex(7)")
                {
                    entry.Kind = "MULTI_SZ";
                    if (decoded is "\0" or "\0\0") entry.Value = "";
                    else
                    {
                        if (!decoded.EndsWith("\0\0", StringComparison.Ordinal)) throw Error(number, "MULTI_SZ должен завершаться двумя нулевыми символами.");
                        var items = decoded[..^2].Split('\0');
                        if (items.Any(item => item.Length == 0 || item.Contains('\n') || item.Contains('\r')))
                            throw Error(number, "MULTI_SZ содержит пустой элемент или перенос строки, который нельзя сохранить в текущем формате проекта.");
                        entry.Value = string.Join('\n', items);
                    }
                }
                else
                {
                    entry.Kind = kind == "hex(2)" ? "EXPAND_SZ" : "SZ";
                    if (!decoded.EndsWith('\0')) throw Error(number, "Hex-строка должна завершаться нулевым символом.");
                    entry.Value = decoded[..^1];
                }
                break;
        }
        return entry;
    }

    private static byte[] ReadBytes(string data, int line)
    {
        if (string.IsNullOrWhiteSpace(data)) return [];
        var parts = data.Split(',');
        var bytes = new byte[parts.Length];
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index].Trim();
            if (part.Length != 2 || !byte.TryParse(part, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bytes[index]))
                throw Error(line, "Hex-данные: ожидаются пары цифр через запятую, например 00,ff,2a.");
        }
        return bytes;
    }

    private static string ReadQuoted(string text, ref int position, int line)
    {
        if (position >= text.Length || text[position++] != '"') throw Error(line, "Имя или строковое значение должно быть в двойных кавычках.");
        var value = new StringBuilder();
        while (position < text.Length)
        {
            var character = text[position++];
            if (character == '"') return value.ToString();
            if (character == '\\')
            {
                if (position >= text.Length || text[position] is not ('\\' or '"'))
                    throw Error(line, "В строках допустимы только экранированные обратная косая черта и кавычка.");
                character = text[position++];
            }
            value.Append(character);
        }
        throw Error(line, "Не закрыта двойная кавычка.");
    }

    private static string StripComment(string text)
    {
        var quoted = false;
        var section = text.TrimStart().StartsWith('[');
        for (var index = 0; index < text.Length; index++)
        {
            if (section)
            {
                if (text[index] == ']') section = false;
                continue;
            }
            if (quoted && text[index] == '\\') { index++; continue; }
            if (text[index] == '"') quoted = !quoted;
            else if (!quoted && text[index] == ';') return text[..index];
        }
        return text;
    }

    private static void Validate(RegistrySetting setting, int line)
    {
        var issues = RegistrySettingsValidation.Validate(new ProjectDocument { Registry = [setting] });
        if (issues.Count != 0) throw Error(line, issues[0].Message);
    }

    private static string DecodeFile(byte[] bytes)
    {
        try
        {
            if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE })) return Utf16.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF })) return new UnicodeEncoding(true, false, true).GetString(bytes, 2, bytes.Length - 2);
            if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) return Utf8.GetString(bytes, 3, bytes.Length - 3);
            // REGEDIT4 без BOM использует системную ANSI-кодировку, а не Encoding.Default (.NET UTF-8).
            using var probe = new StringReader(Encoding.ASCII.GetString(bytes));
            string? header;
            while ((header = probe.ReadLine()) is not null)
            {
                header = StripComment(header).Trim();
                if (header.Length == 0) continue;
                if (header.Equals("REGEDIT4", StringComparison.OrdinalIgnoreCase)) return AnsiEncoding().GetString(bytes);
                break;
            }
            return Utf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw Error(0, "Не удалось прочитать кодировку. Сохраните файл в UTF-8 или UTF-16 с BOM; REGEDIT4 — в системной ANSI-кодировке.");
        }
    }

    private static Encoding AnsiEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding((int)GetACP(), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    private static RegistryImportException Error(int line, string message) => new(line, message);
    private static RegistryImportException EmptySection(int line) => Error(line, "Пустой раздел нельзя сохранить: модель проекта хранит параметры, а не создание пустых ключей.");
}
