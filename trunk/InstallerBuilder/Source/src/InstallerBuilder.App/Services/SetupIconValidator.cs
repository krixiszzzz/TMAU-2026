using System.IO;

namespace InstallerBuilder.App.Services;

// Проверяет .ico до публикации мастера. Иконка передаётся MSBuild-свойством
// ApplicationIcon: так single-file bundle не повреждается перезаписью ресурсов.
public static class SetupIconValidator
{
    public static void Validate(string iconPath)
    {
        if (!File.Exists(iconPath)) throw new FileNotFoundException("Файл иконки не найден.", iconPath);
        var data = File.ReadAllBytes(iconPath);
        if (data.Length < 6 || BitConverter.ToUInt16(data, 0) != 0 || BitConverter.ToUInt16(data, 2) != 1)
            throw new InvalidDataException("Файл не является корректным .ico.");
        var count = BitConverter.ToUInt16(data, 4);
        if (count == 0 || data.Length < 6 + count * 16)
            throw new InvalidDataException("Таблица .ico повреждена.");
        for (var index = 0; index < count; index++)
        {
            var offset = 6 + index * 16;
            var size = BitConverter.ToUInt32(data, offset + 8);
            var imageOffset = BitConverter.ToUInt32(data, offset + 12);
            if (size == 0 || imageOffset > data.Length || size > data.Length - imageOffset)
                throw new InvalidDataException("Изображение .ico выходит за пределы файла.");
        }
    }
}
