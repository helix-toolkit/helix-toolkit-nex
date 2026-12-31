using System.Buffers.Binary;

namespace HelixToolkit.Nex.glTF.Internal;

/// <summary>
/// Validates the binary container of a GLB file before any of its declared lengths is used to
/// allocate memory.
/// </summary>
internal static class GlbContainer
{
    private const uint Magic = 0x46546C67; // "glTF"
    private const uint SupportedVersion = 2;
    private const uint JsonChunkType = 0x4E4F534A; // "JSON"
    private const uint BinChunkType = 0x004E4942; // "BIN\0"
    private const int HeaderSize = 12;
    private const int ChunkHeaderSize = 8;

    /// <summary>
    /// The location of a chunk's data within the file.
    /// </summary>
    internal readonly record struct Chunk(long Offset, int Length);

    /// <summary>
    /// Determines whether the stream starts with the GLB magic number. The position is restored.
    /// </summary>
    public static bool HasMagic(Stream stream)
    {
        long start = stream.Position;
        Span<byte> bytes = stackalloc byte[4];
        int read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        stream.Position = start;
        return read == bytes.Length && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == Magic;
    }

    /// <summary>
    /// Validates the header and all chunk lengths against the stream length.
    /// </summary>
    /// <param name="stream">A seekable stream containing the whole GLB file.</param>
    /// <returns>The first binary chunk, or <see langword="null"/> when the file has none.</returns>
    /// <exception cref="InvalidDataException">The container is malformed or truncated.</exception>
    public static Chunk? Validate(Stream stream)
    {
        if (stream.Length < HeaderSize + ChunkHeaderSize)
        {
            throw new InvalidDataException("The GLB file is too small to contain a header and a JSON chunk.");
        }

        Span<byte> header = stackalloc byte[HeaderSize];
        stream.Position = 0;
        stream.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic)
        {
            throw new InvalidDataException("Invalid GLB magic number.");
        }
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (version != SupportedVersion)
        {
            throw new InvalidDataException($"Unsupported GLB version {version}.");
        }
        long totalLength = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        if (totalLength > stream.Length)
        {
            throw new InvalidDataException(
                $"The GLB header declares {totalLength} bytes but the file is only {stream.Length} bytes."
            );
        }

        long position = HeaderSize;
        bool isFirst = true;
        Chunk? binary = null;
        Span<byte> chunkHeader = stackalloc byte[ChunkHeaderSize];
        while (totalLength - position >= ChunkHeaderSize)
        {
            stream.Position = position;
            stream.ReadExactly(chunkHeader);
            position += ChunkHeaderSize;
            long length = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..]);
            if (length > totalLength - position || length > Array.MaxLength)
            {
                throw new InvalidDataException(
                    $"A GLB chunk declares {length} bytes but only {totalLength - position} bytes remain."
                );
            }
            if (isFirst && type != JsonChunkType)
            {
                throw new InvalidDataException("The first GLB chunk is not a JSON chunk.");
            }
            // Chunks of unknown types must be ignored.
            if (type == BinChunkType && binary is null)
            {
                binary = new Chunk(position, (int)length);
            }
            isFirst = false;
            position += length;
        }

        if (isFirst)
        {
            throw new InvalidDataException("The GLB file has no JSON chunk.");
        }
        return binary;
    }

    /// <summary>
    /// Reads the binary chunk of a GLB file.
    /// </summary>
    /// <returns>The chunk data, or an empty array when the file has no binary chunk.</returns>
    /// <exception cref="InvalidDataException">The container is malformed or truncated.</exception>
    public static byte[] ReadBinaryChunk(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        if (Validate(stream) is not { } chunk)
        {
            return [];
        }
        var data = new byte[chunk.Length];
        stream.Position = chunk.Offset;
        stream.ReadExactly(data);
        return data;
    }
}
