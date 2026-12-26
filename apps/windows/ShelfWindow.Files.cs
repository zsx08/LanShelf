using Microsoft.Win32;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace LanShelf.Windows;

public partial class ShelfWindow
{
    private readonly SemaphoreSlim thumbnailSlots = new(2);

    private void AddClipboardClick(object sender, RoutedEventArgs e) => AddClipboard();

    private async void AddClipboard()
    {
        if (session is null || busy)
            return;
        RevealShelf();
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                await Import(Clipboard.GetFileDropList().Cast<string>().ToArray());
            }
            else if (Clipboard.ContainsText() && Clipboard.GetText() is { Length: > 0 } text)
            {
                await session.Shared.ImportTextAsync(text, lifetime.Token);
                Status.Text = "已添加剪贴板内容。";
            }
            else
            {
                Status.Text = "剪贴板中没有文件、文本或链接。";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException)
        {
            Status.Text = $"无法添加剪贴板内容。{error.Message}";
        }
    }

    private async void CopySelection(object sender, RoutedEventArgs e)
    {
        if (session is null || busy)
            return;
        var selected = Files.SelectedItems.Cast<ShelfFile>().ToArray();
        if (selected.Length == 0)
            return;
        busy = true;
        try
        {
            if (selected is [{ Text: { }, Id: { } id }])
            {
                Clipboard.SetText(session.Shared.ReadText(id));
            }
            else
            {
                var paths = await ExportFiles(selected);
                Clipboard.SetDataObject(new DataObject(DataFormats.FileDrop, paths, autoConvert: false), copy: true);
            }
            Status.Text = "已复制所选条目。";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException)
        {
            Status.Text = $"无法复制。{error.Message}";
        }
        finally
        {
            busy = false;
            ScheduleHide();
        }
    }

    private async void ShowExport(object sender,RoutedEventArgs e)
    {
        if (busy || Files.SelectedItem is not ShelfFile { Available:true, Text:null } file)
        {
            Status.Text = "请选择有本机副本的文件。";
            return;
        }
        busy = true;
        try
        {
            var path = (await ExportFiles([file])).Single();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"),
                Arguments=$"/select,\"{path}\"", UseShellExecute=false
            })?.Dispose();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { Status.Text=error.Message; }
        finally { busy=false; ScheduleHide(); }
    }

    private async void SaveSelection(object sender, RoutedEventArgs e)
    {
        if (busy || Files.SelectedItem is not ShelfFile { Available: true } item)
            return;
        if (Files.SelectedItems.Count != 1)
        {
            Status.Text = "请选择一个条目另存。";
            return;
        }
        busy = true;
        try
        {
            var picker = new SaveFileDialog { FileName = item.Text is null ? item.Name : $"{item.Name}.txt" };
            if (picker.ShowDialog(this) != true)
                return;
            if (item.Text is not null && item.Id is { } id && session is not null)
            {
                await File.WriteAllTextAsync(picker.FileName, session.Shared.ReadText(id), ShelfRecord.Utf8, lifetime.Token);
            }
            else
            {
                var exported = (await ExportFiles([item])).Single();
                await Task.Run(() => File.Copy(exported, picker.FileName, overwrite: true), lifetime.Token);
            }
            Status.Text = "已另存所选条目。";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"无法另存。{error.Message}";
        }
        finally
        {
            busy = false;
            ScheduleHide();
        }
    }

    private async void PreviewItem(object sender, RoutedEventArgs e)
    {
        if (session is null || busy || Files.SelectedItem is not ShelfFile { Available: true } item)
            return;
        busy = true;
        try
        {
            FrameworkElement preview;
            if (item.Text is not null && item.Id is { } id)
            {
                preview = new TextBox
                {
                    Text = session.Shared.ReadText(id), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12)
                };
            }
            else if (IsImage(item))
            {
                var exported = (await ExportFiles([item])).Single();
                var source = await Task.Run(() => DecodeBitmap(exported, 1024), lifetime.Token);
                preview = new Image { Source = source, Stretch = System.Windows.Media.Stretch.Uniform };
            }
            else
            {
                preview = new TextBlock { Text = $"{item.Name}\n\n{item.Details}", Margin = new Thickness(16),
                    TextWrapping = TextWrapping.Wrap };
            }
            new Window
            {
                Title = item.Name, Width = 620, Height = 440, Owner = this, Topmost = true,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = preview
            }.ShowDialog();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or
            InvalidOperationException or ArgumentException)
        {
            Status.Text = $"无法预览。{error.Message}";
        }
        finally
        {
            busy = false;
            ScheduleHide();
        }
    }

    private Task<string[]> ExportFiles(ShelfFile[] selected)
    {
        if (selected.Any(item => !item.Available || item.Text is not null))
            throw new IOException("请单独复制文本，文件需要先有可用副本。");
        return shelf.ExportAsync(selected, lifetime.Token);
    }

    private async Task ApplyAfterDrop(ShelfFile[] selected)
    {
        var behavior = Layout.AfterDrop;
        if (behavior == DropAction.Keep || session is null)
            return;
        try
        {
            await UpdateFiles(selected, behavior);
            Status.Text = behavior == DropAction.HideHere ? "目标已接收拖放，所选条目已从本机界面移除。" :
                "目标已接收拖放，已提交共享删除。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Status.Text = $"目标已接收拖放。移除条目时遇到问题。{error.Message}";
        }
    }

    private async void HideSelection(object sender, RoutedEventArgs e)
    {
        try { await UpdateFiles(Files.SelectedItems.Cast<ShelfFile>().ToArray(), DropAction.HideHere); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Status.Text = error.Message; }
    }

    private async Task UpdateFiles(ShelfFile[] selected, DropAction action)
    {
        if (session is null || selected.Length == 0)
            return;
        var store = session.Shared;
        await Task.Run(() =>
        {
            foreach (var file in selected.Where(file => file.Id is not null))
            {
                if (action == DropAction.HideHere)
                    store.HideLocal(file.Id!);
                else if (action == DropAction.DeleteShared)
                    store.Delete(file.Id!);
            }
        });
        if (action == DropAction.HideHere)
        {
            var local = selected.Where(file => file.Id is null).Select(file => file.Path);
            var paths = Layout.HiddenLegacy.Concat(local)
                .Where(path => path.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(4096).ToArray();
            if (!Layout.HiddenLegacy.SequenceEqual(paths))
                SaveLayout(Layout with { HiddenLegacy = paths });
            await RefreshShared();
        }
    }

    private void ClearCopy(object sender, RoutedEventArgs e) => ChangeCopy(false);
    private void RequestCopy(object sender, RoutedEventArgs e) => ChangeCopy(true);
    private async void ChangeCopy(bool restore)
    {
        if (session is null) return;
        var files = Files.SelectedItems.Cast<ShelfFile>().Where(x => x.Id is not null && !x.Pinned).ToArray();
        if (files.Length == 0) { Status.Text = "请选择未固定的共享条目。"; return; }
        if (!restore && MessageBox.Show(this,"仅清除本机副本？如果没有其他在线副本，可能无法恢复。",
                "LanShelf",MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        try
        {
            await Task.Run(() => { foreach (var file in files) session.Shared.LocalCopy(file.Id!,restore); });
            Status.Text = restore ? "自动同步时将尝试重新获取。" : "已清除本机副本。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Status.Text = error.Message; }
    }

    private async void RestoreHidden(object sender, RoutedEventArgs e)
    {
        if (session is null)
            return;
        try
        {
            SaveLayout(Layout with { HiddenLegacy = [] });
            await Task.Run(session.Shared.RestoreHidden);
            await RefreshShared();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Status.Text = error.Message; }
    }

    private async void ToggleItemPins(object sender, RoutedEventArgs e)
    {
        if (session is null)
            return;
        var store = session.Shared;
        var selected = Files.SelectedItems.Cast<ShelfFile>().Where(file => file.Id is not null).ToArray();
        try
        {
            await Task.Run(() =>
            {
                foreach (var file in selected)
                    store.TogglePin(file.Id!);
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Status.Text = error.Message; }
    }

    private async void CleanCache()
    {
        if (session is null)
            return;
        try
        {
            var store = session.Shared;
            await Task.Run(() =>
            {
                store.Maintain();
                shelf.CleanExports();
            });
            await RefreshShared();
            Status.Text = "已清理到期缓存。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Status.Text = error.Message; }
    }

    private void ThumbnailLoaded(object sender, RoutedEventArgs e) => LoadThumbnail((Image)sender);
    private void ThumbnailChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Image { IsLoaded: true } image)
            LoadThumbnail(image);
    }

    private void ThumbnailUnloaded(object sender, RoutedEventArgs e)
    {
        var image = (Image)sender;
        image.Tag = null;
        image.Source = null;
    }

    private async void LoadThumbnail(Image target)
    {
        var old = target.Tag;
        var item = target.DataContext as ShelfFile;
        if (ReferenceEquals(old, item))
            return;
        target.Tag = item;
        target.Source = null;
        if (item is not { Available: true, Size: <= 24_000_000 } || !IsImage(item))
            return;
        try
        {
            await thumbnailSlots.WaitAsync(lifetime.Token);
            try
            {
                if (!ReferenceEquals(target.Tag, item))
                    return;
                var source = await Task.Run(() => DecodeBitmap(item.Path, 90), lifetime.Token);
                if (ReferenceEquals(target.Tag, item))
                    target.Source = source;
            }
            finally { thumbnailSlots.Release(); }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ArgumentException or
            UnauthorizedAccessException or NotSupportedException or InvalidOperationException) { }
    }

    private static bool IsImage(ShelfFile file) => file.Kind == "image" ||
        System.IO.Path.GetExtension(file.Name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp";

    private static BitmapSource DecodeBitmap(string path, int width)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var decoder = BitmapDecoder.Create(stream,BitmapCreateOptions.DelayCreation,BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        var portrait = frame.PixelHeight > frame.PixelWidth;
        stream.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = stream;
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (portrait) image.DecodePixelHeight = width;
        else image.DecodePixelWidth = width;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
