using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LostFlag.Server.Diagnostics;

public enum ClientErrorReportWriteResult { Stored, Duplicate, Invalid, Unavailable }

public sealed record StoredClientErrorReport(long ReceivedAtUnixMs, ClientErrorReport Report,
    AuthenticatedClientDiagnostic? Diagnostic = null);

// Single-process, bounded, separate from all game database and reward paths.
public sealed class ClientErrorReportStore
{
    public const int MaximumRecordBytes = 65536;
    // Keep Unicode logs as UTF-8 instead of expanding every Chinese character to six JSON bytes.
    private static readonly JsonSerializerOptions RecordJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    // Reserve conservatively for allocation blocks and per-file metadata, rather
    // than letting many tiny JSON files bypass the configured disk budget.
    public const long PerFileReserveBytes = 64L * 1024;
    private readonly object _gate = new();
    private readonly ClientErrorReportOptions _options;
    private readonly TimeProvider _clock;
    private readonly Func<string, long> _availableBytes;
    private readonly string _directory;
    private readonly bool _safeLocation;
    private readonly Dictionary<(Guid Installation, Guid Report), Entry> _entries = new();
    private bool _initialized;
    private long _storageBytes;
    private int _fileCount;

    public ClientErrorReportStore(ClientErrorReportOptions options, string webRootPath,
        TimeProvider? clock = null, Func<string, long>? availableBytes = null)
    {
        _options = options;
        _clock = clock ?? TimeProvider.System;
        _availableBytes = availableBytes ?? AvailableBytes;
        _directory = options.StorageDirectory;
        try
        {
            if (options.IsValid() && options.Enabled)
            {
                _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.StorageDirectory));
                var webRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(webRootPath));
                _safeLocation = !IsWithin(_directory, webRoot) &&
                    !string.Equals(_directory, Path.TrimEndingDirectorySeparator(Path.GetPathRoot(_directory)!), PathComparison);
            }
        }
        catch (Exception exception) when (IsStorageException(exception)) { }
    }

    public bool IsEnabled => _options.Enabled && _options.IsValid() && _safeLocation;

    public ClientErrorReportWriteResult TryWrite(ClientErrorReport report,
        AuthenticatedClientDiagnostic? diagnostic = null)
    {
        lock (_gate)
        {
            if (!IsEnabled)
                return ClientErrorReportWriteResult.Unavailable;
            if (diagnostic is not null && !diagnostic.IsValid())
                return ClientErrorReportWriteResult.Invalid;
            var now = _clock.GetUtcNow();
            if (!ClientErrorReport.TryParse(JsonSerializer.SerializeToUtf8Bytes(report), now, out var validated, diagnostic is not null))
                return ClientErrorReportWriteResult.Invalid;
            report = validated!;
            if (diagnostic is not null && (diagnostic.Kind == "device") != (report.Source == "device"))
                return ClientErrorReportWriteResult.Invalid;
            try
            {
                if (!Initialize() || !CheckDirectoryChain(_directory))
                    return ClientErrorReportWriteResult.Unavailable;
                var key = (report.InstallationId, report.ReportId);
                if (_entries.TryGetValue(key, out var existing))
                {
                    if (existing.OccurredAtUnixMs > now.Subtract(ClientErrorReport.Retention).ToUnixTimeMilliseconds())
                        return existing.UserId == diagnostic?.UserId
                            ? ClientErrorReportWriteResult.Duplicate : ClientErrorReportWriteResult.Invalid;
                    DeleteEntry(key, existing);
                }

                var bytes = JsonSerializer.SerializeToUtf8Bytes(
                    new StoredClientErrorReport(now.ToUnixTimeMilliseconds(), report, diagnostic), RecordJsonOptions);
                if (bytes.Length > MaximumRecordBytes)
                    return ClientErrorReportWriteResult.Invalid;
                var charge = StorageCharge(bytes.Length);
                // Do not destroy accepted reports for an unrelated disk fault.
                // Within our allocation, retain new reports by evicting oldest first.
                if (!HasFreeSpace(charge) || !MakeRoom(charge, 1))
                    return ClientErrorReportWriteResult.Unavailable;

                var name = FileName(report);
                var path = Path.Combine(_directory, name);
                var streamOptions = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    Options = FileOptions.WriteThrough
                };
                if (!OperatingSystem.IsWindows())
                    streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var created = false;
                try
                {
                    using (var stream = new FileStream(path, streamOptions))
                    {
                        created = true;
                        stream.Write(bytes);
                        stream.Flush(flushToDisk: true);
                    }
                }
                catch
                {
                    // Remove only an incomplete file created by this exact attempt.
                    if (created && CheckDirectoryChain(_directory) &&
                        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                        File.Delete(path);
                    _initialized = false;
                    throw;
                }
                _entries.Add(key, new Entry(name, report.OccurredAtUnixMs, charge, diagnostic?.UserId));
                _storageBytes += charge;
                _fileCount++;
                return ClientErrorReportWriteResult.Stored;
            }
            catch (Exception exception) when (IsStorageException(exception))
            {
                _initialized = false;
                return ClientErrorReportWriteResult.Unavailable;
            }
        }
    }

    public bool Cleanup()
    {
        lock (_gate)
        {
            if (!IsEnabled)
                return false;
            try
            {
                if (!Initialize() || !CheckDirectoryChain(_directory))
                    return false;
                var cutoff = _clock.GetUtcNow().Subtract(ClientErrorReport.Retention).ToUnixTimeMilliseconds();
                foreach (var pair in _entries.Where(pair => pair.Value.OccurredAtUnixMs <= cutoff).ToArray())
                    DeleteEntry(pair.Key, pair.Value);
                return MakeRoom(0, 0);
            }
            catch (Exception exception) when (IsStorageException(exception))
            {
                _initialized = false;
                return false;
            }
        }
    }

    private bool Initialize()
    {
        if (_initialized)
            return true;
        if (!CheckDirectoryChain(_directory))
            return false;
        if (!Directory.Exists(_directory))
        {
            if (!HasFreeSpace(StorageCharge(ClientErrorReport.MaximumBodyBytes)))
                return false;
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(_directory);
            else
                Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        if (!CheckDirectoryChain(_directory))
            return false;
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode publicAccess = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((File.GetUnixFileMode(_directory) & publicAccess) != 0)
                return false;
        }
        _entries.Clear();
        _storageBytes = 0;
        _fileCount = 0;
        var cutoff = _clock.GetUtcNow().Subtract(ClientErrorReport.Retention).ToUnixTimeMilliseconds();
        var enumeratorOptions = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var path in Directory.EnumerateFileSystemEntries(_directory, "*", enumeratorOptions))
        {
            var attributes = File.GetAttributes(path);
            // Never traverse links, junctions, or a nested directory. Refuse a dirty store.
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return false;
            var name = Path.GetFileName(path);
            var size = new FileInfo(path).Length;
            var charge = StorageCharge(size);
            if (TryParseFileName(name, out var installationId, out var reportId, out var occurredAt) &&
                IsOwnedReport(path, name, size, occurredAt, out var userId))
            {
                if (occurredAt <= cutoff)
                {
                    File.Delete(path);
                    continue;
                }
                if (!_entries.TryAdd((installationId, reportId), new Entry(name, occurredAt, charge, userId)))
                    return false;
            }
            // Unknown regular files are counted against capacity but never deleted.
            _storageBytes = checked(_storageBytes + charge);
            _fileCount++;
            // Permit a lowered configured cap to be reconciled after restart, but
            // keep the scan/index bounded by the fixed supported file ceiling.
            if (_fileCount > 100_000)
                return false;
        }
        _initialized = true;
        return true;
    }

    private bool MakeRoom(long additionalBytes, int additionalFiles)
    {
        var byteLimit = _options.MaximumStorageBytes - additionalBytes;
        var fileLimit = _options.MaximumFiles - additionalFiles;
        if (byteLimit < 0 || fileLimit < 0)
            return false;
        if (_storageBytes <= byteLimit && _fileCount <= fileLimit)
            return true;
        // Unowned files count against the budget but must never be deleted. If
        // they alone prevent admission, preserve every accepted report as well.
        var ownedBytes = _entries.Values.Sum(entry => entry.Charge);
        if (_storageBytes - ownedBytes > byteLimit || _fileCount - _entries.Count > fileLimit)
            return false;
        foreach (var pair in _entries.OrderBy(pair => pair.Value.OccurredAtUnixMs)
            .ThenBy(pair => pair.Value.Name, StringComparer.Ordinal).ToArray())
        {
            DeleteEntry(pair.Key, pair.Value);
            if (_storageBytes <= byteLimit && _fileCount <= fileLimit)
                return true;
        }
        return false;
    }

    private void DeleteEntry((Guid Installation, Guid Report) key, Entry entry)
    {
        var path = Path.Combine(_directory, entry.Name);
        if (!CheckDirectoryChain(_directory) || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("Unsafe diagnostics entry.");
        if (!IsOwnedReport(path, entry.Name, new FileInfo(path).Length, entry.OccurredAtUnixMs, out var userId) || userId != entry.UserId)
            throw new IOException("Diagnostics entry was changed outside this store.");
        File.Delete(path);
        _entries.Remove(key);
        _storageBytes -= entry.Charge;
        _fileCount--;
    }

    private static string FileName(ClientErrorReport report) =>
        $"lfce1-{report.OccurredAtUnixMs.ToString("D13", CultureInfo.InvariantCulture)}-{report.InstallationId:N}-{report.ReportId:N}.json";

    private static bool TryParseFileName(string name, out Guid installation, out Guid report, out long occurredAt)
    {
        installation = report = Guid.Empty;
        occurredAt = 0;
        var parts = name.Split('-');
        return parts.Length == 4 && parts[0] == "lfce1" && parts[1].Length == 13 &&
            parts[1].All(char.IsAsciiDigit) && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out occurredAt) &&
            Guid.TryParseExact(parts[2], "N", out installation) && installation != Guid.Empty &&
            parts[3].EndsWith(".json", StringComparison.Ordinal) &&
            Guid.TryParseExact(parts[3][..^5], "N", out report) && report != Guid.Empty;
    }

    private static bool CheckDirectoryChain(string path)
    {
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null || directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            if (!directory.Exists && File.Exists(directory.FullName))
                return false;
        }
        return true;
    }

    private static bool IsOwnedReport(string path, string name, long size, long occurredAt, out long? userId)
    {
        userId = null;
        if (size is <= 0 or > MaximumRecordBytes)
            return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[MaximumRecordBytes + 1];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = stream.Read(buffer, count, buffer.Length - count);
                if (read == 0) break;
                count += read;
            }
            if (count > MaximumRecordBytes)
                return false;
            var stored = JsonSerializer.Deserialize<StoredClientErrorReport>(buffer.AsSpan(0, count),
                new JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow });
            var valid = stored?.Report is { } report && stored.ReceivedAtUnixMs > 0 &&
                (stored.Diagnostic is null || stored.Diagnostic.IsValid()) &&
                (stored.Diagnostic is null || (stored.Diagnostic.Kind == "device") == (report.Source == "device")) &&
                FileName(report) == name && ClientErrorReport.TryParse(JsonSerializer.SerializeToUtf8Bytes(report),
                    DateTimeOffset.FromUnixTimeMilliseconds(occurredAt), out _, stored.Diagnostic is not null);
            if (valid) userId = stored!.Diagnostic?.UserId;
            return valid;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static long StorageCharge(long bytes) => checked(bytes + PerFileReserveBytes);

    private static long AvailableBytes(string path)
    {
        // Query the actual containing filesystem, including a Linux bind mount,
        // rather than assuming the filesystem root has the same free space.
        DirectoryInfo? directory = new(path);
        while (directory is not null && !directory.Exists)
            directory = directory.Parent;
        return directory is null ? 0 : new DriveInfo(directory.FullName).AvailableFreeSpace;
    }

    private bool HasFreeSpace(long bytes)
    {
        var available = _availableBytes(_directory);
        return available >= _options.MinimumFreeBytes && available - _options.MinimumFreeBytes >= bytes;
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static bool IsWithin(string path, string root) => string.Equals(path, root, PathComparison) ||
        path.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);
    private static bool IsStorageException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException or OverflowException;
    private sealed record Entry(string Name, long OccurredAtUnixMs, long Charge, long? UserId);
}
