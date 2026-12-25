using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace HensieyeQuant.Views;

/// <summary>
/// 头像裁剪对话框：选图之后在这里缩放 / 拖动，确认后导出正方形 JPEG（dataURL）。
/// </summary>
public sealed partial class AvatarCropDialog : ContentDialog
{
    /// <summary>裁剪结果（data:image/jpeg;base64,...）；取消或失败为 null。</summary>
    public string? ResultDataUrl { get; private set; }

    private SoftwareBitmap? _source;
    private double _baseFit = 1;   // 把原图塞进舞台时的等比缩放
    private uint _srcW;
    private uint _srcH;

    private const double StageSize = 320;
    private const double CropSize = 280;   // 与 XAML 圆圈一致：导出时取中心 280×280
    private const int OutPixels = 512;     // 落盘边长

    public AvatarCropDialog()
    {
        InitializeComponent();
    }

    /// <summary>从本地图片文件装入预览。</summary>
    public async Task LoadFromFileAsync(StorageFile file)
    {
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        _srcW = decoder.PixelWidth;
        _srcH = decoder.PixelHeight;

        _source?.Dispose();
        _source = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

        var bmp = new WriteableBitmap((int)_srcW, (int)_srcH);
        _source.CopyToBuffer(bmp.PixelBuffer);
        Preview.Source = bmp;

        // 初始：整图完整落入舞台
        _baseFit = Math.Min(StageSize / _srcW, StageSize / _srcH);
        ImgScale.ScaleX = _baseFit;
        ImgScale.ScaleY = _baseFit;
        ImgScale.CenterX = _srcW / 2.0;
        ImgScale.CenterY = _srcH / 2.0;
        ImgShift.X = 0;
        ImgShift.Y = 0;
        ZoomSlider.Value = 1;
        Preview.Width = _srcW;
        Preview.Height = _srcH;
    }

    private void ZoomSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_source is null) return;
        var z = ZoomSlider.Value;
        ImgScale.ScaleX = _baseFit * z;
        ImgScale.ScaleY = _baseFit * z;
        ClampShift();
    }

    private void Stage_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        ImgShift.X += e.Delta.Translation.X;
        ImgShift.Y += e.Delta.Translation.Y;
        ClampShift();
    }

    private void Stage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(Stage).Properties.MouseWheelDelta;
        var next = ZoomSlider.Value + (delta > 0 ? 0.1 : -0.1);
        ZoomSlider.Value = Math.Clamp(next, ZoomSlider.Minimum, ZoomSlider.Maximum);
        e.Handled = true;
    }

    /// <summary>不让裁剪圆露白边：平移被限制在"图还能盖住圆"的范围内。</summary>
    private void ClampShift()
    {
        if (_srcW == 0 || _srcH == 0) return;

        var scale = ImgScale.ScaleX;
        var dispW = _srcW * scale;
        var dispH = _srcH * scale;

        var maxX = Math.Max(0, (dispW - CropSize) / 2.0);
        var maxY = Math.Max(0, (dispH - CropSize) / 2.0);

        ImgShift.X = Math.Clamp(ImgShift.X, -maxX, maxX);
        ImgShift.Y = Math.Clamp(ImgShift.Y, -maxY, maxY);
    }

    private async void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            ResultDataUrl = await EncodeCropAsync();
            if (string.IsNullOrEmpty(ResultDataUrl))
            {
                args.Cancel = true;
            }
        }
        catch
        {
            args.Cancel = true;
            ResultDataUrl = null;
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>
    /// 按当前缩放 / 平移，把舞台中心 CropSize 正方形映射回原图像素并编码 JPEG。
    /// </summary>
    private async Task<string?> EncodeCropAsync()
    {
        if (_source is null || _srcW == 0 || _srcH == 0) return null;

        var scale = ImgScale.ScaleX;
        if (scale <= 0) return null;

        // 舞台中心 → 原图坐标：
        // 显示时图片中心在舞台中心，再叠加 ImgShift。
        // 裁剪框是舞台中心 CropSize×CropSize。
        var halfCrop = CropSize / 2.0;
        var srcHalfW = _srcW / 2.0;
        var srcHalfH = _srcH / 2.0;

        // 裁剪框左上角（舞台坐标，原点在舞台中心）
        var frameLeft = -halfCrop;
        var frameTop = -halfCrop;

        // 转到"相对图片中心"的显示坐标，再除掉 scale 得到原图像素
        var imgLeft = (frameLeft - ImgShift.X) / scale + srcHalfW;
        var imgTop = (frameTop - ImgShift.Y) / scale + srcHalfH;
        var imgSize = CropSize / scale;

        var x = (int)Math.Floor(imgLeft);
        var y = (int)Math.Floor(imgTop);
        var w = (int)Math.Ceiling(imgSize);
        var h = w;

        x = Math.Clamp(x, 0, (int)_srcW - 1);
        y = Math.Clamp(y, 0, (int)_srcH - 1);
        w = Math.Clamp(w, 1, (int)_srcW - x);
        h = Math.Clamp(h, 1, (int)_srcH - y);
        var side = Math.Min(w, h);
        w = side;
        h = side;

        using var outStream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outStream);
        encoder.SetSoftwareBitmap(_source);
        encoder.BitmapTransform.Bounds = new BitmapBounds
        {
            X = (uint)x,
            Y = (uint)y,
            Width = (uint)w,
            Height = (uint)h,
        };
        encoder.BitmapTransform.ScaledWidth = OutPixels;
        encoder.BitmapTransform.ScaledHeight = OutPixels;
        encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        encoder.IsThumbnailGenerated = false;

        try
        {
            await encoder.FlushAsync();
        }
        catch (Exception)
        {
            // 个别机型对 Bounds+Scaled 组合挑剔：退回只裁不缩放
            outStream.Size = 0;
            outStream.Seek(0);
            encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outStream);
            encoder.SetSoftwareBitmap(_source);
            encoder.BitmapTransform.Bounds = new BitmapBounds
            {
                X = (uint)x,
                Y = (uint)y,
                Width = (uint)w,
                Height = (uint)h,
            };
            await encoder.FlushAsync();
        }

        outStream.Seek(0);
        var bytes = new byte[outStream.Size];
        await outStream.ReadAsync(bytes.AsBuffer(), (uint)outStream.Size, InputStreamOptions.None);
        return "data:image/jpeg;base64," + Convert.ToBase64String(bytes);
    }
}
