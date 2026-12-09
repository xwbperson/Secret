using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Secret.Core;
using Secret.Windows;

namespace Secret.App;

public partial class MainWindow
{
    private const int TextPageLength = 24 * 1024;
    private CancellationTokenSource? previewCancel;
    private byte[]? textBytes;
    private bool canRenderMarkdown;
    private string? pagedText;
    private int textPreviewRevision;
    private int pdfPages;
    private int currentPage;
    private readonly HashSet<Task> previewWorkers = [];

    private void TrackPreview(Task task)
    {
        previewWorkers.Add(task);
        _ = ReleasePreviewTask(task);
    }

    private async Task ReleasePreviewTask(Task task)
    {
        try { await task; }
        catch (Exception) { /* The preview operation owns its user-visible result. */ }
        finally { previewWorkers.Remove(task); }
    }

    private void ClearSelection()
    {
        picked = null;
        StopPreview();
        ClearEditor();
        EntryHeading.Text = "";
        EntryMetadata.Text = "";
        ContentPanel.Visibility = MultiEntryPanel.Visibility = Visibility.Collapsed;
        bool folderEmpty = deskView.Entries.Count == 0;
        EmptyTitle.Text = folderEmpty ? "此目录还没有条目" : "选择一个条目";
        EmptyHint.Text = folderEmpty ? "可以把文件或文件夹拖到这里导入。" : "从左侧条目列表打开备忘录或附件。";
        EmptyActions.Visibility = folderEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Visible;
    }

    private void StopPreview()
    {
        var cancellation = previewCancel;
        previewCancel = null;
        cancellation?.Cancel();
        cancellation?.Dispose();
        pdfPages = currentPage = 0;
        pagedText = null;
        canRenderMarkdown = false;
        if (textBytes is not null) CryptographicOperations.ZeroMemory(textBytes);
        textBytes = null;
        Picture.Source = null;
        Picture.MaxWidth = Picture.MaxHeight = double.PositiveInfinity;
        ExportButton.Visibility = Visibility.Visible;
        TextPreview.Clear();
        MarkdownPreview.Document = new FlowDocument();
        PreviewMessage.Text = "";
        OfficeFileName.Text = OfficeFileSize.Text = OfficeFileTime.Text = "";
        ShowPreviewMessage();
    }

    private void ShowPreviewMessage()
    {
        PictureScroll.Visibility = Visibility.Collapsed;
        TextPreview.Visibility = Visibility.Collapsed;
        MarkdownPreview.Visibility = Visibility.Collapsed;
        PreviewNavigation.Visibility = EncodingChoice.Visibility = PdfFitChoice.Visibility = Visibility.Collapsed;
        OfficePreview.Visibility = PreviewExportButton.Visibility = PreviewProgress.Visibility = Visibility.Collapsed;
        PreviewStatusPanel.Visibility = Visibility.Visible;
    }

    private void BeginEntry(ItemRow row, bool focusTitle = false) => TrackPreview(LoadEntry(row, focusTitle));

