using System.Globalization;

namespace InstallerBuilder.Package;

// Общий разбор строковых значений реестра для конструктора и мастера.
// Для записи DWORD/QWORD сохраняется беззнаковый битовый шаблон.
public static class SetupValueCodec
{
    public static IReadOnlyList<string> Kinds { get; } = ["SZ", "EXPAND_SZ", "MULTI_SZ", "DWORD", "QWORD", "BINARY"];

    public static bool TryParse(string? kind, string? text, out object? value, out string error)
    {
        value = null;
        error = "";
        if (text is null) { error = "Укажите значение (пустая строка допустима для строковых типов и BINARY)."; return false; }
        switch (kind)
        {
            case "SZ":
            case "EXPAND_SZ":
                if (text.Contains('\0')) error = "Строка не должна содержать нулевой символ.";
                else value = text;
                break;
            case "MULTI_SZ":
                var normalized = text.Replace("\r\n", "\n");
                var lines = normalized.Length == 0 ? Array.Empty<string>() : normalized.Split('\n');
                if (normalized.Contains('\0') || normalized.Contains('\r') || lines.Any(line => line.Length == 0))
                    error = "MULTI_SZ: по одной непустой строке на элемент, без пустых строк и завершающего переноса. Пустое поле означает пустой список.";
                else value = lines;
                break;
            case "DWORD":
            case "QWORD":
                var digits = text.Trim();
                var hex = digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                if (hex) digits = digits[2..];
                if (!ulong.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                        CultureInfo.InvariantCulture, out var number) || (kind == "DWORD" && number > uint.MaxValue))
                    error = kind == "DWORD"
                        ? "DWORD: целое от 0 до 4294967295 или шестнадцатеричное с префиксом 0x."
                        : "QWORD: целое от 0 до 18446744073709551615 или шестнадцатеричное с префиксом 0x.";
                else if (kind == "DWORD") value = (uint)number;
                else value = number;
                break;
            case "BINARY":
                var bytes = new List<byte>();
                foreach (var token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.Length % 2 != 0 || token.Any(c => !Uri.IsHexDigit(c)))
                    { error = "BINARY: пары hex-цифр, например 00 FF 2A или 00FF2A."; break; }
                    bytes.AddRange(Convert.FromHexString(token));
                }
                if (error.Length == 0) value = bytes.ToArray();
                break;
            default:
                error = "Выберите тип SZ, EXPAND_SZ, MULTI_SZ, DWORD, QWORD или BINARY.";
                break;
        }
        return error.Length == 0;
    }
}
