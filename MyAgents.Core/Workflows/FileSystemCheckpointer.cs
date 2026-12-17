using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyAgents.Core.Workflows;

/// <summary>
/// <see cref="IWorkflowCheckpointer"/> implementation that persists each
/// <see cref="WorkflowSnapshot"/> as a JSON file on the local file system.
/// </summary>
/// <remarks>
/// <para>New filenames use a bounded digest of the session ID. Matching legacy files remain readable.</para>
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

        var filePath = GetFilePath(snapshot.SessionId);
        var json = JsonSerializer.Serialize(snapshot, s_jsonOptions);

        var lockEntry = AcquireLockEntry(snapshot.SessionId);
        await lockEntry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(filePath))
                _ = await ReadSnapshotAsync(filePath, snapshot.SessionId, true, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(filePath, json, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lockEntry.Semaphore.Release();
            ReleaseLockEntry(snapshot.SessionId, lockEntry);
        }
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowSnapshot?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var filePath = GetFilePath(sessionId);
        if (File.Exists(filePath))
            return await ReadSnapshotAsync(filePath, sessionId, true, cancellationToken).ConfigureAwait(false);

        var legacyPath = GetLegacyFilePath(sessionId);
        return legacyPath is not null && File.Exists(legacyPath)
            ? await ReadSnapshotAsync(legacyPath, sessionId, false, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <inheritdoc/>
    public async ValueTask DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var filePath = GetFilePath(sessionId);
        var lockEntry = AcquireLockEntry(sessionId);
        try
        {
            await lockEntry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleaseLockEntry(sessionId, lockEntry);
            throw;
        }
        try
        {
            var legacyPath = GetLegacyFilePath(sessionId);
            if (File.Exists(filePath))
                _ = await ReadSnapshotAsync(filePath, sessionId, true, cancellationToken).ConfigureAwait(false);
            if (legacyPath is not null && File.Exists(legacyPath) &&
                await ReadSnapshotAsync(legacyPath, sessionId, false, cancellationToken).ConfigureAwait(false) is not null)
                File.Delete(legacyPath);
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
        finally
        {
            lockEntry.Semaphore.Release();
            ReleaseLockEntry(sessionId, lockEntry);
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private string GetFilePath(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        // Hash UTF-16 code units directly, preserving even unpaired surrogate values.
        var bytes = new byte[checked(sessionId.Length * 2)];
        for (var i = 0; i < sessionId.Length; i++)
        {
            bytes[i * 2] = (byte)sessionId[i];
            bytes[(i * 2) + 1] = (byte)(sessionId[i] >> 8);
        }
        return Path.Combine(_directory, $"v1-{Convert.ToHexStringLower(SHA256.HashData(bytes))}.checkpoint.json");
    }

    private string? GetLegacyFilePath(string sessionId)
    {
        var safe = string.Concat(sessionId.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var name = $"{safe}.checkpoint.json";
        return Encoding.UTF8.GetByteCount(name) <= 255 ? Path.Combine(_directory, name) : null;
    }

    private static async ValueTask<WorkflowSnapshot?> ReadSnapshotAsync(string path, string sessionId, bool strict, CancellationToken cancellationToken)
    {
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        var snapshot = JsonSerializer.Deserialize<WorkflowSnapshot>(json, s_jsonOptions);
        if (snapshot is null || !string.Equals(snapshot.SessionId, sessionId, StringComparison.Ordinal))
        {
            if (strict)
                throw new InvalidDataException("Checkpoint session ID does not match the requested session.");
            return null;
        }
        return snapshot;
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
