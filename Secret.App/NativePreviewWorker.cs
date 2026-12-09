using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Secret.Core;
using Secret.Windows;

namespace Secret.App;

internal static class NativePreviewWorker
{
    internal const string Argument = "--secret-preview";
    internal const int InputLimit = 48 * 1024 * 1024;
    private const int PixelLimit = 96 * 1024 * 1024;

    internal static async Task<(int Pages, Raster Image)> RenderAsync(byte[] input, string extension, int page,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (input.Length == 0) throw new InvalidDataException("文件为空，无法预览。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        string assembly = typeof(App).Assembly.Location;
        string? host = Environment.ProcessPath;
        bool runsUnderDotNet = string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase);
        var launch = new ProcessStartInfo(runsUnderDotNet ? host! : Path.ChangeExtension(assembly, ".exe"))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        if (runsUnderDotNet) launch.ArgumentList.Add(assembly);
        launch.ArgumentList.Add(Argument);
        launch.ArgumentList.Add(extension);
        launch.ArgumentList.Add(page.ToString(CultureInfo.InvariantCulture));
        launch.ArgumentList.Add(input.Length.ToString(CultureInfo.InvariantCulture));

        using var process = Process.Start(launch) ?? throw new IOException("无法启动附件预览进程。");
        using var stop = deadline.Token.Register(Terminate);
        byte[]? pixels = null;
        try
        {
            CancellationToken ct = deadline.Token;
            using (Stream writer = process.StandardInput.BaseStream)
                await writer.WriteAsync(input, ct).ConfigureAwait(false);

            Stream output = process.StandardOutput.BaseStream;
            byte[] header = new byte[12];
            await output.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            int pages = BinaryPrimitives.ReadInt32LittleEndian(header);
            int width = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            int height = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
            if (pages == 0 && width is > 0 and <= 1024)
            {
                byte[] message = new byte[width];
                await output.ReadExactlyAsync(message, ct).ConfigureAwait(false);
                throw new InvalidDataException(Encoding.UTF8.GetString(message));
            }
            if ((uint)page >= (uint)pages || pages < 1) throw new InvalidDataException("预览返回的页码无效。");
            int length = PixelBytes(width, height);
            pixels = new byte[length];
            await output.ReadExactlyAsync(pixels, ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException("附件预览进程意外退出。");
            var image = new Raster(width, height, width * 4, pixels);
            pixels = null;
            return (pages, image);
        }
        catch (Exception ex) when (deadline.IsCancellationRequested && (ex is IOException or OperationCanceledException))
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("预览用时过长，已停止读取。", ex);
        }
        catch (EndOfStreamException ex) { throw new IOException("附件预览进程意外退出。", ex); }
        finally
        {
            if (pixels is not null) CryptographicOperations.ZeroMemory(pixels);
            Terminate();
        }

        void Terminate()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    internal static int Run(string[] args)
    {
        if (args is not [Argument, var extension, var pageText, var lengthText] ||
            !int.TryParse(pageText, NumberStyles.None, CultureInfo.InvariantCulture, out int page) ||
            !int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out int length) ||
            length is <= 0 or > InputLimit || !Attachments.TryGetKind(extension, out var kind) ||
            kind is not (AttachmentKind.Image or AttachmentKind.Pdf) || (kind == AttachmentKind.Image && page != 0)) return 2;

        using var reader = Console.OpenStandardInput();
        using var writer = new BinaryWriter(Console.OpenStandardOutput());
        var input = new byte[length];
        Raster? image = null;
        try
        {
            int pages = 1;
            try
            {
                reader.ReadExactly(input);
                if (kind == AttachmentKind.Pdf)
                {
                    using var pdf = new PdfPreview(input);
                    pages = pdf.Pages;
                    image = pdf.Render(page);
                }
                else image = DecodeImage(input, extension);
            }
            catch (Exception ex)
            {
                byte[] message = Encoding.UTF8.GetBytes(ex is InvalidDataException
                    ? ex.Message : "无法预览此文件。");
                writer.Write(0);
                writer.Write(Math.Min(message.Length, 1024));
                writer.Write(0);
                writer.Write(message, 0, Math.Min(message.Length, 1024));
                return 1;
            }

            writer.Write(pages);
            writer.Write(image.Width);
            writer.Write(image.Height);
            writer.Write(image.Bgra);
            return 0;
        }
        finally
        {
            if (image is not null) CryptographicOperations.ZeroMemory(image.Bgra);
            CryptographicOperations.ZeroMemory(input);
        }
    }

    private static Raster DecodeImage(byte[] bytes, string extension)
    {
        if (string.Equals(extension, ".webp", StringComparison.OrdinalIgnoreCase)) return WebpPreview.Decode(bytes);
        using var stream = new MemoryStream(bytes, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        if (decoder.Frames.Count == 0) throw new InvalidDataException("图片中没有可显示的画面。");
        BitmapFrame frame = decoder.Frames[0];
        int width = frame.PixelWidth, height = frame.PixelHeight;
        var pixels = new byte[PixelBytes(width, height)];
        int stride = width * 4;
        try
        {
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            converted.CopyPixels(pixels, stride, 0);
            return new Raster(width, height, stride, pixels);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(pixels);
            throw;
        }
    }

    private static int PixelBytes(int width, int height)
    {
        long stride = (long)width * 4;
        if (stride < 4 || height < 1 || height > PixelLimit / stride)
            throw new InvalidDataException("图像尺寸无效或超过预览上限，可以导出原件。");
        return (int)(stride * height);
    }
}
