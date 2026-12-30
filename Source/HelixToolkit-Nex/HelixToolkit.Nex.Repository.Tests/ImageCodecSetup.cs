using HelixToolkit.Nex.Textures;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HelixToolkit.Nex.Repository.Tests;

[TestClass]
public class ImageCodecSetup
{
    /// <summary>Registers the codec for the PNG and JPG images the tests load.</summary>
    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext context) => SkiaSharpCodec.Register();
}
