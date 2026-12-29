using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace HelixToolkit.Nex.Graphics.Vulkan;

/// <summary>
/// Keeps compiled SPIR-V on disk, so that unchanged shaders are not compiled again when the application
/// starts. The key covers everything the compiler gets to see, so a changed shader is simply a new entry.
/// </summary>
/// <remarks>
/// A cache failure never fails a shader: an unreadable or damaged entry is compiled again. Threads and
/// processes can share a directory.
/// </remarks>
internal sealed class SpirvDiskCache
{
    public const string FileExtension = ".hxspv";
    public const long DefaultMaxBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Raise it when the file format or the options in <see cref="ShaderUtils.CompileShader"/> change.
    /// </summary>
    private const int FormatVersion = 1;
    private const uint Magic = 0x43535848; // "HXSC"
    private const int HeaderSize = sizeof(uint) + SHA256.HashSizeInBytes;
    private const string TempExtension = FileExtension + ".tmp";

    // Limits the writes for keeping track of the last use
    private static readonly TimeSpan TouchInterval = TimeSpan.FromDays(1);
    private static readonly TimeSpan AbandonedTempFileAge = TimeSpan.FromDays(1);

    private static readonly ILogger _logger = LogManager.Create<SpirvDiskCache>();

    private readonly string _directory;
    private readonly string _environment;
    private readonly long _maxBytes;
    private readonly Lock _sizeLock = new();

    // Does not include what others have written since the last trim
    private long _totalBytes;
    private volatile bool _canWrite = true;

    private SpirvDiskCache(string directory, string environment, long maxBytes)
    {
        _directory = directory;
        _environment = environment;
        _maxBytes = maxBytes;
    }

    /// <summary>
    /// Opens the cache of a device. The device limits are an input of the compiler.
    /// </summary>
    /// <returns><c>null</c> if no directory is given or it cannot be used.</returns>
    public static SpirvDiskCache? Open(string? directory, in VkPhysicalDeviceProperties device) =>
        Open(
            directory,
            $"{device.vendorID:X}|{device.deviceID:X}|{(uint)device.driverVersion:X}|{(uint)device.apiVersion:X}"
        );

