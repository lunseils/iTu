using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace PerfProbe;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Application.EnableVisualStyles();

        if (args.Length > 0 && args[0] == "render")
        {
            int rw = args.Length > 1 ? int.Parse(args[1]) : 1920;
            int rh = args.Length > 2 ? int.Parse(args[2]) : 1080;
            RenderBench(rw, rh);
            return;
        }

        CopyBench();
    }

    // ---------------------------------------------------------------- 纯拷贝基准

    private static void CopyBench()
    {
        // 模拟 SurfaceBuffer.Present 的核心开销：LockBits + 逐行内存拷贝进 DIB。
        // 对比"整屏拷贝"与"仅脏区拷贝"，量化低配机器上的帧预算占用。
        var surfaces = new (string Name, int W, int H)[]
        {
            ("1080p", 1920, 1080),
            ("2K   ", 2560, 1440),
            ("4K   ", 3840, 2160),
        };

        var dirties = new (string Name, Rectangle R)[]
        {
            ("放大镜跟随", new Rectangle(0, 0, 170, 184)),
            ("胶囊悬停",   new Rectangle(0, 0, 620, 64)),
            ("拖选典型",   new Rectangle(0, 0, 900, 600)),
        };

        Console.WriteLine("iTu 分层窗口提交开销基准（Present 像素搬运部分）");
        Console.WriteLine($"进程: {(Environment.Is64BitProcess ? "x64" : "x86")}   逻辑核: {Environment.ProcessorCount}");
        Console.WriteLine();

        foreach (var (name, w, h) in surfaces)
        {
            IntPtr dib = Marshal.AllocHGlobal(w * 4 * h);
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);

            double fullMs = MeasureCopy(bmp, dib, w, h, new Rectangle(0, 0, w, h), 120);
            long fullBytes = (long)w * h * 4;

            Console.WriteLine($"=== {name} {w}×{h} ===");
            Console.WriteLine($"  全量提交        {fullMs,7:F3} ms/帧   {fullBytes / 1048576.0,7:F1} MB   16.7ms 预算 {fullMs / 16.667 * 100,6:F1}%");
            Console.WriteLine($"  等效带宽        {fullBytes / 1048576.0 / (fullMs / 1000.0),7:F0} MB/s");

            foreach (var (dn, dr) in dirties)
            {
                var r = Rectangle.Intersect(dr, new Rectangle(0, 0, w, h));
                double ms = MeasureCopy(bmp, dib, w, h, r, 300);
                long bytes = (long)r.Width * r.Height * 4;
                Console.WriteLine(
                    $"  {dn}  {ms,7:F3} ms/帧   {bytes / 1048576.0,7:F2} MB   16.7ms 预算 {ms / 16.667 * 100,6:F1}%   相对全量 {fullMs / ms,6:F1}×");
            }
            Console.WriteLine();

            Marshal.FreeHGlobal(dib);
        }
    }

    // ---------------------------------------------------------------- 端到端渲染基准

    private static void RenderBench(int w, int h)
    {
        using var form = new iTu.Ui.OverlayForm(new Rectangle(0, 0, w, h))
        {
            MagnifierVisible = false
        };
        form.Bounds = new Rectangle(0, 0, w, h);

        using var snap = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(snap))
        {
            g.Clear(Color.FromArgb(255, 42, 46, 54));
            using var line = new SolidBrush(Color.FromArgb(255, 210, 216, 226));
            for (int y = 0; y < h; y += 40) g.FillRectangle(line, 0, y, w, 1);
        }
        form.Snapshot = snap;

        // 移到屏幕外：保证 UpdateLayeredWindow 仍然成功（在屏外合成），
        // 同时不干扰用户当前桌面。
        form.Location = new Point(-30000, -30000);
        form.Show();
        form.SyncWindowMetrics();
        form.Prepare();

        var o = form.PixelOrigin;
        form.Selection = new Rectangle(o.X + w / 6, o.Y + h / 6, w / 2, h / 2);

        Console.WriteLine("iTu 端到端渲染基准（OverlayForm.Render → 绘制 + 提交）");
        Console.WriteLine($"surface={form.PixelSize.Width}×{form.PixelSize.Height}   origin={o}   逻辑核={Environment.ProcessorCount}");
        Console.WriteLine();

        uint gdi0 = GdiCount();
        long mem0 = GC.GetTotalMemory(true);

        double fullMs = MeasureFrame(() => form.Render(null), 40);
        double dragMs = MeasureFrame(() => form.Render(new Rectangle(o.X + w / 5, o.Y + h / 4, w / 2, h / 2)), 150);
        double lensMs = MeasureFrame(() => form.Render(new Rectangle(o.X + w / 3, o.Y + h / 3, 170, 184)), 150);
        double chipMs = MeasureFrame(() => form.Render(new Rectangle(o.X + w / 3, o.Y + h * 4 / 5, 620, 64)), 150);

        uint gdi1 = GdiCount();
        long mem1 = GC.GetTotalMemory(true);

        Console.WriteLine($"  整窗重绘       {fullMs,7:F3} ms/帧   {fullMs / 16.667 * 100,5:F1}% of 16.7ms");
        Console.WriteLine($"  拖选脏区       {dragMs,7:F3} ms/帧   {dragMs / 16.667 * 100,5:F1}%");
        Console.WriteLine($"  放大镜脏区     {lensMs,7:F3} ms/帧   {lensMs / 16.667 * 100,5:F1}%");
        Console.WriteLine($"  胶囊悬停脏区   {chipMs,7:F3} ms/帧   {chipMs / 16.667 * 100,5:F1}%");
        Console.WriteLine();
        Console.WriteLine($"  GDI 对象   起始 {gdi0}  结束 {gdi1}  增量 {(int)gdi1 - (int)gdi0}");
        Console.WriteLine($"  托管内存   起始 {mem0 / 1024.0:F0} KB  结束 {mem1 / 1024.0:F0} KB");

        form.Hide();
    }

    private static double MeasureCopy(Bitmap bmp, IntPtr dib, int w, int h, Rectangle dirty, int iters)
    {
        Copy(bmp, dib, w, h, dirty);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < iters; i++) Copy(bmp, dib, w, h, dirty);
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds / iters;
    }

    private static unsafe void Copy(Bitmap bmp, IntPtr dib, int w, int h, Rectangle dirty)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int row = w * 4;
            int bytes = dirty.Width * 4;
            byte* src = (byte*)data.Scan0;
            byte* dst = (byte*)dib;
            for (int y = dirty.Top; y < dirty.Bottom; y++)
                Buffer.MemoryCopy(src + y * data.Stride + dirty.Left * 4,
                                  dst + y * row + dirty.Left * 4, bytes, bytes);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static double MeasureFrame(Action render, int iters)
    {
        render();                        // 预热：首帧会建 DIB / 合成压暗底图
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < iters; i++) render();
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds / iters;
    }

    // ---------------------------------------------------------------- GDI 计数

    private const uint GR_GDIOBJECTS = 0;

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    private static uint GdiCount()
    {
        try { return GetGuiResources(Process.GetCurrentProcess().Handle, GR_GDIOBJECTS); }
        catch { return 0; }
    }
}
