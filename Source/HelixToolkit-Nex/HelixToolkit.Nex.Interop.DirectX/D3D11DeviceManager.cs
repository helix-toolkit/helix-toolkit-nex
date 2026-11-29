using Microsoft.Extensions.Logging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace HelixToolkit.Nex.Interop.DirectX;

/// <summary>
/// Manages the D3D11 device and provides the DXGI adapter LUID.
/// Shared by the WPF, WinUI, and Avalonia interop paths.
/// <para>
/// By default the adapter with the most dedicated video memory is selected, preserving the
/// historical discrete-GPU behavior. Callers that need a specific adapter can pass an explicit
/// 8-byte LUID. The WPF and Avalonia interop paths use the LUID of the display adapter so that
/// their shared textures can be opened or imported on the same adapter.
/// </para>
/// </summary>
public sealed unsafe class D3D11DeviceManager : IDisposable
{
    private static readonly ILogger _logger = LogManager.Create<D3D11DeviceManager>();
    private ID3D11Device _device;
    private ID3D11DeviceContext _deviceContext;
    private bool _disposed;

    /// <summary>
    /// The D3D11 device.
    /// </summary>
    public ID3D11Device Device => _device;

    /// <summary>
    /// The immediate device context.
    /// </summary>
    public ID3D11DeviceContext DeviceContext => _deviceContext;

    /// <summary>
    /// The DXGI adapter LUID as an 8-byte array, matching the format used by
    /// <c>VulkanContextConfig.RequiredDeviceLuid</c>.
    /// </summary>
    public byte[] AdapterLuid { get; }

    /// <summary>
    /// Creates a device using the adapter with the most dedicated video memory.
    /// </summary>
    public D3D11DeviceManager()
        : this(null, false) { }

    /// <summary>
    /// Creates a device on the adapter with the supplied 8-byte LUID.
    /// </summary>
    /// <param name="adapterLuid">
    /// The LUID of the DXGI adapter to use. The value must be exactly 8 bytes, in the same
    /// little-endian layout as <see cref="AdapterLuid"/> and
    /// <c>VulkanContextConfig.RequiredDeviceLuid</c>.
    /// </param>
    public D3D11DeviceManager(byte[] adapterLuid)
        : this(adapterLuid, true) { }

    private D3D11DeviceManager(byte[]? adapterLuid, bool requireLuid)
    {
        if (requireLuid && !LuidUtils.IsValid(adapterLuid))
        {
            throw new ArgumentException(
                "A LUID-based adapter selection requires an 8-byte LUID.",
                nameof(adapterLuid)
            );
        }

        DXGI.CreateDXGIFactory1(out IDXGIFactory1? factory).CheckError();
        using var f = factory;
        if (factory == null)
        {
            throw new InvalidOperationException("Failed to create DXGI Factory.");
        }

        using var adapter = FindAdapter(factory, requireLuid ? adapterLuid : null);
        if (adapter is null)
        {
            throw new NotSupportedException("No suitable graphics card found.");
        }

        _logger.LogInformation(
            "Using adapter: {Description}, Dedicated Memory: {DedicatedMemory} MB, LUID: {Luid}",
            adapter.Description.Description,
            adapter.Description.DedicatedVideoMemory / (1024 * 1024),
            Convert.ToHexString(LuidUtils.ToBytes(adapter.Description.Luid))
        );

        D3D11
            .D3D11CreateDevice(
                adapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0],
                out _device,
                out _deviceContext
            )
            .CheckError();

        AdapterLuid = RetrieveAdapterLuid();
    }

    /// <summary>
    /// Finds the adapter matching the requested LUID, or the hardware adapter with the most
    /// dedicated video memory when no LUID is supplied. Microsoft Basic Render adapters are skipped.
    /// </summary>
    private static IDXGIAdapter? FindAdapter(IDXGIFactory1 factory, byte[]? requiredLuid)
    {
        if (requiredLuid is not null)
        {
            for (int i = 0; factory.EnumAdapters((uint)i, out IDXGIAdapter? adapter).Success; i++)
            {
                var desc = adapter!.Description;
                if (
                    !IsBasicRenderAdapter(desc)
                    && LuidUtils.Matches(requiredLuid, desc.Luid)
                )
                {
                    return adapter;
                }

                adapter.Dispose();
            }

            throw new NotSupportedException(
                $"No DXGI adapter matches the required LUID '{Convert.ToHexString(requiredLuid)}'."
            );
        }

        IDXGIAdapter? bestAdapter = null;
        ulong bestDedicatedMemory = 0;

        for (int i = 0; factory.EnumAdapters((uint)i, out IDXGIAdapter? adapter).Success; i++)
        {
            var desc = adapter!.Description;

            if (IsBasicRenderAdapter(desc))
            {
                adapter.Dispose();
                continue;
            }

            if (
                bestAdapter is null
                || desc.DedicatedVideoMemory > bestDedicatedMemory
            )
            {
                bestAdapter?.Dispose();
                bestAdapter = adapter;
                bestDedicatedMemory = desc.DedicatedVideoMemory;
            }
            else
            {
                adapter.Dispose();
            }
        }

        // On a pure integrated GPU, some drivers report zero dedicated video memory. Fall back to
        // the first hardware adapter instead of failing with "no suitable graphics card".
        if (bestAdapter is null)
        {
            for (int i = 0; factory.EnumAdapters((uint)i, out IDXGIAdapter? adapter).Success; i++)
            {
                if (!IsBasicRenderAdapter(adapter!.Description))
                {
                    return adapter;
                }

                adapter.Dispose();
            }
        }

        return bestAdapter;
    }

    /// <summary>
    /// Returns <c>true</c> for the Microsoft Basic Render Driver, which cannot be used for
    /// shared-texture interop.
    /// </summary>
    private static bool IsBasicRenderAdapter(AdapterDescription description) =>
        description.VendorId == 0x1414 && description.DeviceId == 0x8c;

    private byte[] RetrieveAdapterLuid()
    {
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        IDXGIAdapter? adapter = null;

        try
        {
            dxgiDevice.GetAdapter(out adapter).CheckError();
            return LuidUtils.ToBytes(adapter.Description.Luid);
        }
        finally
        {
            adapter?.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _deviceContext.Dispose();
        _device.Dispose();
    }
}
