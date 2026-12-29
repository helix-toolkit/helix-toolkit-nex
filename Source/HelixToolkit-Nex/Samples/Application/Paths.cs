namespace HelixToolkit.Nex.Sample.Application;

public static class Paths
{
    public static readonly string AssetsDir = FindAssetsDirectory();

    public static readonly string AssetsTextureDir = Path.Combine(AssetsDir, "Textures");

    /// <summary>
    /// The compiled shaders of all samples.
    /// </summary>
    public static readonly string ShaderCacheDir = Path.Join(
        // Without Create, the path is empty on Linux if the folder does not exist
        Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create
        ),
        "HelixToolkit.Nex",
        "Samples",
        "ShaderCache"
    );

    private static string FindAssetsDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var assets = Path.Combine(dir.FullName, "Assets");
            if (Directory.Exists(assets))
                return assets;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate the Assets directory.");
    }
}
