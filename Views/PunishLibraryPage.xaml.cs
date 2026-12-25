using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using HensieyeQuant.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace HensieyeQuant.Views;

/// <summary>
/// 惩罚库（老师端）。
///
/// ★ 新建惩罚 = PPT 式大白板（16:9，逻辑 960×540）：
///     参考图可拖入 / 点选，图片与文字自由拖动，滚轮缩放图片；
///     保存按比例存，学生端开箱 / 转盘结果按同一比例还原成幻灯片。
/// ★ 开箱带上的标语 = 这里的「卡背标语」。
/// </summary>
public sealed partial class PunishLibraryPage : Page
{
    private const long MaxImageBytes = 2 * 1024 * 1024;   // 参考图上限 2MB
    private const double BoardW = 960;                    // 与 XAML 白板逻辑尺寸一致（16:9）
    private const double BoardH = 540;

    public ObservableCollection<PunishItem> Items => PunishStore.Current.Items;

    public string L(string key) => Loc.T(key);

    private PunishItem? _editing;
    private string _image = "";

    // 拖动状态（图片与文字共用一套）
    private bool _dragging;
    private uint _pointerId;
    private Point _dragStart;
    private double _dragLeft;
    private double _dragTop;
    private FrameworkElement? _dragTarget;

    public PunishLibraryPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    // ============================================================
    //  列表
    // ============================================================

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        // ★ 2026-12-05 按用户要求：首次进入（以及手动刷新）拉服务器时，
        //   亮起原生加载圈，拿到结果（或失败退到缓存）后再收起。
        SetBusy(true);
        try
        {
            var online = await PunishStore.Current.RefreshAsync();
            UpdateEmptyState();
            StatusText.Text = online
                ? Loc.T("punishLib.count", PunishStore.Current.Count)
                : Loc.T("punishLib.offline");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void UpdateEmptyState()
    {
        EmptyText.Visibility = PunishStore.Current.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// 显示 / 收起列表区的原生加载圈。
    /// ★ IsActive 与 Visibility 一起切：藏起来时连旋转动画也停掉。
    /// ★ 加载期间把"暂无惩罚"那句藏掉，免得遮罩下透出一句"空库"让人误会。
    /// </summary>
    private void SetBusy(bool busy)
    {
        BusyRing.IsActive = busy;
        BusyLayer.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        if (busy) EmptyText.Visibility = Visibility.Collapsed;
        else UpdateEmptyState();
    }

    // ============================================================
    //  新建 / 编辑
    // ============================================================

    /// <summary>新建：先亮原生加载圈（"准备白板"），再打开编辑器。</summary>
    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        try
        {
            // 白板本身是瞬间好；这一小段只是把"正在准备"说清楚，别一闪而过
            await Task.Delay(650);
        }
        finally
        {
            SetBusy(false);
        }

        await ShowEditorAsync(null);
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;

        PunishItem? found = null;
        foreach (var item in PunishStore.Current.Items)
        {
            if (item.Id == id)
            {
                found = item;
                break;
            }
        }

        await ShowEditorAsync(found);
    }

    private async void Card_Click(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PunishItem item) await ShowEditorAsync(item);
    }

    private Task ShowEditorAsync(PunishItem? item)
    {
        _editing = item;
        _image = item?.Image ?? "";

        EditTitleBox.Text = item?.Title ?? "";
        EditTextBox.Text = item?.Text ?? "";
        EditSloganBox.Text = item?.Slogan ?? "";
        EditHint.Text = "";

        // 倒计时徽标先摆到这条惩罚记下的位置，再按计时值决定显不显示
        Canvas.SetLeft(BoardTimer, (item?.TimerX ?? 0.68) * BoardW);
        Canvas.SetTop(BoardTimer, (item?.TimerY ?? 0.04) * BoardH);

        TimerBox.Value = item?.TimerSeconds ?? 0;
        UpdateBoardTimer(TimerBox.Value);

        BoardText.Text = item?.Text ?? "";

        BoardImage.Width = Math.Max(60, (item?.ImageW ?? 0.52) * BoardW);
        Canvas.SetLeft(BoardImage, (item?.ImageX ?? 0.24) * BoardW);
        Canvas.SetTop(BoardImage, (item?.ImageY ?? 0.10) * BoardH);

        Canvas.SetLeft(BoardText, (item?.TextX ?? 0.08) * BoardW);
        Canvas.SetTop(BoardText, (item?.TextY ?? 0.70) * BoardH);

        ShowBoardImage();
        EditorOverlay.Visibility = Visibility.Visible;
        return Task.CompletedTask;
    }

    private void EditorCancel_Click(object sender, RoutedEventArgs e)
        => EditorOverlay.Visibility = Visibility.Collapsed;

