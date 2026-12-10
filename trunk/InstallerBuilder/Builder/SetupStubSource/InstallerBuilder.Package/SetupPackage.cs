using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InstallerBuilder.Package;

public sealed record PackageSourceFile(string RelativePath, string FullPath);

public static class SetupPackageFormat
{
    public const string ManifestEntry = "manifest.json";
    public const string PayloadPrefix = "payload/";
    public const string BrandingPrefix = "branding/";
    public const int FooterSize = 8 + 8 + 8 + 32;
    public static ReadOnlySpan<byte> FooterMagic => "IBPKG01\0"u8;

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };
}

// Пишет ZIP-пакет и добавляет его к готовому Setup.exe вместе с проверяемым футером.
public static class SetupPackageWriter
{
    public static void Write(string path, SetupManifest manifest, IReadOnlyList<PackageSourceFile> payload,
        IReadOnlyList<PackageSourceFile> branding, CancellationToken cancellationToken = default)
    {
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddEntry(archive, names, SetupPackageFormat.ManifestEntry,
                new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(manifest, SetupPackageFormat.JsonOptions)), null, cancellationToken);
            foreach (var file in payload)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = PackagePath.NormalizeRelative(file.RelativePath);
                AddFile(archive, names, SetupPackageFormat.PayloadPrefix + relative, file.FullPath, cancellationToken);
            }
            foreach (var file in branding)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = PackagePath.NormalizeRelative(file.RelativePath);
                AddFile(archive, names, SetupPackageFormat.BrandingPrefix + relative, file.FullPath, cancellationToken);
            }
        }
        output.Flush(true);
    }

    private static void AddFile(ZipArchive archive, HashSet<string> names, string entryName, string fullPath,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("Файл пакета не найден.", fullPath);
        using var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        var timestamp = info.LastWriteTimeUtc;
        if (timestamp.Year < 1980) timestamp = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        if (timestamp.Year > 2107) timestamp = new DateTime(2107, 12, 31, 23, 59, 58, DateTimeKind.Utc);
        AddEntry(archive, names, entryName, source, timestamp, cancellationToken);
    }

    private static void AddEntry(ZipArchive archive, HashSet<string> names, string entryName, Stream source,
        DateTime? timestamp, CancellationToken cancellationToken)
    {
        if (!names.Add(entryName))
            throw new InvalidDataException($"В пакете повторяется путь: {entryName}");
        var entry = archive.CreateEntry(entryName, CompressionLevel.SmallestSize);
        if (timestamp is DateTime value) entry.LastWriteTime = new DateTimeOffset(value);
        using var target = entry.Open();
        var buffer = new byte[81920];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = source.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            target.Write(buffer, 0, read);
        }
    }

    // Дописывает готовый ZIP к исполняемому файлу и ставит футер с длиной и SHA-256.
    public static void AppendToExecutable(string executablePath, string packagePath, CancellationToken cancellationToken = default)
    {
        var packageHash = ComputeFileSha256(packagePath, cancellationToken);
        using var executable = new FileStream(executablePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 20);
        executable.Seek(0, SeekOrigin.End);
        var offset = executable.Position;
        using (var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
                   FileOptions.SequentialScan))
        {
            var buffer = new byte[1 << 20];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = package.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                executable.Write(buffer, 0, read);
            }
        }
        var length = executable.Position - offset;
        using var footer = new BinaryWriter(executable, Encoding.UTF8, leaveOpen: true);
        footer.Write(SetupPackageFormat.FooterMagic);
        footer.Write(offset);
        footer.Write(length);
        footer.Write(packageHash);
        footer.Flush();
        executable.Flush(true);
    }

    public static byte[] ComputeFileSha256(string path, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
            FileOptions.SequentialScan);
        return ComputeSha256(stream, cancellationToken);
    }

    public static byte[] ComputeSha256(Stream stream, CancellationToken cancellationToken = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            hash.AppendData(buffer, 0, read);
        }
        return hash.GetHashAndReset();
    }

    public static bool HasPackage(string executablePath)
    {
        try
        {
            using var stream = new FileStream(executablePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return TryReadFooter(stream, out _, out _, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool TryReadFooter(Stream stream, out long offset, out long length, out byte[] hash)
    {
        offset = 0;
        length = 0;
        hash = [];
        if (!stream.CanSeek || stream.Length < SetupPackageFormat.FooterSize) return false;
        stream.Seek(-SetupPackageFormat.FooterSize, SeekOrigin.End);
        Span<byte> footer = stackalloc byte[SetupPackageFormat.FooterSize];
        if (stream.Read(footer) != footer.Length) return false;
        if (!footer[..8].SequenceEqual(SetupPackageFormat.FooterMagic)) return false;
        offset = BitConverter.ToInt64(footer[8..16]);
        length = BitConverter.ToInt64(footer[16..24]);
        hash = footer[24..56].ToArray();
        return offset > 0 && length > 0 && offset + length + SetupPackageFormat.FooterSize == stream.Length;
    }
}

public sealed class SetupPackage : IDisposable
{
    private readonly FileStream _file;
    private readonly BoundedStream _region;
    private readonly ZipArchive _archive;

    private SetupPackage(FileStream file, BoundedStream region, ZipArchive archive, SetupManifest manifest)
    {
        _file = file;
        _region = region;
        _archive = archive;
        Manifest = manifest;
    }

    public SetupManifest Manifest { get; }

    public static SetupPackage Open(string executablePath, bool verifyHash = true, CancellationToken cancellationToken = default)
    {
        var file = new FileStream(executablePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        try
        {
            if (!SetupPackageWriter.TryReadFooter(file, out var offset, out var length, out var expectedHash))
                throw new InvalidDataException("Файл не содержит встроенный пакет установщика.");
            if (verifyHash)
            {
                file.Seek(offset, SeekOrigin.Begin);
                using var region = new BoundedStream(file, offset, length, leaveOpen: true);
                var actual = SetupPackageWriter.ComputeSha256(region, cancellationToken);
                if (!actual.SequenceEqual(expectedHash))
                    throw new InvalidDataException("Пакет установщика повреждён: SHA-256 не совпадает.");
            }
            var bounded = new BoundedStream(file, offset, length, leaveOpen: true);
            var archive = new ZipArchive(bounded, ZipArchiveMode.Read, leaveOpen: true);
            try
            {
                var manifestEntry = archive.GetEntry(SetupPackageFormat.ManifestEntry)
                    ?? throw new InvalidDataException("В пакете отсутствует manifest.json.");
                SetupManifest manifest;
                using (var manifestStream = manifestEntry.Open())
                    manifest = JsonSerializer.Deserialize<SetupManifest>(manifestStream, SetupPackageFormat.JsonOptions)
                        ?? throw new InvalidDataException("manifest.json пуст.");
                Validate(manifest, archive);
                return new SetupPackage(file, bounded, archive, manifest);
            }
            catch
            {
                archive.Dispose();
                bounded.Dispose();
                throw;
            }
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static void Validate(SetupManifest manifest, ZipArchive archive)
    {
        if (manifest.SchemaVersion != 1)
            throw new InvalidDataException("Версия пакета установщика не поддерживается.");
        if (string.IsNullOrWhiteSpace(manifest.Name))
            throw new InvalidDataException("В пакете не указано название продукта.");
        if (manifest.Components is null || manifest.Files is null || manifest.Registry is null ||
            manifest.Environment is null || manifest.Associations is null || manifest.Libraries is null ||
            manifest.Appearance is null)
            throw new InvalidDataException("Пакет содержит пустые разделы.");
        var ids = new HashSet<string>(manifest.Components.Select(component => component.Id), StringComparer.OrdinalIgnoreCase);
        if (ids.Count != manifest.Components.Count || ids.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("В пакете повторяются или пусты ID компонентов.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            var relative = PackagePath.NormalizeRelative(file.Path);
            if (!paths.Add(relative))
                throw new InvalidDataException($"В пакете повторяется файл: {relative}");
            if (!ids.Contains(file.ComponentId))
                throw new InvalidDataException($"Файл {relative} ссылается на неизвестный компонент.");
            var entry = archive.GetEntry(SetupPackageFormat.PayloadPrefix + relative)
                ?? throw new InvalidDataException($"В пакете отсутствует файл: {relative}");
            if (entry.Length != file.Size)
                throw new InvalidDataException($"Размер файла в пакете не совпадает: {relative}");
        }
    }

    public Stream OpenPayload(SetupFile file)
    {
        var relative = PackagePath.NormalizeRelative(file.Path);
        var entry = _archive.GetEntry(SetupPackageFormat.PayloadPrefix + relative)
            ?? throw new InvalidDataException($"В пакете отсутствует файл: {relative}");
        return entry.Open();
    }

    public byte[]? ReadBranding(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var entry = _archive.GetEntry(SetupPackageFormat.BrandingPrefix + PackagePath.NormalizeRelative(name));
        if (entry is null) return null;
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    public void Dispose()
    {
        _archive.Dispose();
        _region.Dispose();
        _file.Dispose();
    }
}

// Поток только для чтения внутри диапазона ZIP, дописанного после Setup.exe.
public sealed class BoundedStream : Stream
{
    private readonly Stream _inner;
    private readonly long _offset;
    private readonly long _length;
    private readonly bool _leaveOpen;
    private long _position;

    public BoundedStream(Stream inner, long offset, long length, bool leaveOpen)
    {
        if (!inner.CanSeek) throw new ArgumentException("Нужен поток с поддержкой поиска.", nameof(inner));
        if (offset < 0 || length < 0 || offset + length > inner.Length)
            throw new ArgumentOutOfRangeException(nameof(length));
        _inner = inner;
        _offset = offset;
        _length = length;
        _leaveOpen = leaveOpen;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            if (value < 0 || value > _length) throw new ArgumentOutOfRangeException(nameof(value));
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var available = _length - _position;
        if (available <= 0 || count <= 0) return 0;
        var toRead = (int)Math.Min(count, available);
        _inner.Seek(_offset + _position, SeekOrigin.Begin);
        var read = _inner.Read(buffer, offset, toRead);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        Position = target;
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen) _inner.Dispose();
        base.Dispose(disposing);
    }
}