    private async Task LoadEntry(ItemRow row, bool focusTitle)
    {
        if (session is not { } opened) return;
        StopPreview();
        ClearEditor();
        picked = row.Entry;
        ContentPanel.Visibility = Visibility.Visible;
        EmptyPanel.Visibility = MultiEntryPanel.Visibility = Visibility.Collapsed;
        EntryHeading.Text = row.Entry.IsNote ? "备忘录" : row.Title;
        EntryMetadata.Text = row.Entry.IsNote ? "" :
            $"{row.Entry.OriginalName}  ·  {WorkspaceView.Bytes(row.Entry.Bytes)}";
        EntryMetadata.Visibility = row.Entry.IsNote ? Visibility.Collapsed : Visibility.Visible;
        var cancellation = new CancellationTokenSource();
        previewCancel = cancellation;
        var token = cancellation.Token;
        PreviewPanel.Visibility = Visibility.Visible;
        PreviewMessage.Text = "正在读取…";
        PreviewProgress.Visibility = Visibility.Visible;
        byte[]? buffer = null;
        try
        {
            if (row.Entry.IsNote)
            {
                var note = await opened.ReadNoteAsync(row.Entry.Id, token);
                if (previewCancel == cancellation) OpenEditor(row.Entry.Id, note, focusTitle);
                return;
            }
            if (!Attachments.TryGetKind(row.Entry.Extension, out var kind))
                throw new InvalidDataException("这个文件的格式无法识别。");
            if (kind == AttachmentKind.Office)
            {
                OfficeFileName.Text = row.Entry.OriginalName;
                OfficeFileSize.Text = WorkspaceView.Bytes(row.Entry.Bytes);
                OfficeFileTime.Text = row.Entry.Imported.LocalDateTime.ToString("g");
                PreviewStatusPanel.Visibility = Visibility.Collapsed;
                OfficePreview.Visibility = Visibility.Visible;
                EntryMetadata.Visibility = ExportButton.Visibility = Visibility.Collapsed;
                return;
            }
            int budget = kind is AttachmentKind.Text or AttachmentKind.Markdown ? 4 * 1024 * 1024 : NativePreviewWorker.InputLimit;
            buffer = await opened.ReadPreviewAsync(row.Entry.Id, budget, token);
            if (previewCancel != cancellation) return;
            if (kind is AttachmentKind.Image or AttachmentKind.Pdf)
            {
                var (pages, picture) = await RenderPicture(buffer, row.Entry.Extension!, 0, token);
                if (previewCancel != cancellation) return;
                if (kind == AttachmentKind.Pdf)
                {
                    pdfPages = pages;
                    PdfFitChoice.SelectedIndex = 0;
                    ShowPageControls(0, pdfPages);
                }
                ShowPicture(picture);
            }
            else
            {
                canRenderMarkdown = kind == AttachmentKind.Markdown;
                EncodingChoice.SelectedIndex = 0;
                textBytes = buffer;
                buffer = null;
                EncodingChoice.Visibility = Visibility.Visible;
                await ShowText(cancellation);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (previewCancel == cancellation)
                ShowPreviewFailure(ex.Message, canExport: !row.Entry.IsNote);
        }
        finally
        {
            if (buffer is not null) CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private void ShowPreviewFailure(string message, bool canExport)
    {
        ShowPreviewMessage();
        PreviewMessage.Text = message;
        if (!canExport) return;
        PreviewExportButton.Visibility = Visibility.Visible;
        ExportButton.Visibility = Visibility.Collapsed;
    }

    private static async Task<(int Pages, BitmapSource Picture)> RenderPicture(byte[] bytes, string extension,
        int page, CancellationToken token)
    {
        var (pages, raster) = await NativePreviewWorker.RenderAsync(bytes, extension, page, token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            var source = BitmapSource.Create(raster.Width, raster.Height, 96, 96,
                PixelFormats.Bgra32, null, raster.Bgra, raster.Stride);
            source.Freeze();
            return (pages, source);
        }
        finally { CryptographicOperations.ZeroMemory(raster.Bgra); }
    }

    private void ShowPicture(BitmapSource source)
    {
        Picture.Source = source;
        PictureScroll.Visibility = Visibility.Visible;
        PdfFitChoice.Visibility = pdfPages > 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewStatusPanel.Visibility = Visibility.Collapsed;
        FitPdfToViewport();
        PictureScroll.ScrollToTop();
    }

    private void PdfFitChanged(object sender, SelectionChangedEventArgs e) => FitPdfToViewport();

    private void PictureViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0) FitPdfToViewport();
    }

    private void FitPdfToViewport()
    {
        if (pdfPages < 1 || PictureScroll.ViewportWidth <= 0 || PictureScroll.ViewportHeight <= 0) return;
        Thickness margin = Picture.Margin;
        Picture.MaxWidth = Math.Max(1, PictureScroll.ViewportWidth - margin.Left - margin.Right);
        Picture.MaxHeight = PdfFitChoice.SelectedIndex == 1
            ? double.PositiveInfinity
            : Math.Max(1, PictureScroll.ViewportHeight - margin.Top - margin.Bottom);
    }

    private void PreviewChangePage(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true, Tag: string direction } || !int.TryParse(direction, out int delta)) return;
        int page = currentPage + delta;
        if (pagedText is { } text) ShowTextPage(text, page);
        else if ((uint)page < (uint)pdfPages && session is { } opened && picked is { } entry && previewCancel is { } cancellation)
            TrackPreview(ShowPdfPage(opened, entry, page, cancellation));
    }

    private async Task ShowPdfPage(VaultSession opened, Entry entry, int page, CancellationTokenSource cancellation)
    {
        PreviousPage.IsEnabled = NextPage.IsEnabled = false;
        CancellationToken token = cancellation.Token;
        byte[]? bytes = null;
        try
        {
            bytes = await opened.ReadPreviewAsync(entry.Id, NativePreviewWorker.InputLimit, token);
            if (previewCancel != cancellation) return;
            var (pages, picture) = await RenderPicture(bytes, entry.Extension!, page, token);
            if (previewCancel != cancellation) return;
            pdfPages = pages;
            ShowPicture(picture);
            ShowPageControls(page, pdfPages);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (previewCancel != cancellation) return;
            ShowPreviewFailure(ex.Message, canExport: true);
        }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    private void EncodingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (textBytes is not null && previewCancel is { } cancellation) TrackPreview(ShowText(cancellation));
    }

    private async Task ShowText(CancellationTokenSource cancellation)
    {
        if (textBytes is not { } bytes) return;
        int revision = ++textPreviewRevision;
        string value = DecodeText(bytes, useGb18030: EncodingChoice.SelectedIndex == 1);
        bool markdown = canRenderMarkdown;
        var document = markdown
            ? await Task.Run(() => NativeDocuments.ParsePreview(value), cancellation.Token)
            : null;
        if (previewCancel != cancellation || textPreviewRevision != revision) return;
        pagedText = document is null ? value : null;
        MarkdownPreview.Visibility = document is null ? Visibility.Collapsed : Visibility.Visible;
        TextPreview.Visibility = document is null ? Visibility.Visible : Visibility.Collapsed;
        if (document is not null)
        {
            TextPreview.Clear();
            MarkdownPreview.Document = NativeDocuments.Display(document);
            PreviewNavigation.Visibility = Visibility.Collapsed;
        }
        else
        {
            MarkdownPreview.Document = new FlowDocument();
            ShowTextPage(value, 0);
        }
        PreviewStatusPanel.Visibility = Visibility.Collapsed;
    }

    private static string DecodeText(byte[] bytes, bool useGb18030)
    {
        if (useGb18030) return Encoding.GetEncoding(54936).GetString(bytes);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return Encoding.UTF8.GetString(bytes.AsSpan(3));
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) return Encoding.Unicode.GetString(bytes.AsSpan(2));
        if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) return Encoding.BigEndianUnicode.GetString(bytes.AsSpan(2));
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(54936).GetString(bytes); }
    }

    private void ShowTextPage(string text, int page)
    {
        int pages = Math.Max(1, (text.Length + TextPageLength - 1) / TextPageLength);
        if ((uint)page >= (uint)pages) return;
        int start = Boundary(page * TextPageLength);
        int end = Boundary(Math.Min(text.Length, (page + 1) * TextPageLength));
        TextPreview.Text = text[start..end];
        TextPreview.ScrollToHome();
        if (pages > 1 || canRenderMarkdown) ShowPageControls(page, pages, canRenderMarkdown ? "原文  " : "");
        else PreviewNavigation.Visibility = Visibility.Collapsed;

        int Boundary(int offset)
        {
            if (offset == 0 || offset >= text.Length) return offset;
            bool insidePair = char.IsSurrogatePair(text[offset - 1], text[offset]) ||
                (text[offset - 1] == '\r' && text[offset] == '\n');
            return insidePair ? offset - 1 : offset;
        }
    }

    private void ShowPageControls(int page, int pages, string prefix = "")
    {
        currentPage = page;
        PreviewNavigation.Visibility = Visibility.Visible;
        PageLabel.Text = $"{prefix}{page + 1} / {pages}";
        PreviousPage.IsEnabled = page > 0;
        NextPage.IsEnabled = page + 1 < pages;
    }
}