    private async void EditorSave_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var title = (EditTitleBox.Text ?? "").Trim();
            var text = (EditTextBox.Text ?? "").Trim();
            var slogan = (EditSloganBox.Text ?? "").Trim();
            var timer = double.IsNaN(TimerBox.Value)
                ? 0
                : (int)Math.Clamp(TimerBox.Value, 0, 3600);

            if (title.Length == 0 && text.Length == 0 && _image.Length == 0)
            {
                EditHint.Text = Loc.T("punishLib.needContent");
                return;
            }

            var item = new PunishItem
            {
                Id = _editing?.Id ?? "",
                Title = title,
                Text = text,
                Image = _image,
                Slogan = slogan,
                TimerSeconds = timer,
                TimerX = ToRatio(LeftOf(BoardTimer), BoardW),
                TimerY = ToRatio(TopOf(BoardTimer), BoardH),
                ImageX = ToRatio(LeftOf(BoardImage), BoardW),
                ImageY = ToRatio(TopOf(BoardImage), BoardH),
                ImageW = ToRatio(BoardImage.Width, BoardW),
                TextX = ToRatio(LeftOf(BoardText), BoardW),
                TextY = ToRatio(TopOf(BoardText), BoardH),
                CreatedAt = _editing?.CreatedAt ?? 0,
            };

            var error = await PunishStore.Current.SaveAsync(item);
            if (error is not null)
            {
                EditHint.Text = error;
                return;
            }

