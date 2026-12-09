using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Secret.Windows;

public sealed record Raster(int Width, int Height, int Stride, byte[] Bgra);

public static unsafe class WebpPreview
{
    public static Raster Decode(byte[] input)
    {
        fixed (byte* source = input)
        {
            if (ReadSize(source, (nuint)input.Length, out int width, out int height) == 0 ||
                width <= 0 || height <= 0)
                throw new InvalidDataException("无法读取 WebP 图像。");
            long bytes = (long)width * height * 4;
            if (bytes > 96L * 1024 * 1024) throw new InvalidDataException("图像过大，可以导出原件。");
            int stride = checked(width * 4);
            var pixels = new byte[(int)bytes];
            fixed (byte* output = pixels)
            {
                if (ReadPixels(source, (nuint)input.Length, output, (nuint)pixels.Length, stride) == 0)
                {
                    CryptographicOperations.ZeroMemory(pixels);
                    throw new InvalidDataException("WebP 图像无法解码。");
                }
            }
            return new(width, height, stride, pixels);
        }
    }

    [DllImport("secretwebp.dll", EntryPoint = "secret_webp_size", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ReadSize(byte* input, nuint length, out int width, out int height);
    [DllImport("secretwebp.dll", EntryPoint = "secret_webp_pixels", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ReadPixels(byte* input, nuint length, byte* output, nuint capacity, int stride);
}

public sealed unsafe class PdfPreview : IDisposable
{
    private static readonly object NativeGate = new();
    private GCHandle pin;
    private byte[]? data;
    private IntPtr document;
    public int Pages { get; }

    static PdfPreview() => Initialize();

    public PdfPreview(byte[] pdf)
    {
        data = pdf;
        pin = GCHandle.Alloc(pdf, GCHandleType.Pinned);
        try
        {
            lock (NativeGate)
            {
                document = Load(pin.AddrOfPinnedObject(), pdf.Length, IntPtr.Zero);
                if (document == IntPtr.Zero)
                    throw new InvalidDataException(LastError() == 4
                        ? "原 PDF 需要自己的密码，可以导出原件后打开。"
                        : "PDF 文件无法读取，可以导出原件。");
                Pages = Count(document);
                if (Pages < 1) throw new InvalidDataException("PDF 中没有可预览的页面。");
            }
        }
        catch { Dispose(); throw; }
    }

    public Raster Render(int index)
    {
        lock (NativeGate)
        {
            ObjectDisposedException.ThrowIf(document == IntPtr.Zero, this);
            if ((uint)index >= (uint)Pages) throw new ArgumentOutOfRangeException(nameof(index));
            IntPtr page = LoadPage(document, index);
            if (page == IntPtr.Zero) throw new InvalidDataException("无法读取这一页 PDF。");
            try
            {
                double width = PageWidth(page), height = PageHeight(page);
                if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
                    throw new InvalidDataException("PDF 页面尺寸无效。");
                double scale = Math.Min(1440 / width, 1920 / height);
                int w = Math.Max(1, (int)Math.Round(width * scale));
                int h = Math.Max(1, (int)Math.Round(height * scale));
                int stride = checked(w * 4);
                var pixels = new byte[checked(stride * h)];
                fixed (byte* p = pixels)
                {
                    IntPtr bitmap = CreateBitmap(w, h, 4, p, stride);
                    if (bitmap == IntPtr.Zero) throw new InvalidDataException("无法创建 PDF 页图。");
                    try
                    {
                        Fill(bitmap, 0, 0, w, h, 0xffffffff);
                        RenderBitmap(bitmap, page, 0, 0, w, h, 0, 0);
                    }
                    finally { DestroyBitmap(bitmap); }
                }
                return new(w, h, stride, pixels);
            }
            finally { ClosePage(page); }
        }
    }

    public void Dispose()
    {
        lock (NativeGate)
        {
            if (document != IntPtr.Zero) Close(document);
            document = IntPtr.Zero;
            if (pin.IsAllocated) pin.Free();
            if (data is not null) CryptographicOperations.ZeroMemory(data);
            data = null;
        }
    }

    private const string Pdfium = "pdfium.dll";
    [DllImport(Pdfium, EntryPoint = "FPDF_InitLibrary", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Initialize();
    [DllImport(Pdfium, EntryPoint = "FPDF_LoadMemDocument", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr Load(IntPtr data, int size, IntPtr password);
    [DllImport(Pdfium, EntryPoint = "FPDF_GetLastError", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint LastError();
    [DllImport(Pdfium, EntryPoint = "FPDF_GetPageCount", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Count(IntPtr document);
    [DllImport(Pdfium, EntryPoint = "FPDF_LoadPage", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr LoadPage(IntPtr document, int index);
    [DllImport(Pdfium, EntryPoint = "FPDF_GetPageWidth", CallingConvention = CallingConvention.Cdecl)]
    private static extern double PageWidth(IntPtr page);
    [DllImport(Pdfium, EntryPoint = "FPDF_GetPageHeight", CallingConvention = CallingConvention.Cdecl)]
    private static extern double PageHeight(IntPtr page);
    [DllImport(Pdfium, EntryPoint = "FPDFBitmap_CreateEx", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr CreateBitmap(int width, int height, int format, byte* pixels, int stride);
    [DllImport(Pdfium, EntryPoint = "FPDFBitmap_FillRect", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Fill(IntPtr bitmap, int left, int top, int width, int height, uint color);
    [DllImport(Pdfium, EntryPoint = "FPDF_RenderPageBitmap", CallingConvention = CallingConvention.Cdecl)]
    private static extern void RenderBitmap(IntPtr bitmap, IntPtr page, int left, int top, int width, int height, int rotate, int flags);
    [DllImport(Pdfium, EntryPoint = "FPDFBitmap_Destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void DestroyBitmap(IntPtr bitmap);
    [DllImport(Pdfium, EntryPoint = "FPDF_ClosePage", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ClosePage(IntPtr page);
    [DllImport(Pdfium, EntryPoint = "FPDF_CloseDocument", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Close(IntPtr document);
}