    /// <param name="directory">The directory. It is created if needed.</param>
    /// <param name="device">Identifies the device and its driver.</param>
    /// <param name="maxBytes">The least recently used entries are deleted above this size.</param>
    internal static SpirvDiskCache? Open(
        string? directory,
        string device,
        long maxBytes = DefaultMaxBytes
    )
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }
        try
        {
            var fullPath = Directory.CreateDirectory(directory).FullName;
            var compiler = typeof(Glslang.NET.Shader).Assembly;
            var compilerVersion =
                compiler
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion ?? compiler.GetName().Version?.ToString();
            var cache = new SpirvDiskCache(
                fullPath,
                $"{FormatVersion}|{compilerVersion}|{device}",
                maxBytes
            );
            cache.Trim();
            return cache;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
            )
        {
            _logger.LogWarning(
                ex,
                "Cannot use the shader cache directory '{DIRECTORY}'. Shaders are compiled at every start.",
                directory
            );
            return null;
        }
    }

    /// <summary>
    /// Gets the key of a shader.
    /// </summary>
    /// <param name="stage">The shader stage.</param>
    /// <param name="source">The source as passed to the compiler, with all includes resolved.</param>
    /// <param name="defines">The defines, in the order in which they are passed to the compiler.</param>
    public string GetKey(VkShaderStageFlags stage, string source, ShaderDefine[]? defines)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(_environment);
        Append(stage.ToString());
        Append(source);
        foreach (var define in defines ?? [])
        {
            Append(define.ToString());
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        // With the length, so that text cannot move from one part to the next
        void Append(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
    }

    /// <summary>
    /// Loads the SPIR-V of a shader.
    /// </summary>
    /// <returns><c>false</c> if the shader must be compiled.</returns>
    public bool TryLoad(string key, out uint[] spirv)
    {
        spirv = [];
        var path = GetPath(key);
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }
            var file = File.ReadAllBytes(path);
            var codeSize = file.Length - HeaderSize;
            // The driver may crash on damaged code
            if (
                codeSize <= 0
                || codeSize % sizeof(uint) != 0
                || BinaryPrimitives.ReadUInt32LittleEndian(file) != Magic
                || !file.AsSpan(sizeof(uint), SHA256.HashSizeInBytes)
                    .SequenceEqual(ComputeChecksum(key, file.AsSpan(HeaderSize)))
            )
            {
                _logger.LogWarning("Compiling a shader again, since '{FILE}' is damaged.", path);
                return false;
            }
            spirv = new uint[codeSize / sizeof(uint)];
            file.AsSpan(HeaderSize).CopyTo(MemoryMarshal.AsBytes(spirv.AsSpan()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Cannot read '{FILE}'.", path);
            return false;
        }
        MarkUsed(path);
        return true;
    }

    /// <summary>
    /// Stores the SPIR-V of a shader.
    /// </summary>
    public void Store(string key, ReadOnlySpan<uint> spirv)
    {
        if (!_canWrite || spirv.IsEmpty)
        {
            return;
        }
        var code = MemoryMarshal.AsBytes(spirv);
        var file = new byte[HeaderSize + code.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(file, Magic);
        ComputeChecksum(key, code).CopyTo(file, sizeof(uint));
        code.CopyTo(file.AsSpan(HeaderSize));

        var path = GetPath(key);
        var tempPath = Path.Join(_directory, $"{key}.{Guid.NewGuid():N}{TempExtension}");
        try
        {
            try
            {
                Write();
            }
            catch (DirectoryNotFoundException)
            {
                // The user may delete the cache at any time
                Directory.CreateDirectory(_directory);
                Write();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tempPath);
            // Otherwise another process has just stored the same shader and still uses the file
            if (!File.Exists(path))
            {
                _canWrite = false;
                _logger.LogWarning(
                    ex,
                    "Cannot write to the shader cache '{DIRECTORY}'. New shaders are not cached.",
                    _directory
                );
            }
            return;
        }

        lock (_sizeLock)
        {
            _totalBytes += file.Length;
            if (_totalBytes <= _maxBytes)
            {
                return;
            }
        }
        try
        {
            Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Cannot trim the shader cache '{DIRECTORY}'.", _directory);
        }

        // Renamed when complete, so that nobody reads a partial file
        void Write()
        {
            File.WriteAllBytes(tempPath, file);
            File.Move(tempPath, path, overwrite: true);
        }
    }

    /// <summary>
    /// Deletes the least recently used entries if the cache is too large. Leaves some room, so that not
    /// every new shader has to do this again.
    /// </summary>
    private void Trim()
    {
        lock (_sizeLock)
        {
            var directory = new DirectoryInfo(_directory);
            var abandoned = DateTime.UtcNow - AbandonedTempFileAge;
            foreach (
                var temp in directory
                    .GetFiles("*" + TempExtension)
                    .Where(file => file.LastWriteTimeUtc < abandoned)
            )
            {
                TryDelete(temp.FullName);
            }

            var entries = directory
                .GetFiles("*" + FileExtension)
                .Select(file => (file.FullName, Size: GetSize(file), Used: file.LastWriteTimeUtc))
                .ToArray();
            _totalBytes = entries.Sum(entry => entry.Size);
            if (_totalBytes <= _maxBytes)
            {
                return;
            }
            var target = _maxBytes / 4 * 3;
            foreach (var entry in entries.OrderBy(entry => entry.Used))
            {
                if (_totalBytes <= target)
                {
                    break;
                }
                if (TryDelete(entry.FullName))
                {
                    _totalBytes -= entry.Size;
                }
            }
        }
    }

    private string GetPath(string key) => Path.Join(_directory, key + FileExtension);

    // With the key, so that a renamed file is not used for another shader
    private static byte[] ComputeChecksum(string key, ReadOnlySpan<byte> code)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes(key));
        hash.AppendData(code);
        return hash.GetHashAndReset();
    }

    private static void MarkUsed(string path)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now - File.GetLastWriteTimeUtc(path) > TouchInterval)
            {
                File.SetLastWriteTimeUtc(path, now);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read-only caches work as well
            _logger.LogDebug(ex, "Cannot update the time of '{FILE}'.", path);
        }
    }

    // Another process may have deleted the file since it was listed
    private static long GetSize(FileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Cannot delete '{FILE}'.", path);
            return false;
        }
    }
}
