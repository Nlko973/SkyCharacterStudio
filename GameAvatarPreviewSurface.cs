using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace SkyCharacterStudio;

/// <summary>Transfers the already encoded SDR frame into a WPF bitmap.</summary>
internal sealed class GameAvatarPreviewSurface : IDisposable
{
    private readonly Texture2D _color;
    private readonly Texture2D _readback;
    internal RenderTargetView Target { get; }
    public int Width { get; }
    public int Height { get; }

    public GameAvatarPreviewSurface(Device device, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
        var description = new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BindFlags = BindFlags.RenderTarget,
        };
        _color = new Texture2D(device, description);
        RenderTargetView? target = null;
        try
        {
            target = new RenderTargetView(device, _color);
            description.Usage = ResourceUsage.Staging;
            description.BindFlags = BindFlags.None;
            description.CpuAccessFlags = CpuAccessFlags.Read;
            _readback = new Texture2D(device, description);
            Target = target;
        }
        catch
        {
            target?.Dispose();
            _color.Dispose();
            throw;
        }
    }

    public BitmapSource ReadBitmap(DeviceContext context)
    {
        var stride = checked(Width * 4);
        var pixels = new byte[checked(stride * Height)];
        context.CopyResource(_color, _readback);
        var read = context.MapSubresource(_readback, 0, MapMode.Read, MapFlags.None);
        try
        {
            for (var y = 0; y < Height; y++)
                Marshal.Copy(read.DataPointer + y * read.RowPitch, pixels, y * stride, stride);
        }
        finally
        {
            context.UnmapSubresource(_readback, 0);
        }
        var bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }

    public void Dispose()
    {
        _readback.Dispose();
        Target.Dispose();
        _color.Dispose();
    }
}