            EditorOverlay.Visibility = Visibility.Collapsed;
            UpdateEmptyState();
            StatusText.Text = Loc.T("punishLib.count", PunishStore.Current.Count);
        }
        catch (Exception ex)
        {
            EditHint.Text = ex.Message;
        }
    }

    private static double ToRatio(double value, double total)
        => total <= 0 ? 0 : Math.Clamp(value / total, 0, 1);

    // ============================================================
    //  倒计时徽标（白板上的预览：位置=学生端看到的位置）
    // ============================================================

    private void TimerBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        => UpdateBoardTimer(sender.Value);

    private void UpdateBoardTimer(double value)
    {
        var seconds = double.IsNaN(value) ? 0 : (int)Math.Clamp(value, 0, 3600);

        if (seconds <= 0)
        {
            BoardTimer.Visibility = Visibility.Collapsed;
            return;
        }

        BoardTimerText.Text = PunishItem.FormatSeconds(seconds);
        BoardTimer.Visibility = Visibility.Visible;

        if (double.IsNaN(Canvas.GetLeft(BoardTimer)))
        {
            Canvas.SetLeft(BoardTimer, 0.68 * BoardW);
            Canvas.SetTop(BoardTimer, 0.04 * BoardH);
        }
    }

    private void BoardTimer_PointerPressed(object sender, PointerRoutedEventArgs e)
        => BeginDrag(BoardTimer, e);

    private void BoardTimer_PointerMoved(object sender, PointerRoutedEventArgs e)
        => ContinueDrag(e);

    private void BoardTimer_PointerReleased(object sender, PointerRoutedEventArgs e)
        => EndDrag(e);

    private void EditText_Changed(object sender, TextChangedEventArgs e)
    {
        BoardText.Text = EditTextBox.Text ?? "";
    }

    // ============================================================
    //  白板：拖图片 / 拖文字 / 滚轮缩放
    // ============================================================

    private void BoardImage_PointerPressed(object sender, PointerRoutedEventArgs e)
        => BeginDrag(BoardImage, e);

    private void BoardImage_PointerMoved(object sender, PointerRoutedEventArgs e)
        => ContinueDrag(e);

    private void BoardImage_PointerReleased(object sender, PointerRoutedEventArgs e)
        => EndDrag(e);

    private void BoardText_PointerPressed(object sender, PointerRoutedEventArgs e)
        => BeginDrag(BoardText, e);

    private void BoardText_PointerMoved(object sender, PointerRoutedEventArgs e)
        => ContinueDrag(e);

    private void BoardText_PointerReleased(object sender, PointerRoutedEventArgs e)
        => EndDrag(e);

    private void BeginDrag(FrameworkElement target, PointerRoutedEventArgs e)
    {
        try
        {
            _dragging = true;
            _pointerId = e.Pointer.PointerId;
            _dragTarget = target;
            _dragStart = e.GetCurrentPoint(BoardCanvas).Position;
            _dragLeft = LeftOf(target);
            _dragTop = TopOf(target);

            target.CapturePointer(e.Pointer);
            e.Handled = true;
        }
        catch
        {
            _dragging = false;
        }
    }

    private void ContinueDrag(PointerRoutedEventArgs e)
    {
        if (!_dragging || _dragTarget is null || e.Pointer.PointerId != _pointerId) return;

        try
        {
            var now = e.GetCurrentPoint(BoardCanvas).Position;
            var width = _dragTarget.ActualWidth > 0 ? _dragTarget.ActualWidth : _dragTarget.Width;
            var height = _dragTarget.ActualHeight > 0 ? _dragTarget.ActualHeight : _dragTarget.Height;
            if (double.IsNaN(width)) width = 0;
            if (double.IsNaN(height)) height = 0;

            var left = Math.Clamp(_dragLeft + (now.X - _dragStart.X), 0, Math.Max(0, BoardW - width));
            var top = Math.Clamp(_dragTop + (now.Y - _dragStart.Y), 0, Math.Max(0, BoardH - height));

            Canvas.SetLeft(_dragTarget, left);
            Canvas.SetTop(_dragTarget, top);
            e.Handled = true;
        }
        catch
        {
            // 拖动中出任何异常都只是这一下不动，不影响保存
        }
    }

    private void EndDrag(PointerRoutedEventArgs e)
    {
        if (!_dragging) return;

        _dragging = false;
        try { _dragTarget?.ReleasePointerCapture(e.Pointer); } catch { }
        _dragTarget = null;
    }

    private void BoardImage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            var delta = e.GetCurrentPoint(BoardCanvas).Properties.MouseWheelDelta;
            var width = BoardImage.Width * (delta > 0 ? 1.08 : 0.92);
            BoardImage.Width = Math.Clamp(width, 60, BoardW);
            // 放大后别让图越过白板右/下边
            Canvas.SetLeft(BoardImage, Math.Clamp(LeftOf(BoardImage), 0, Math.Max(0, BoardW - BoardImage.Width)));
            Canvas.SetTop(BoardImage, Math.Clamp(TopOf(BoardImage), 0, BoardH * 0.6));
            e.Handled = true;
        }
        catch
        {
            // 缩放出问题不影响拖动与保存
        }
    }

    private static double LeftOf(FrameworkElement element)
    {
        var value = Canvas.GetLeft(element);
        return double.IsNaN(value) ? 0 : value;
    }

    private static double TopOf(FrameworkElement element)
    {
        var value = Canvas.GetTop(element);
        return double.IsNaN(value) ? 0 : value;
    }

    // ============================================================
    //  参考图片：拖进来 / 选进来
    // ============================================================

    private void Board_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = Loc.T("punishLib.dropCaption");
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void Board_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        // ★ DragEventArgs 里的 DataView 在 await 之后可能已经失效：
        //   先取一份 deferral，异步读完再 Complete（否则部分系统上拿到空列表）。
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var entry in items)
            {
                if (entry is StorageFile file && IsImageFile(file.Path))
                {
                    await LoadImageAsync(file.Path);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            EditHint.Text = ex.Message;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void PickImage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            if (App.Main is { } main)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(
                    picker, WinRT.Interop.WindowNative.GetWindowHandle(main));
            }

            picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".gif");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".webp");

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            await LoadImageAsync(file.Path);
        }
        catch (Exception ex)
        {
            EditHint.Text = ex.Message;
        }
    }

    private async Task LoadImageAsync(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        if (bytes.LongLength > MaxImageBytes)
        {
            EditHint.Text = Loc.T("punishLib.imageTooLarge");
            return;
        }

        _image = "data:" + MimeOf(path) + ";base64," + Convert.ToBase64String(bytes);
        ShowBoardImage();
        EditHint.Text = "";
    }

    private void ClearImage_Click(object sender, RoutedEventArgs e)
    {
        _image = "";
        ShowBoardImage();
    }

    private void ShowBoardImage()
    {
        if (string.IsNullOrWhiteSpace(_image))
        {
            BoardImage.Source = null;
            BoardImage.Visibility = Visibility.Collapsed;
            return;
        }

        // 借 PunishStore 的解码（dataURL → 缓存文件 → BitmapImage）；预览用一次性 id
        var preview = new PunishItem { Id = "preview-" + Guid.NewGuid().ToString("N"), Image = _image };
        BoardImage.Source = PunishStore.PictureFor(preview);
        BoardImage.Visibility = BoardImage.Source is null ? Visibility.Collapsed : Visibility.Visible;

        if (double.IsNaN(Canvas.GetLeft(BoardImage)))
        {
            Canvas.SetLeft(BoardImage, (BoardW - BoardImage.Width) / 2);
            Canvas.SetTop(BoardImage, 20);
        }
    }

    private static bool IsImageFile(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp";

    private static string MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };

    // ============================================================
    //  删除
    // ============================================================

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || id.Length == 0) return;

        var confirm = new ContentDialog
        {
            Title = Loc.T("punishLib.deleteTitle"),
            Content = Loc.T("punishLib.deleteConfirm"),
            PrimaryButtonText = Loc.T("punishLib.delete"),
            CloseButtonText = Loc.T("punishLib.cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        var error = await PunishStore.Current.DeleteAsync(id);
        if (error is not null)
        {
            StatusText.Text = error;
            return;
        }

        UpdateEmptyState();
        StatusText.Text = Loc.T("punishLib.count", PunishStore.Current.Count);
    }
}
