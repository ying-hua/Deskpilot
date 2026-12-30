using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;

namespace DeskPilot.Windowing;

internal static class CaptureInterop
{
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, in Guid iid);
    }

    internal static GraphicsCaptureItem CreateItem(nint window)
    {
        using var dpi = new WindowCatalog.PhysicalPixels();
        var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        var item = factory.CreateForWindow(window, in iid);
        if (item == 0)
            throw new InvalidOperationException("Windows did not provide a capture item for this window.");
        try
        {
            return GraphicsCaptureItem.FromAbi(item);
        }
        finally
        {
            Marshal.Release(item);
        }
    }

    internal static IDirect3DDevice CreateDevice()
    {
        const uint hardware = 1, bgraSupport = 0x20, sdkVersion = 7;
        var dxgiIid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
        nint d3d = 0, dxgi = 0, inspectable = 0;
        try
        {
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, hardware, 0, bgraSupport, 0, 0,
                sdkVersion, out d3d, 0, 0));
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3d, in dxgiIid, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out inspectable));
            return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        }
        finally
        {
            if (inspectable != 0) Marshal.Release(inspectable);
            if (dxgi != 0) Marshal.Release(dxgi);
            if (d3d != 0) Marshal.Release(d3d);
        }
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        nint featureLevels, uint featureLevelCount, uint sdkVersion, out nint device,
        nint selectedFeatureLevel, nint immediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint device);
}
