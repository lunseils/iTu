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

        if (args.Length > 0 && args[0] == "ink")
        {
            InkBench();
            return;
        }

        if (args.Length > 0 && args[0] == "inkform")
        {
            InkFormBench();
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

    // ---------------------------------------------------------------- 标注绘制基准

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private static void InkBench()
    {
        const int w = 1920, h = 1080;
        const int strokes = 20, pointsPerStroke = 40;

        var rnd = new Random(7);
        var list = new List<iTu.Core.Annotation>(strokes);
        for (int i = 0; i < strokes; i++)
        {
            var pen = new iTu.Core.PenAnnotation
            {
                Stroke = Color.FromArgb(255, 240, 80, 80),
                StrokeWidth = 3f
            };
            float x = rnd.Next(40, w - 300), y = rnd.Next(40, h - 300);
            for (int k = 0; k < pointsPerStroke; k++)
            {
                pen.Points.Add(new PointF(x, y));
                x += rnd.Next(-8, 14);
                y += rnd.Next(-8, 14);
            }
            list.Add(pen);
        }

        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        var offset = new PointF(0, 0);

        iTu.Ui.OverlayInk.Draw(g, list, offset);   // 预热

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 60; i++) iTu.Ui.OverlayInk.Draw(g, list, offset);
        sw.Stop();
        double newMs = sw.Elapsed.TotalMilliseconds / 60;

        // 旧实现等价写法：每条标注各自 Save / Translate / Draw / Restore
        sw.Restart();
        for (int i = 0; i < 60; i++)
        {
            foreach (var a in list)
            {
                var st = g.Save();
                g.TranslateTransform(-offset.X, -offset.Y);
                a.Draw(g);
                g.Restore(st);
            }
        }
        sw.Stop();
        double oldMs = sw.Elapsed.TotalMilliseconds / 60;

        Console.WriteLine($"标注绘制基准：{strokes} 笔 × {pointsPerStroke} 点，画布 {w}×{h}");
        Console.WriteLine($"  旧实现（逐条 Save/Translate/Restore）  {oldMs,7:F3} ms/帧");
        Console.WriteLine($"  新实现（外层一次 Save/Translate）      {newMs,7:F3} ms/帧");
        Console.WriteLine($"  节省                                  {oldMs - newMs,7:F3} ms   提速 {oldMs / newMs,5:F2}×");
        Console.WriteLine();

        Console.WriteLine("DWM 合成同步（替代原固定 140/220ms 等待）");
        DwmFlush();                                 // 预热
        int fail = 0;
        sw.Restart();
        for (int i = 0; i < 30; i++) if (DwmFlush() != 0) fail++;
        sw.Stop();
        double flushMs = sw.Elapsed.TotalMilliseconds / 30;
        Console.WriteLine($"  DwmFlush 平均 {flushMs:F2} ms（失败 {fail}/30）");
        Console.WriteLine($"  相比固定 140 ms 每次保存节省约 {140 - flushMs:F0} ms");
        Console.WriteLine($"  相比固定 220 ms 每次隐藏窗口节省约 {220 - flushMs:F0} ms");
    }

    // ---------------------------------------------------------------- 标注缓存验证

    private static void InkFormBench()
    {
        const int w = 1920, h = 1080;
        const int strokes = 20, pointsPerStroke = 40;

        using var form = new iTu.Ui.OverlayForm(new Rectangle(0, 0, w, h)) { MagnifierVisible = false };
        form.Bounds = new Rectangle(0, 0, w, h);

        using var snap = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(snap)) g.Clear(Color.FromArgb(255, 30, 34, 42));
        form.Snapshot = snap;

        form.Location = new Point(-30000, -30000);
        form.Show();
        form.SyncWindowMetrics();
        form.Prepare();

        var o = form.PixelOrigin;
        var sel = new Rectangle(o.X + 200, o.Y + 150, 1200, 800);
        form.Selection = sel;

        var rnd = new Random(7);
        var list = new List<iTu.Core.Annotation>(strokes);
        for (int i = 0; i < strokes; i++)
        {
            var pen = new iTu.Core.PenAnnotation
            {
                Stroke = Color.FromArgb(255, 235, 90, 90),
                StrokeWidth = 3f
            };
            float x = sel.Left + rnd.Next(30, sel.Width - 120);
            float y = sel.Top + rnd.Next(30, sel.Height - 120);
            for (int k = 0; k < pointsPerStroke; k++)
            {
                pen.Points.Add(new PointF(x, y));
                x += rnd.Next(-8, 14);
                y += rnd.Next(-8, 14);
            }
            list.Add(pen);
        }

        form.Ink = list;
        form.ActiveInk = null;

        // A：缓存命中路径
        form.InkRevision = 1;
        form.Render(sel);
        ulong hashA = HashSurface(form);
        var imgA = GrabRegion(form, sel);

        // B：强制重建缓存（revision 变化）
        form.InkRevision = 2;
        form.Render(sel);
        ulong hashB = HashSurface(form);
        var imgB = GrabRegion(form, sel);

        Console.WriteLine($"标注图层缓存一致性（{strokes} 笔 × {pointsPerStroke} 点）");
        Console.WriteLine($"  缓存命中哈希 = {hashA:X16}");
        Console.WriteLine($"  重建缓存哈希 = {hashB:X16}");
        Console.WriteLine($"  像素一致：{(hashA == hashB ? "PASS" : "FAIL")}");
        if (hashA != hashB)
        {
            int diff = CountDiff(imgA, imgB, out var first);
            Console.WriteLine($"  差异像素 = {diff}  首个差异位置 = {first}");
            imgA.Save(System.IO.Path.Combine(OutDir, "ink_a.png"), ImageFormat.Png);
            imgB.Save(System.IO.Path.Combine(OutDir, "ink_b.png"), ImageFormat.Png);
        }
        Console.WriteLine();

        // 基线：同尺寸脏区但不含标注，用于分离出"标注那部分"的真实成本
        form.Ink = Array.Empty<iTu.Core.Annotation>();
        form.InkRevision++;
        form.Render(sel);
        var sw0 = Stopwatch.StartNew();
        for (int i = 0; i < 120; i++) form.Render(sel);
        sw0.Stop();
        double baseMs = sw0.Elapsed.TotalMilliseconds / 120;
        form.Ink = list;

        // 性能对照
        form.InkRevision = 10;
        form.Render(sel);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 120; i++) form.Render(sel);
        sw.Stop();
        double hitMs = sw.Elapsed.TotalMilliseconds / 120;

        sw.Restart();
        for (int i = 0; i < 120; i++) { form.InkRevision++; form.Render(sel); }
        sw.Stop();
        double rebuildMs = sw.Elapsed.TotalMilliseconds / 120;

        Console.WriteLine($"  无标注基线 {baseMs,7:F3} ms/帧");
        Console.WriteLine($"  缓存命中   {hitMs,7:F3} ms/帧   （标注部分 {(hitMs - baseMs) * 1000,6:F0} µs）");
        Console.WriteLine($"  每帧重建   {rebuildMs,7:F3} ms/帧   （标注部分 {(rebuildMs - baseMs) * 1000,6:F0} µs）");
        Console.WriteLine($"  提速       {(rebuildMs - baseMs) / Math.Max(0.0001, hitMs - baseMs),7:F2}×（按标注部分计）");

        // 另存一份，便于人工核对标注位置是否与选区对齐（回归检查点）
        var finalImg = GrabRegion(form, sel);
        finalImg.Save(System.IO.Path.Combine(OutDir, "ink_cache_check.png"), ImageFormat.Png);
        Console.WriteLine($"  已保存选区截图：{System.IO.Path.Combine(OutDir, "ink_cache_check.png")}");

        form.Hide();
    }

    private static string OutDir
    {
        get
        {
            var d = System.IO.Path.Combine(System.IO.Path.GetFullPath(".."), "verify");
            System.IO.Directory.CreateDirectory(d);
            return d;
        }
    }

    private static Bitmap GrabRegion(iTu.Ui.OverlayForm form, Rectangle screenRect)
    {
        var fi = typeof(iTu.Ui.OverlayForm).GetField("_surface",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var sb = (Bitmap)fi!.GetValue(form)!;
        var o = form.PixelOrigin;
        var local = new Rectangle(screenRect.X - o.X, screenRect.Y - o.Y, screenRect.Width, screenRect.Height);

        var crop = new Bitmap(local.Width, local.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(crop))
            g.DrawImage(sb, new Rectangle(0, 0, local.Width, local.Height), local, GraphicsUnit.Pixel);
        return crop;
    }

    private static int CountDiff(Bitmap a, Bitmap b, out string first)
    {
        first = "无";
        if (a.Width != b.Width || a.Height != b.Height) { first = "尺寸不一致"; return -1; }

        int count = 0;
        int w = a.Width;
        var da = a.LockBits(new Rectangle(0, 0, w, a.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var db = b.LockBits(new Rectangle(0, 0, w, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            unsafe
            {
                for (int y = 0; y < a.Height; y++)
                {
                    byte* pa = (byte*)da.Scan0 + y * da.Stride;
                    byte* pb = (byte*)db.Scan0 + y * db.Stride;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 4;
                        if (pa[i] != pb[i] || pa[i + 1] != pb[i + 1] ||
                            pa[i + 2] != pb[i + 2] || pa[i + 3] != pb[i + 3])
                        {
                            if (count == 0)
                                first = $"({x},{y}) A={pa[i]},{pa[i + 1]},{pa[i + 2]},{pa[i + 3]} B={pb[i]},{pb[i + 1]},{pb[i + 2]},{pb[i + 3]}";
                            count++;
                        }
                    }
                }
            }
        }
        finally
        {
            a.UnlockBits(da);
            b.UnlockBits(db);
        }
        return count;
    }

    private static ulong HashSurface(iTu.Ui.OverlayForm form)
    {
        var fi = typeof(iTu.Ui.OverlayForm).GetField("_surface",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (fi?.GetValue(form) is not Bitmap bmp) return 0;

        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            unsafe
            {
                ulong hash = 14695981039346656037UL;
                byte* p = (byte*)data.Scan0;
                int len = bmp.Width * 4;
                for (int y = 0; y < bmp.Height; y++)
                {
                    byte* row = p + y * data.Stride;
                    for (int x = 0; x < len; x++)
                    {
                        hash ^= row[x];
                        hash *= 1099511628211UL;
                    }
                }
                return hash;
            }
        }
        finally
        {
            bmp.UnlockBits(data);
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
