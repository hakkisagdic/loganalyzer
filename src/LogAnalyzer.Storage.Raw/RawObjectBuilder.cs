using System.Globalization;
using System.Security.Cryptography;
using ZstdSharp;

namespace LogAnalyzer.Storage.Raw;

/// <param name="EventId">Kaydın kimliği.</param>
/// <param name="Offset">Sıkıştırılmamış NDJSON içindeki bayt konumu.</param>
/// <param name="Length">Satırın uzunluğu (satır sonu hariç).</param>
public sealed record RawRefEntry(Guid EventId, long Offset, int Length)
{
    /// <summary>
    /// <c>ClickHouse.raw_ref</c> biçimi: <c>&lt;object_key&gt;#&lt;offset&gt;:&lt;length&gt;</c>
    /// (F1 §7.1).
    /// </summary>
    public string ToRawRef(string objectKey) => string.Create(
        CultureInfo.InvariantCulture,
        $"{objectKey}#{Offset}:{Length}");
}

public sealed record BuiltRawObject(
    byte[] Compressed,
    string Sha256,
    int EventCount,
    DateTimeOffset TsFrom,
    DateTimeOffset TsTo,
    IReadOnlyList<RawRefEntry> Refs)
{
    public long ByteSize => Compressed.LongLength;
}

/// <summary>
/// Tek bir arşiv nesnesini kurar: NDJSON satırlarını biriktirir, her satırın
/// <b>sıkıştırılmamış</b> konumunu tutar, sonunda ZSTD'ler ve sha256'sını alır.
///
/// <para>
/// Konumlar sıkıştırma öncesine göre: zstd akışı aranabilir (seekable) değil,
/// yani okuma yolu nesneyi açıp o konuma gidiyor. Bunun bedeli tek kaydı okumak
/// için nesnenin tamamını açmak; kazancı, sıkıştırma parametreleri değişse bile
/// eski <c>raw_ref</c>'lerin geçerli kalması.
/// </para>
///
/// <para>
/// sha256 <b>sıkıştırılmış</b> baytların üzerinden alınıyor — depodan geri
/// okunan şey o. İçerik üzerinden alınsaydı, sıkıştırıcı sürümü değiştiğinde
/// doğrulama sahte uyuşmazlık üretirdi.
/// </para>
/// </summary>
public sealed class RawObjectBuilder
{
    // SOH sınırının (< 85.000 bayt) altında kalan kademeli parçalar: küçük
    // gruplar 1 MB taban ayırmaz, büyük gruplar Array.Resize katlaması yapmaz.
    private const int InitialChunkSize = 4 * 1024;
    private const int MediumChunkSize = 16 * 1024;
    private const int MaxChunkSize = 64 * 1024;

    private readonly List<(byte[] Buffer, int Count)> _chunks = [];
    private readonly List<RawRefEntry> _refs = [];
    private long _writtenCount;
    private DateTimeOffset _tsFrom = DateTimeOffset.MaxValue;
    private DateTimeOffset _tsTo = DateTimeOffset.MinValue;

    public int EventCount => _refs.Count;

    public long UncompressedBytes => _writtenCount;

    internal long AllocatedBytes
    {
        get
        {
            long total = 0;
            foreach (var (buffer, _) in _chunks)
            {
                total += buffer.Length;
            }

            return total;
        }
    }

    public bool IsEmpty => _refs.Count == 0;

    public void Add(Guid eventId, DateTimeOffset timestamp, ReadOnlySpan<byte> ndjsonLine)
    {
        _refs.Add(new RawRefEntry(eventId, _writtenCount, ndjsonLine.Length));

        WriteBytes(ndjsonLine);
        WriteBytes("\n"u8);

        if (timestamp < _tsFrom)
        {
            _tsFrom = timestamp;
        }

        if (timestamp > _tsTo)
        {
            _tsTo = timestamp;
        }
    }

    public BuiltRawObject Build(int compressionLevel)
    {
        if (IsEmpty)
        {
            throw new InvalidOperationException("Boş nesne yazılmaz.");
        }

        ReadOnlySpan<byte> plain = _chunks.Count == 1
            ? _chunks[0].Buffer.AsSpan(0, _chunks[0].Count)
            : CombineChunks();

        using var compressor = new Compressor(compressionLevel);
        var compressed = compressor.Wrap(plain).ToArray();

        return new BuiltRawObject(
            compressed,
            Convert.ToHexString(SHA256.HashData(compressed)).ToLowerInvariant(),
            _refs.Count,
            _tsFrom,
            _tsTo,
            _refs);
    }

    private void WriteBytes(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            if (_chunks.Count == 0 || _chunks[^1].Count == _chunks[^1].Buffer.Length)
            {
                var nextSize = _chunks.Count switch
                {
                    0 => InitialChunkSize,
                    1 => MediumChunkSize,
                    _ => MaxChunkSize,
                };
                _chunks.Add((new byte[nextSize], 0));
            }

            var lastIndex = _chunks.Count - 1;
            var (buffer, count) = _chunks[lastIndex];
            var toCopy = Math.Min(data.Length, buffer.Length - count);

            data[..toCopy].CopyTo(buffer.AsSpan(count));
            _chunks[lastIndex] = (buffer, count + toCopy);
            _writtenCount += toCopy;
            data = data[toCopy..];
        }
    }

    private byte[] CombineChunks()
    {
        var combined = new byte[checked((int)_writtenCount)];
        var offset = 0;

        foreach (var (buffer, count) in _chunks)
        {
            Buffer.BlockCopy(buffer, 0, combined, offset, count);
            offset += count;
        }

        return combined;
    }

    /// <summary>Nesneyi açıp istenen konumdaki satırı verir.</summary>
    public static ReadOnlyMemory<byte> ExtractLine(ReadOnlySpan<byte> compressed, long offset, int length)
    {
        using var decompressor = new Decompressor();
        var plain = decompressor.Unwrap(compressed).ToArray();

        if (offset < 0 || length < 0 || offset + length > plain.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offset),
                "raw_ref nesnenin dışını gösteriyor — manifest ile nesne ayrışmış olabilir.");
        }

        return plain.AsMemory((int)offset, length);
    }

    public static byte[] Decompress(ReadOnlySpan<byte> compressed)
    {
        using var decompressor = new Decompressor();
        return decompressor.Unwrap(compressed).ToArray();
    }
}
