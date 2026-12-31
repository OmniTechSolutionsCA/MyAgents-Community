using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyAgents.Core.Workflows;

/// <summary>
/// <see cref="IWorkflowCheckpointer"/> implementation that persists each
/// <see cref="WorkflowSnapshot"/> as a JSON file on the local file system.
/// </summary>
/// <remarks>
/// <para>
/// File naming (canonical): <c>{directory}/{sanitizedId}-{sha256-16hex}.checkpoint.json</c>,
/// where the fingerprint is taken over the raw session id. This keeps the mapping from
/// session id to file name one-to-one: ids differing only by case (a problem on
/// case-insensitive file systems), only by invalid file-name characters, or longer than
/// a file name can hold all map to distinct files. The full id remains in the snapshot JSON.
/// </para>
/// <para>
/// Compatibility: checkpoints written before this scheme existed used the plain name
/// <c>{sanitizedId}.checkpoint.json</c>. <see cref="LoadAsync"/> falls back to that name and
/// only returns the snapshot when its embedded <c>SessionId</c> matches the requested id,
/// so pre-upgrade checkpoints remain readable without ever returning another session's state.
/// The migration is one-way: a pre-upgrade version reading the directory sees only the old
/// plain names, so checkpoints saved by this version are not visible after a rollback.
/// </para>
/// <para>Suitable for development, testing, and single-node deployments.
/// For distributed or production scenarios use a database-backed implementation.</para>
/// <para>Thread-safety: concurrent reads are safe. Concurrent writes to the
/// <em>same</em> session id are serialized via a per-session lock.</para>
/// </remarks>
public sealed class FileSystemCheckpointer : IWorkflowCheckpointer
{
    private sealed class LockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int ActiveUsers { get; set; }
    }

    private static readonly JsonSerializerOptions s_jsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // 128-char id prefix + '-' + 64-char SHA-256 fingerprint + ".checkpoint.json"
    // keeps the file name under the 255-character single-name file system limit.
    private const int MaxFileNamePrefixLength = 128;
    // Per-session writer locks — prevents torn writes under concurrent access.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LockEntry> _locks = new();
    private readonly object _locksGate = new();
    private readonly string _directory;

    /// <summary>
    /// Creates a new <see cref="FileSystemCheckpointer"/> that writes files to
    /// <paramref name="directory"/>. The directory is created if it does not exist.
    /// </summary>
    /// <param name="directory">
    /// Path to the directory where checkpoint files are stored.
    /// Use an absolute path to avoid ambiguity.
    /// </param>
    public FileSystemCheckpointer(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
        Directory.CreateDirectory(_directory);
    }

    /// <inheritdoc/>
    public async ValueTask SaveAsync(WorkflowSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var filePath = GetCanonicalPath(snapshot.SessionId);
        var json = JsonSerializer.Serialize(snapshot, s_jsonOptions);

        var lockEntry = AcquireLockEntry(snapshot.SessionId);
        var acquired = false;
        try
        {
            await lockEntry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;

            // Atomic replace: readers never observe a partially written file, and a failed
            // write leaves the previous checkpoint intact. Writing to the final path directly
            // can also fail with IOException when a concurrent reader holds the file open.
            var tempPath = $"{filePath}.tmp.{Guid.NewGuid():N}";
            try
            {
                await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
                await MoveFileWithRetryAsync(tempPath, filePath, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }
        }
        finally
        {
            // A wait cancelled before acquisition must still release its lock entry reference.
            if (acquired)
                lockEntry.Semaphore.Release();
            ReleaseLockEntry(snapshot.SessionId, lockEntry);
        }
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowSnapshot?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        // Serialize with SaveAsync so a reader cannot keep the destination open while the
        // writer tries to replace it. The retry in ReadSnapshotWithRetryAsync still covers
        // readers from other processes.
        var lockEntry = AcquireLockEntry(sessionId);
        var acquired = false;
        try
        {
            await lockEntry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;

            // Canonical file first: the fingerprint makes it specific to this exact id.
            var canonicalPath = GetCanonicalPath(sessionId);
            if (File.Exists(canonicalPath))
                return await ReadSnapshotWithRetryAsync(canonicalPath, cancellationToken).ConfigureAwait(false);

            // Legacy fallback (pre-fingerprinting layout): only trust the plain-named file when
            // its embedded SessionId matches the requested id exactly, otherwise ids that collide
            // case-insensitively or through sanitization would read another session's state.
            var legacyPath = GetLegacyPath(sessionId);
            if (!File.Exists(legacyPath))
                return null;

            var legacySnapshot = await ReadSnapshotWithRetryAsync(legacyPath, cancellationToken).ConfigureAwait(false);
            return legacySnapshot is not null && string.Equals(legacySnapshot.SessionId, sessionId, StringComparison.Ordinal)
                ? legacySnapshot
                : null;
        }
        finally
        {
            if (acquired)
                lockEntry.Semaphore.Release();
            ReleaseLockEntry(sessionId, lockEntry);
        }
    }

    private static async Task<WorkflowSnapshot?> ReadSnapshotWithRetryAsync(string filePath, CancellationToken cancellationToken)
    {
        const int maxAttempts = 100;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ReadSnapshotAsync(filePath, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is IOException or UnauthorizedAccessException)
            {
                // A concurrent SaveAsync may replace the file between Exists and Open.
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<WorkflowSnapshot?> ReadSnapshotAsync(string filePath, CancellationToken cancellationToken)
    {
        // Share Write/Delete so a concurrent atomic replace never fails the read.
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            useAsync: true);
        using var reader = new StreamReader(stream);
        var json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<WorkflowSnapshot>(json, s_jsonOptions);
    }

    /// <inheritdoc/>
    public ValueTask DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var canonicalPath = GetCanonicalPath(sessionId);
        if (File.Exists(canonicalPath))
            File.Delete(canonicalPath);

        // Remove a pre-fingerprinting checkpoint too, but only when it belongs to this id.
        var legacyPath = GetLegacyPath(sessionId);
        if (File.Exists(legacyPath) && LegacyFileBelongsTo(legacyPath, sessionId))
            File.Delete(legacyPath);

        lock (_locksGate)
        {
            if (_locks.TryGetValue(sessionId, out var lockEntry) && lockEntry.ActiveUsers == 0)
            {
                _locks.TryRemove(sessionId, out _);
                lockEntry.Semaphore.Dispose();
            }
        }

        return ValueTask.CompletedTask;
    }

    private static bool LegacyFileBelongsTo(string legacyPath, string sessionId)
    {
        try
        {
            var json = File.ReadAllText(legacyPath);
            var snapshot = JsonSerializer.Deserialize<WorkflowSnapshot>(json, s_jsonOptions);
            return snapshot is not null && string.Equals(snapshot.SessionId, sessionId, StringComparison.Ordinal);
        }
        catch
        {
            // Unreadable legacy file: leave it alone rather than deleting a foreign checkpoint.
            return false;
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static string Sanitize(string sessionId)
        => string.Concat(sessionId.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    private string GetCanonicalPath(string sessionId)
    {
        var safe = Sanitize(sessionId);

        // The fingerprint is over the raw session id, so the mapping from id to file name is
        // one-to-one: ids differing only by case (relevant on case-insensitive file systems)
        // or only by invalid file-name characters, or ids too long for a file name, all get
        // distinct files. The full id remains in the snapshot JSON itself.
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)));
        var prefix = safe.Length > MaxFileNamePrefixLength
            ? safe.AsSpan(0, MaxFileNamePrefixLength)
            : safe.AsSpan();

        return Path.Combine(_directory, $"{prefix}-{fingerprint}.checkpoint.json");
    }

    private string GetLegacyPath(string sessionId)
    {
        // The pre-fingerprinting layout: plain sanitized id only. Read via the LoadAsync
        // fallback; never written by SaveAsync.
        return Path.Combine(_directory, $"{Sanitize(sessionId)}.checkpoint.json");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best effort cleanup of a failed save's temp file.
        }
    }

    private static async Task MoveFileWithRetryAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        // On Windows, replacing a file that a concurrent reader currently holds open fails
        // with Access Denied even when the reader opened it with FileShare.Delete. Retry
        // briefly so a LoadAsync in progress can finish before the replace is re-attempted.
        const int maxAttempts = 100;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private LockEntry AcquireLockEntry(string sessionId)
    {
        lock (_locksGate)
        {
            var lockEntry = _locks.GetOrAdd(sessionId, _ => new LockEntry());
            lockEntry.ActiveUsers++;
            return lockEntry;
        }
    }

    private void ReleaseLockEntry(string sessionId, LockEntry lockEntry)
    {
        lock (_locksGate)
        {
            lockEntry.ActiveUsers--;
            if (lockEntry.ActiveUsers == 0 && _locks.TryGetValue(sessionId, out var current) && ReferenceEquals(current, lockEntry))
            {
                _locks.TryRemove(sessionId, out _);
                lockEntry.Semaphore.Dispose();
            }
        }
    }
}
