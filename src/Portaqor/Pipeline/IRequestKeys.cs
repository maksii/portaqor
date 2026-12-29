using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Portaqor.Calls;
using Portaqor.Storage;

namespace Portaqor.Pipeline;

/// <summary>
/// Repeated page requests. Singleton, safe for concurrent use. Used by the pipeline, and by Traverse for
/// sending an input and cancelling.
/// </summary>
internal interface IRequestKeys
{
    /// <summary>
    /// Reads and checks the header <c>Idempotency-Key</c>. A missing or badly formed one throws <see cref="ErrorCode.Invalid"/> with the
    /// header as field.
    /// </summary>
    /// <remarks>
    /// <c>content</c>: Hash of name, version and input, and for a job also of the file, so that another content is noticed. The file of an operation
    /// is not read yet at that time; see <see cref="StoredAnswer.FileHash"/>.
    /// </remarks>
    RequestKey Read(PageCaller caller, byte[] content);

    /// <summary>Finds only a completed start on this site under this caller's key, also one that got the job of <c>OneAtATime</c>. Never reserves a key or starts work.</summary>
    Task<Guid?> FindStartedJobAsync(PageCaller caller, string label, TimeSpan retention, CancellationToken cancellationToken);

    /// <summary>
    /// Claims the key before a handler runs, together with what <paramref name="with"/> adds, for example the audit intention. When
    /// another call has the key: a different content throws <see cref="ErrorCode.KeyReused"/>, a running call
    /// <see cref="ErrorCode.InProgress"/>, an unknown end <see cref="ErrorCode.OutcomeUnknown"/>.
    /// </summary>
    /// <remarks>
    /// <c>limit</c>: Time limit of the call. After it and 15 seconds the end is unknown.<br/>
    /// <c>with</c>: Can run more than once, each time with a new unit of work.
    /// </remarks>
    /// <returns>Null when this call owns the key now, else the stored answer.</returns>
    Task<StoredAnswer?> ClaimAsync(CallState call, RequestKey key, TimeSpan limit, Action<UnitOfWork>? with, CancellationToken cancellationToken);

    /// <summary>
    /// The stored answer of a finished call with the same key and content, or null. Before a visitor is counted, and after a refusal
    /// for a deleted record.
    /// </summary>
    Task<StoredAnswer?> FindAsync(CallState call, RequestKey key, CancellationToken cancellationToken);

    /// <summary>Stores the answer in the unit of work that ends the call. It also tells the unit of work how to verify its commit.</summary>
    void Finish(UnitOfWork work, RequestKey key, StoredAnswer answer);

    /// <summary>
    /// Claims and finishes in one unit of work, for a call whose whole effect is in the database: starting a job, sending an input. When
    /// the key is taken the commit throws <see cref="KeyTakenException"/>; then ask <see cref="ClaimAsync"/> for the stored answer.
    /// </summary>
    void ClaimAndFinish(UnitOfWork work, CallState call, RequestKey key, StoredAnswer answer);

    /// <summary>
    /// The call failed. Frees the key when nothing can have happened, else marks the end as unknown. Never throws; an entry that
    /// stays becomes unknown by itself.
    /// </summary>
    Task FailedAsync(CallState call, RequestKey key);
}

/// <summary>A key of one originator, site and registration.</summary>
/// <param name="Hash">Over environment, site, originator, registration and the header, so no other caller can meet it.</param>
/// <param name="Content">The original digest. Only used in memory, including comparison with pre-upgrade rows.</param>
/// <param name="Owner">Names this call among several with the same key.</param>
/// <param name="ProofKey">Derived from the original header and scoped to this caller and registration. Never stored.</param>
internal sealed record RequestKey(byte[] Hash, byte[] Content, Guid Owner, byte[] ProofKey)
{
    public TimeSpan? ResultLifetime { get; init; }

    // One byte distinguishes these digests from the unkeyed SHA-256 values written by earlier instances.
    public byte[] Protect(byte[] digest)
    {
        var proof = new byte[1 + SHA256.HashSizeInBytes];
        proof[0] = 1;
        HMACSHA256.HashData(ProofKey, digest, proof.AsSpan(1));
        return proof;
    }

    public bool Matches(byte[] stored, byte[] digest) =>
        CryptographicOperations.FixedTimeEquals(stored, stored.Length == SHA256.HashSizeInBytes ? digest : Protect(digest));
}

/// <summary>What the page gets, now and after a repetition.</summary>
/// <param name="Status">HTTP status of a success.</param>
/// <param name="Result">UTF-8 JSON. Null when it is not repeated: larger than 64 KB, or a file. The page then gets <c>already_done</c>.</param>
/// <param name="JobId">Of a started job.</param>
/// <param name="RecordDeleted">From <see cref="CallState.RecordDeleted"/>: a repetition cannot pass the check any more.</param>
/// <param name="FileHash">
/// <see cref="Files.IReceivedFile.Hash"/> before storage, or its protected value after loading. A retry reads the new file
/// to the end and checks it with <see cref="RequestKey.Matches"/> before returning the answer.
/// </param>
internal sealed record StoredAnswer(int Status, byte[]? Result, Guid? JobId = null, bool RecordDeleted = false, byte[]? FileHash = null);

/// <summary>Hashes for keys and contents.</summary>
internal static class KeyHash
{
    // Most keys and content digests fit in a small buffer. Keep the same length prefixes on both paths.
    private const int Capacity = 512;

    /// <summary>SHA-256 over the parts, each with its length first, so that moved borders give another hash.</summary>
    public static byte[] Of(params ReadOnlySpan<byte[]> parts)
    {
        Span<byte> buffer = stackalloc byte[Capacity];
        var used = 0;
        foreach (var part in parts)
        {
            if (part.Length > Capacity - used - sizeof(int)) return Large(parts);
            BinaryPrimitives.WriteInt32BigEndian(buffer[used..], part.Length);
            part.CopyTo(buffer[(used + sizeof(int))..]);
            used += sizeof(int) + part.Length;
        }

        return SHA256.HashData(buffer[..used]);
    }

    public static byte[] Of(params ReadOnlySpan<string> parts)
    {
        Span<byte> buffer = stackalloc byte[Capacity];
        var used = 0;
        try
        {
            foreach (var part in parts)
            {
                var length = Encoding.UTF8.GetByteCount(part);
                if (length > Capacity - used - sizeof(int))
                {
                    var bytes = new byte[parts.Length][];
                    for (var index = 0; index < parts.Length; index++) bytes[index] = Encoding.UTF8.GetBytes(parts[index]);
                    return Large(bytes);
                }

                BinaryPrimitives.WriteInt32BigEndian(buffer[used..], length);
                used += sizeof(int);
                used += Encoding.UTF8.GetBytes(part, buffer[used..]);
            }

            return SHA256.HashData(buffer[..used]);
        }
        finally
        {
            // The original idempotency key may have been one of the parts.
            CryptographicOperations.ZeroMemory(buffer[..used]);
        }
    }

    private static byte[] Large(ReadOnlySpan<byte[]> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (var part in parts)
        {
            BinaryPrimitives.WriteInt32BigEndian(length, part.Length);
            hash.AppendData(length);
            hash.AppendData(part);
        }

        return hash.GetHashAndReset();
    }
}
