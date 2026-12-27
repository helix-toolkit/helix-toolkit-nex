using System.Numerics;
using System.Text;
using glTFLoader.Schema;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.glTF.Internal;
using HelixToolkit.Nex.glTF.Tests.Mocks;
using HelixToolkit.Nex.Shaders;

namespace HelixToolkit.Nex.glTF.Tests.Unit;

/// <summary>
/// Malicious or corrupted files must be rejected with a diagnostic instead of reading files outside
/// the model directory, allocating memory the file cannot back, or overflowing the stack.
/// </summary>
[TestClass]
public class UntrustedFileTests
{
    private const uint Magic = 0x46546C67;
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinChunk = 0x004E4942;

    private string _directory = null!;

    [TestInitialize]
    public void Setup()
    {
        _directory = Path.Join(Path.GetTempPath(), $"untrusted_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(_directory, "model"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        Directory.Delete(_directory, true);
    }

    private string WriteModel(string name, byte[] content)
    {
        var path = Path.Join(_directory, "model", name);
        File.WriteAllBytes(path, content);
        return path;
    }

    // ---- External files ----

    [TestMethod]
    [DataRow("../secret.bin")]
    [DataRow("%2e%2e/secret.bin")]
    [DataRow("..%2Fsecret.bin")]
    [DataRow("sub/../../secret.bin")]
    [DataRow("../model-other/secret.bin")]
    public async Task Import_BufferOutsideDirectory_IsRejected(string uri)
    {
        File.WriteAllBytes(Path.Join(_directory, "secret.bin"), new byte[4]);
        var path = WriteModel(
            "a.gltf",
            Encoding.UTF8.GetBytes(
                $$"""{"asset":{"version":"2.0"},"buffers":[{"byteLength":4,"uri":"{{uri}}"}]}"""
            )
        );

        AssertError(new Importer().Import(path, null!), "outside the directory");
        AssertError(await new Importer().ImportAsync(path, null!), "outside the directory");
    }

    private static void AssertError(ImportResult result, string message)
    {
        Assert.IsFalse(result.Success);
        Assert.IsTrue(
            result.Diagnostics.Any(d =>
                d.Severity == DiagnosticSeverity.Error && d.Message.Contains(message)
            ),
            string.Join("; ", result.Diagnostics.Select(d => d.Message))
        );
    }

    [TestMethod]
    public void ResolveUri_AllowsOnlyFilesBelowTheDirectory()
    {
        var root = Path.Join(_directory, "model");
        bool Resolve(string uri, bool allowOutside, out string? path) =>
            ExternalUriResolver.TryResolve(root, uri, allowOutside, out path, out _);

        Assert.IsTrue(Resolve("a%20b.bin", false, out var resolved));
        Assert.AreEqual(Path.Join(root, "a b.bin"), resolved);
        Assert.IsTrue(Resolve("sub/../c.bin", false, out resolved));
        Assert.AreEqual(Path.Join(root, "c.bin"), resolved);
        Assert.IsTrue(Resolve("..name.bin", false, out _));

        // The same prefix does not make it the same directory
        Assert.IsFalse(Resolve("../model2/c.bin", false, out _));
        Assert.IsFalse(Resolve(".", false, out _));
        // Absolute paths are rejected even when they point into the directory
        var absolute = Path.Join(root, "c.bin");
        Assert.IsFalse(Resolve(absolute, false, out _));
        if (OperatingSystem.IsWindows())
        {
            Assert.IsFalse(Resolve(@"\\server\share\c.bin", false, out _));
            Assert.IsFalse(Resolve("//server/share/c.bin", false, out _));
            Assert.IsFalse(Resolve("C:c.bin", false, out _));
        }
        Assert.IsFalse(Resolve("a%00.bin", true, out _));

        Assert.IsTrue(Resolve("../c.bin", true, out resolved));
        Assert.AreEqual(Path.Join(_directory, "c.bin"), resolved);
        Assert.IsTrue(Resolve(absolute, true, out resolved));
        Assert.AreEqual(absolute, resolved);
    }

    [TestMethod]
    public void ResolveUri_DriveRootIsADirectory()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(_directory))!;
        Assert.IsTrue(ExternalUriResolver.TryResolve(root, "a.bin", false, out var path, out _));
        Assert.AreEqual(Path.Join(root, "a.bin"), path);
    }

    // ---- GLB container ----

    private static byte[] Glb(uint? totalLength, params (uint Length, uint Type, byte[] Data)[] chunks)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Magic);
        writer.Write(2u);
        writer.Write(totalLength ?? (uint)(12 + chunks.Sum(c => 8 + c.Data.Length)));
        foreach (var (length, type, data) in chunks)
        {
            writer.Write(length);
            writer.Write(type);
            writer.Write(data);
        }
        return stream.ToArray();
    }

    private static readonly byte[] _json = Encoding.UTF8.GetBytes(
        """{"asset":{"version":"2.0"},"buffers":[{"byteLength":4}]}"""
    );

    private static (uint, uint, byte[]) Json(uint? length = null) =>
        (length ?? (uint)_json.Length, JsonChunk, _json);

    [TestMethod]
    [DataRow(0x7FFFFFF0u)]
    [DataRow(0xFFFFFFFFu)]
    [DataRow(1000u)]
    public void Import_GlbJsonChunkLongerThanFile_IsRejected(uint length)
    {
        AssertError(new Importer().Import(WriteModel("a.glb", Glb(null, Json(length))), null!), "chunk declares");
        // The container is detected by content, not only by extension
        AssertError(new Importer().Import(WriteModel("a.gltf", Glb(null, Json(length))), null!), "chunk declares");
        // A total length that agrees with the chunk does not help
        AssertError(
            new Importer().Import(WriteModel("b.glb", Glb(uint.MaxValue, Json(length))), null!),
            "header declares"
        );
    }

    [TestMethod]
    [DataRow(0x7FFFFFF0u)]
    [DataRow(0xFFFFFFFFu)]
    [DataRow(5u)]
    public void Import_GlbBinaryChunkLongerThanFile_IsRejected(uint length)
    {
        var glb = Glb(null, Json(), (length, BinChunk, new byte[4]));
        AssertError(new Importer().Import(WriteModel("a.glb", glb), null!), "chunk declares");
    }

    [TestMethod]
    public void ReadBinaryChunk_ReturnsOnlyTheBinaryChunk()
    {
        byte[] data = [1, 2, 3, 4];
        Assert.AreSequenceEqual(
            data,
            GlbContainer.ReadBinaryChunk(WriteModel("a.glb", Glb(null, Json(), (4, BinChunk, data))))
        );
        // Unknown chunks are ignored
        Assert.AreSequenceEqual(
            data,
            GlbContainer.ReadBinaryChunk(
                WriteModel("b.glb", Glb(null, Json(), (4, 0x12345678, new byte[4]), (4, BinChunk, data)))
            )
        );
        Assert.IsEmpty(GlbContainer.ReadBinaryChunk(WriteModel("c.glb", Glb(null, Json()))));
    }

    [TestMethod]
    public void ValidateGlb_MalformedHeader_Throws()
    {
        void AssertInvalid(byte[] glb)
        {
            using var stream = new MemoryStream(glb);
            Assert.ThrowsExactly<InvalidDataException>(() => GlbContainer.Validate(stream));
        }

        AssertInvalid([]);
        AssertInvalid(Glb(null, Json())[..16]);
        AssertInvalid(Glb(null, (4, BinChunk, new byte[4])));
        AssertInvalid(Glb(0, Json()));
        var version = Glb(null, Json());
        version[4] = 1;
        AssertInvalid(version);
    }

    // ---- Accessor counts ----

    private static Accessor Bufferless(
        Accessor.TypeEnum type,
        int count,
        Accessor.ComponentTypeEnum componentType = Accessor.ComponentTypeEnum.FLOAT
    ) =>
        new()
        {
            Type = type,
            ComponentType = componentType,
            Count = count,
        };

    [TestMethod]
    public void BufferlessAccessor_CountIsLimited()
    {
        const int Huge = int.MaxValue;
        var model = new Gltf
        {
            Accessors =
            [
                Bufferless(Accessor.TypeEnum.SCALAR, Huge),
                Bufferless(Accessor.TypeEnum.VEC3, Huge),
                Bufferless(Accessor.TypeEnum.VEC4, Huge),
                Bufferless(Accessor.TypeEnum.MAT4, Huge),
                Bufferless(Accessor.TypeEnum.VEC4, Huge, Accessor.ComponentTypeEnum.UNSIGNED_BYTE),
                Bufferless(Accessor.TypeEnum.SCALAR, 11),
                Bufferless(Accessor.TypeEnum.SCALAR, 10),
            ],
        };
        var reader = new AccessorReader(model, [], maxBufferlessCount: 10);

        Assert.IsFalse(reader.ReadKeyframeTimes(0, out var times, out var error));
        Assert.IsEmpty(times);
        StringAssert.Contains(error, nameof(ImporterConfig.MaxBufferlessAccessorCount));
        Assert.IsFalse(reader.ReadScalars(0, out _, out _));
        Assert.IsFalse(reader.ReadKeyframeValues(1, Accessor.TypeEnum.VEC3, out _, out _));
        Assert.IsFalse(reader.ReadVector3s(1, [], out _));
        Assert.IsFalse(reader.ReadMatrices(3, []));
        Assert.IsFalse(reader.ReadJointInfluences(4, 2, new FastList<GpuJointInfluence>(), out _));
        Assert.ThrowsExactly<InvalidDataException>(() => reader.ReadPositions(1, new FastList<Vector4>()));
        Assert.ThrowsExactly<InvalidDataException>(() => reader.ReadColors(2, new FastList<Vector4>()));

        Assert.IsFalse(reader.ReadScalars(5, out _, out _));
        Assert.IsTrue(reader.ReadScalars(6, out var values, out _));
        Assert.HasCount(10, values);
    }

    [TestMethod]
    public void ValidateAccessor_OverflowingOffsets_AreRejected()
    {
        var model = new Gltf
        {
            Buffers = [new glTFLoader.Schema.Buffer { ByteLength = 16 }],
            BufferViews = [new BufferView { Buffer = 0, ByteOffset = int.MaxValue, ByteLength = 16 }],
            Accessors =
            [
                new Accessor
                {
                    BufferView = 0,
                    ByteOffset = int.MaxValue,
                    Type = Accessor.TypeEnum.SCALAR,
                    ComponentType = Accessor.ComponentTypeEnum.FLOAT,
                    Count = 1,
                },
            ],
        };
        Assert.IsFalse(new AccessorReader(model, [new byte[16]]).ValidateAccessor(0, out _));
    }

    [TestMethod]
    [DataRow("POSITION")]
    [DataRow("NORMAL")]
    [DataRow("TEXCOORD_0")]
    [DataRow("COLOR_0")]
    [DataRow("indices")]
    public async Task ConvertPrimitive_HugeBufferlessAccessor_IsSkipped(string semantic)
    {
        var model = new Gltf
        {
            Accessors =
            [
                Bufferless(Accessor.TypeEnum.VEC3, 3),
                Bufferless(Accessor.TypeEnum.VEC3, int.MaxValue),
            ],
        };
        var primitive = new MeshPrimitive
        {
            Attributes = new Dictionary<string, int> { ["POSITION"] = 0 },
            Mode = MeshPrimitive.ModeEnum.TRIANGLES,
        };
        if (semantic == "indices")
        {
            primitive.Indices = 1;
        }
        else
        {
            primitive.Attributes[semantic] = 1;
        }
        var diagnostics = new List<ImportDiagnostic>();
        using var geometries = new StubGeometryManager();
        var converter = CreateMeshConverter(model, geometries, diagnostics);

        Assert.IsNull(converter.ConvertPrimitive(model, primitive, 0, 0).geometry);
        Assert.IsNull((await converter.ConvertPrimitiveAsync(model, primitive, 0, 0)).geometry);
        Assert.HasCount(2, diagnostics);
        Assert.IsTrue(
            diagnostics.All(d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains(semantic))
        );
    }

    private static MeshConverter CreateMeshConverter(
        Gltf model,
        StubGeometryManager geometries,
        List<ImportDiagnostic> diagnostics
    ) =>
        new(
            geometries,
            new AccessorReader(model, []),
            diagnostics,
            new ResourceManifest(),
            MeshConverterTestDefaults.Config,
            MeshConverterTestDefaults.Decoder,
            false
        );

    // ---- Instancing ----

    [TestMethod]
    public void ReadInstances_HugeBufferlessAccessor_IsRejected()
    {
        var model = new Gltf { Accessors = [Bufferless(Accessor.TypeEnum.VEC3, int.MaxValue)] };
        var diagnostics = new List<ImportDiagnostic>();
        var reader = new InstanceTransformReader(new AccessorReader(model, []));
        var data = new InstancingExtensionData(0, null, null, int.MaxValue, []);

        Assert.IsFalse(reader.TryRead(model, data, 0, [], diagnostics, out var error));
        Assert.AreEqual(InstanceReadError.TranslationData, error);
        Assert.HasCount(1, diagnostics);
    }

    [TestMethod]
    public void ReadInstances_ReportsALimitedNumberOfInstances()
    {
        const int Count = 1000;
        var (model, accessorReader) = AccessorReaderSkinTests.CreateModel(
            (new byte[Count * 16], Bufferless(Accessor.TypeEnum.VEC4, Count)),
            (
                AccessorReaderSkinTests.Floats(
                    [.. Enumerable.Repeat(new[] { 1f, 2f, 3f }, Count).SelectMany(v => v)]
                ),
                Bufferless(Accessor.TypeEnum.VEC3, Count)
            )
        );
        var diagnostics = new List<ImportDiagnostic>();
        var output = new FastList<InstanceTransform>();
        var reader = new InstanceTransformReader(accessorReader);

        Assert.IsTrue(
            reader.TryRead(model, new InstancingExtensionData(null, 0, 1, Count, []), 0, output, diagnostics, out _)
        );
        Assert.AreEqual(Count, output.Count);
        Assert.HasCount(2 * (InstanceTransformReader.MaxInstanceDiagnostics + 1), diagnostics);

        // Without data every rotation is degenerate, which is one problem
        model.Accessors[0].BufferView = null;
        diagnostics.Clear();
        Assert.IsTrue(
            reader.TryRead(model, new InstancingExtensionData(null, 0, null, Count, []), 0, [], diagnostics, out _)
        );
        Assert.HasCount(1, diagnostics);
    }
}
