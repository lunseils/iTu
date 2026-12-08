using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using iTu.Core;

namespace iTu.Ui;

/// <summary>
/// 选区会话：管理多显示器浮层、鼠标交互、窗口吸附与放大镜采样。
/// 所有坐标均为虚拟桌面物理像素。
///
/// 坐标一致性（关键）：
///   · 快照位图与坐标系共用同一个虚拟桌面矩形；
///   · 浮层局部坐标一律由窗口真实几何（PixelOrigin / PixelSize）换算，
///     不用 Monitor.Bounds —— 后者在 DPI 缩放下可能与实际窗口不符。
///
/// 输入（关键）：
///   "按住拖拽"由**两条独立通道**共同驱动，任一通道可用即可：
///     1) WH_MOUSE_LL 全局低级钩子 —— 实时、低延迟，但可能被系统静默摘除
///        （回调超时/安全软件拦截/提权窗口 UIPI）；
///     2) 16ms 轮询 GetCursorPos + GetAsyncKeyState —— 不依赖消息路由，
///        用于兜底：合成 Down/Move/Up，保证"按下即开始、移动即跟手、松开即结束"。
///   两条通道共用同一套状态机，重复事件由 _dragging / _current 幂等吸收。
///
/// 性能约定：
///   · 放大镜取样复用位图，且直接从快照内存取像素（不抓屏、不 GetPixel）；
///   · 重绘只失效真正变化的区域：拖拽时是"新旧选区的差集细带"，而非整个选区；
///   · 等待事件用 MsgWaitForMultipleObjects 带超时阻塞，不空转。
/// </summary>
public sealed class OverlaySession : IDisposable
{
    private const int MagnifierGrid = 11;

    /// <summary>轮询兜底通道的周期（≈60Hz）。</summary>
    private const int PollIntervalMs = 16;

    /// <summary>超过该时长没有任何鼠标事件就写一条告警，便于用户回报问题。</summary>
    private const int NoInputWarnMs = 3000;

    private readonly List<OverlayForm> _forms = new();
    private readonly List<MonitorInfo> _monitors;
    private readonly Rectangle _virtualBounds;
    private readonly AppSettings _settings;

    /// <summary>
    /// 当前截图模式。顶部功能条的下拉菜单可以在会话内切换（自由/窗口/全屏），
    /// 所以这里不是 readonly。
    /// </summary>
    private CaptureMode _mode;

    /// <summary>每个浮层复用一张放大镜取样图，避免高频分配。</summary>
    private readonly Dictionary<OverlayForm, Bitmap> _magnifierBuffers = new();

    /// <summary>快照像素取样器（一次 LockBits → 纯内存读取）。</summary>
    private SnapshotSampler? _sampler;

    private Bitmap? _snapshot;
    private List<WindowTarget> _windows = new();
    private Point _start;
    private Point _current;
    private bool _dragging;
    private bool _finished;

    // 上一帧状态，用于计算脏区
    private Rectangle _lastSelection = Rectangle.Empty;
    private Point _lastCursor = new(int.MinValue, int.MinValue);
    private Rectangle? _lastSnap;
    private Rectangle? _lastHover;
    private bool _lastMagVisible;

    /// <summary>鼠标下那个窗口（整块会被高亮，点一下就变成选区）。</summary>
    private WindowTarget? _hoverTarget;
    private Rectangle? _hoverWindow;
    private Rectangle? _snapHint;
    private string? _hoverTitle;

    public OverlaySession(AppSettings settings, CaptureMode mode = CaptureMode.Region)
    {
        _settings = settings;
        _mode = mode;
        _monitors = DisplayInfo.GetMonitors();
        _virtualBounds = DisplayInfo.GetVirtualBounds(_monitors);
    }

    /// <summary>选区结果（虚拟桌面坐标）。</summary>
    public Rectangle Selection { get; private set; } = Rectangle.Empty;

    /// <summary>选区内的图像。</summary>
    public Bitmap? Result { get; private set; }

    /// <summary>
    /// 是否有浮层会话进行中。
    ///
    /// 编辑器有 700ms 周期的"重申置顶"定时器；如果截图时编辑器还开着，
    /// 它会反复把自己顶到新浮层之上，遮住待选区域，还会被拍进新快照。
    /// 编辑器在自顶前检查本标志即可互斥（退出会话后自动恢复自顶）。
    /// </summary>
    public static bool IsSessionActive => Volatile.Read(ref _activeSessions) > 0;

    private static int _activeSessions;

    // 输入诊断计数
    private int _downCount;
    private int _moveCount;
    private int _upCount;
    private bool _noInputWarned;

    /// <summary>胶囊工具栏的屏幕矩形（画在遮罩层上，不是独立窗口）。</summary>
    private Rectangle _pillScreen;

    /// <summary>胶囊上悬停的格位（-1 无）。</summary>
    private int _pillHover = -1;

    /// <summary>用户点的是胶囊上的"保存"：出图后直接写文件，不再进编辑器。</summary>
    public bool SaveRequested { get; private set; }

    /// <summary>用户点了"钉在桌面"：出图后直接钉出。</summary>
    public bool PinRequested { get; private set; }

    /// <summary>用户点了"分享"：出图后弹分享菜单。</summary>
    public bool ShareRequested { get; private set; }

    /// <summary>翻译是否已写回选区画面（原文被背景色填掉、原位换成译文）。</summary>
    public bool TranslateApplied { get; private set; }

    /// <summary>导出时是否加柔和投影（参考图里的"阴影"勾选）。</summary>
    public bool ShadowEnabled { get; private set; }

    /// <summary>当前选中的绘制工具（null = 只调选区）。</summary>
    public Core.AnnotationKind? Tool { get; private set; }

    private readonly List<Core.Annotation> _strokes = new();

    /// <summary>
    /// 标注结构版本：增删笔画时递增，供浮层的"标注图层缓存"判断是否需要重建。
    /// 内容不变的移动/悬停不递增，缓存才能跨帧复用。
    /// </summary>
    private long _inkRevision;

    /// <summary>
    /// 上一帧已提交的标注版本。移动/缩放/改样式只递增 _inkRevision 而不改笔画数量，
    /// 必须用它把标注区域并入脏区，否则画面完全不刷新（2026-12-09 全量审查 S1）。
    /// </summary>
    private long _lastInkRevision;

    /// <summary>上一帧参与脏区的选中元素包围盒（用于擦掉旧位置的选框与标注）。</summary>
    private Rectangle _lastInkDirty;

    /// <summary>被撤销掉的笔画（"重做"取回用；新画一笔即作废）。</summary>
    private readonly List<Core.Annotation> _redo = new();

    private Core.Annotation? _active;
    private bool _inkActive;

    /// <summary>当前笔画颜色。</summary>
    private Color _inkColor = Color.FromArgb(255, 255, 0, 0);

    /// <summary>画笔/马赛克/模糊的默认粗细。</summary>
    private float _inkWidth = 2.4f;

    /// <summary>形状（矩形/椭圆/直线）的默认粗细。</summary>
    private float _shapeWidth = 3f;

    /// <summary>箭头的默认粗细；箭头整体大小由它推导，默认 5。</summary>
    private float _arrowWidth = 5f;

    /// <summary>形状是否填充。</summary>
    private bool _inkFill;

    /// <summary>文字默认字号；序号的大小也以它为基准换算。</summary>
    private float _inkFontSize = 25f;

    /// <summary>字号 → 序号半径的换算系数（25 号字 ≈ 13 px 半径，与历史默认一致）。</summary>
    private const float NumberRadiusPerFont = 0.52f;

    /// <summary>次级胶囊（同层手绘：子类型/粗细/填充/字号/色块）。</summary>
    private ToolFlyout? _fly;
    private bool _flyVisible;
    private PillAction _flyOwner = PillAction.None;

    /// <summary>颜色弹层（同层手绘）。</summary>
    private ColorPickerChrome? _popup;

    /// <summary>顶部居中的功能条（同层手绘，参考图二）。</summary>
    private readonly QuickBar _bar = new();

    /// <summary>正在拖动功能条（记录按下点与条左上角的偏移）。</summary>
    private bool _barDrag;
    private Point _barGrab;

    /// <summary>本次会话里被"隐藏当前窗口"最小化掉的窗口（会话结束还原）。</summary>
    private readonly List<IntPtr> _hiddenWindows = new();

    /// <summary>用户在顶部功能条上点了「录屏」：会话结束后直接进入录制流程。</summary>
    public bool RecordRequested { get; private set; }

    /// <summary>遮罩层上画好的标注（屏幕坐标）。</summary>
    public IReadOnlyList<Core.Annotation> Strokes => _strokes;

    /// <summary>圆角胶囊（贴在同一行、胶囊右侧）的屏幕矩形。</summary>
    public Rectangle RadiusBarScreen { get; private set; } = Rectangle.Empty;

    private int _lastRadius = -1;
    private int _lastStrokeCount = -1;
    private bool _lastDragging;
    private Rectangle _lastPillScreen;
    private Rectangle _lastRadiusBarScreen;
    private bool _lastShadowEnabled;
    private int _lastPillHover = -1;

    /// <summary>选区调节的抓取点。</summary>
    public enum Grip { None, New, Move, L, R, T, B, TL, TR, BL, BR }

    private Grip _grip = Grip.None;

    /// <summary>正在拖圆角滑杆（按住时跟随鼠标）。</summary>
    private bool _radiusDrag;
    private Rectangle _radiusSlider;
    private Rectangle _gripRect;          // 拖动开始时的选区
    private Point _gripStart;

    /// <summary>圆角半径（图像像素），保存时生效，拖动中实时预览。</summary>
    public int Radius { get; private set; }

    /// <summary>开始选区。返回 true 表示用户确认了选区。</summary>
    public bool Run(CaptureMode mode)
    {
        // 实例复用时清掉上一轮的状态，避免"取消"后再次 Run 直接返回旧图
        _mode = mode;
        _finished = false;
        Result = null;
        SaveRequested = PinRequested = ShareRequested = false;
        TranslateApplied = false;
        ShadowEnabled = false;
        Radius = 0;
        Tool = null;
        Selection = Rectangle.Empty;
        _strokes.Clear();
        _inkRevision++;
        _lastInkRevision = _inkRevision;
        _lastInkDirty = Rectangle.Empty;
        DropRedo();
        _active = null;
        _inkActive = false;
        _dragging = false;
        _grip = Grip.None;
        _radiusDrag = false;
        _radiusSlider = Rectangle.Empty;
        _lastSelection = Rectangle.Empty;
        _lastCursor = new Point(int.MinValue, int.MinValue);
        _lastSnap = _lastHover = null;
        _lastPillScreen = _lastRadiusBarScreen = Rectangle.Empty;
        _lastFlyRect = _lastPickerRect = Rectangle.Empty;
        _lastHint = null;
        _lastHintPos = Point.Empty;
        _chromeDirty = false;
        _flyVisible = false;
        _popup = null;
        _lastPillHover = -1;
        _lastRadius = -1;
        _lastStrokeCount = -1;
        _lastDragging = false;
        _lastShadowEnabled = false;
        _paintPosted = false;
        _selected = null;
        _lastSelectedAnnotation = null;
        _movingAnnotation = false;
        _scalingText = false;
        _lastClickedAnnotation = null;
        _lastAnnotationClickTick = 0;
        _editingText = null;
        _textEditOpenedAt = 0;
        _textHideTicket = 0;
        // 会话结束才真正销毁输入窗（编辑期间只 Hide 复用，避免反复重建输入法上下文）
        try { _textEditForm?.Dispose(); } catch { /* 销毁失败不阻断收尾 */ }
        _textEditForm = null;
        _editingIsNew = false;
        _editingOriginal = string.Empty;
        _suppressTextCreateUntil = 0;
        _lastEditingBounds = Rectangle.Empty;
        StopCursorBlink();
        _downCount = _moveCount = _upCount = 0;
        _noInputWarned = false;
        _lastDownTick = 0;
        _downConsumed = false;
        _textBusy = false;
        _statusText = null;
        _statusOwner = PillAction.None;
        _statusUntil = 0;
        _statusTimer?.Stop();
        _sessionClock.Restart();

        RecordRequested = false;
        _barDrag = false;
        _rightWasDown = false;
        _lastRightTick = 0;
        _hoverTarget = null;
        _hoverWindow = null;
        _hoverTitle = null;
        _lastHover = null;
        _hiddenWindows.Clear();
        _lastBarRect = Rectangle.Empty;

        // 快照与坐标换算必须共用同一个虚拟桌面矩形
        var desktop = ScreenCapture.CaptureDesktop(_virtualBounds);
        _snapshot = desktop.Image;
        _windows = desktop.Windows;
        // 采样器会把整屏像素复制成 byte[]（4K 下约 33 MB）。只在真正需要
        // 放大镜取色时构造；关闭放大镜的会话不该为它付这 33 MB 分配与拷贝。
        _sampler = _settings.ShowMagnifier ? new SnapshotSampler(_snapshot) : null;

        // 顶部居中的功能条：本次会话固定位置，用户可拖动
        _bar.Visible = true;
        _bar.Collapsed = false;
        _bar.MenuOpen = false;
        _bar.CurrentMode = _mode switch
        {
            CaptureMode.Window => QuickBar.Menu.Window,
            CaptureMode.FullScreen => QuickBar.Menu.Fullscreen,
            _ => QuickBar.Menu.Region
        };
        _bar.PlaceTopCenter(_virtualBounds);
        _bar.Changed -= OnChromeChanged;
        _bar.Changed += OnChromeChanged;

        Log.Info($"[overlay] 会话开始 mode={mode} 显示器={_monitors.Count} " +
                 $"虚拟桌面={_virtualBounds} 快照={_snapshot.Width}x{_snapshot.Height} " +
                 $"放大镜={_settings.ShowMagnifier} 可选窗口={_windows.Count} " +
                 $"功能条={_bar.Bounds} 截图按钮={_bar.CaptureButtonBounds} 圆圈={_bar.CheckBounds}");

        // 整个编辑器只有一个分层窗口，覆盖整个虚拟桌面（含负坐标显示器）。
        // 选区、圆角条、胶囊、次级胶囊、颜色弹层、标注、放大镜都画在它的同一张位图上。
        var form = new OverlayForm(_virtualBounds)
        {
            Snapshot = _snapshot,
            MagnifierVisible = _settings.ShowMagnifier
        };
        form.KeyDown += OnKeyDown;
        form.RedrawRequested += OnRedrawRequested;
        _forms.Add(form);
        if (_settings.ShowMagnifier)
            _magnifierBuffers[form] = new Bitmap(MagnifierGrid, MagnifierGrid, PixelFormat.Format32bppArgb);

        try
        {
            Interlocked.Increment(ref _activeSessions);

            form.Show();

            // 定位后立刻同步真实几何，后续所有换算都基于它
            Native.SetWindowPos(form.Handle, new IntPtr(-1),
                _virtualBounds.Left, _virtualBounds.Top,
                _virtualBounds.Width, _virtualBounds.Height,
                Native.SWP_SHOWWINDOW);
            form.SyncWindowMetrics();

            // 预热同一张位图（压暗底图 + 首帧提交），避免第一次鼠标事件撞上合成开销
            form.Prepare();

            foreach (var f in _forms)
                Log.Info($"[overlay] 浮层 hwnd=0x{f.Handle.ToInt64():X} " +
                         $"origin={f.PixelOrigin} size={f.PixelSize} visible={f.Visible}");

            Native.GetCursorPos(out var p);
            _current = new Point(p.X, p.Y);
            UpdateCursor(_current);

            // 唯一浮层负责键盘焦点（Esc / Enter / 文字输入需要）
            var focusForm = _forms.FirstOrDefault();
            if (focusForm != null)
            {
                focusForm.Activate();
                focusForm.Focus();
                Log.Info($"[overlay] 焦点浮层 hwnd=0x{focusForm.Handle.ToInt64():X} " +
                         $"前台={Native.GetForegroundWindow() == focusForm.Handle}");
            }

            if (mode == CaptureMode.Window)
            {
                UpdateHoverWindow();
            }
            else
            {
                UpdateMagnifier();
            }
            Redraw();

            // 用全局低级鼠标钩子 + 16ms 轮询双通道驱动选区
            StartInput();

            // 阻塞等待用户完成选区（Esc 取消 / Enter 确认 / 拖拽抬手）
            PumpUntilFinished();
        }
        finally
        {
            // 先解除"浮层进行中"，会话结束后编辑器可以恢复自顶
            Interlocked.Decrement(ref _activeSessions);

            StopInput();

            // 「隐藏当前窗口」是临时把目标窗口最小化：会话一结束就还原，
            // 否则用户会莫名其妙少一个窗口（还以为程序把它关掉了）。
            RestoreHiddenWindows();

            _bar.Visible = false;
            _bar.Changed -= OnChromeChanged;

            foreach (var f in _forms)
            {
                f.Close();
                f.Dispose();
            }
            _forms.Clear();

            foreach (var b in _magnifierBuffers.Values) b.Dispose();
            _magnifierBuffers.Clear();
        }

        Log.Info($"[overlay] 会话结束 选区={Selection.Width}x{Selection.Height} " +
                 $"down={_downCount} move={_moveCount} up={_upCount}");

        try
        {
            if (Selection.Width > 0 && Selection.Height > 0 && _snapshot != null)
            {
                var clipped = Rectangle.Intersect(Selection, _virtualBounds);

                // 完全落在虚拟桌面之外时不要兜底成 1×1 —— 那会变成一张"纯白小图"
                if (clipped.Width <= 0 || clipped.Height <= 0)
                {
                    Log.Info("[overlay] 选区与桌面无交集，放弃产出");
                    return false;
                }

                // 真正截屏发生在"保存"这一刻：浮层已关闭，给 DWM 一点时间撤掉，
                // 再从活屏抓一次；抓取失败退回会话快照。
                WaitComposited(140);

                Result = GrabLive(clipped) ?? CropSnapshot(clipped);

                // 标注合成到截图上（先偏移到图片坐标再画）
                if (_strokes.Count > 0)
                {
                    var shifted = _strokes.Select(a =>
                    {
                        var c = a.Clone();
                        ShiftBy(c, -clipped.Left, -clipped.Top);
                        return c;
                    }).ToList();
                    Ui.OverlayInk.Composite(Result, shifted);

                    // 预览与出图各自缓存了 Font / 中间位图，出图完成即可释放
                    foreach (var a in _strokes) a.ReleaseCachedResources();
                    foreach (var a in shifted) a.ReleaseCachedResources();
                }

                // 圆角：裁掉四角，导出后是透明（不是白角）
                if (Radius > 0) Result = ApplyRadius(Result, Radius);

                // 勾了"阴影"：再叠一层柔和投影（会略微扩大画布）
                if (ShadowEnabled) Result = Core.ImageRounder.AddShadow(Result, Radius);
            }

            return Result != null;
        }
        finally
        {
            // 合成/圆角/阴影任一步抛异常也必须释放快照，否则复用会话会一直占着全屏位图。
            _snapshot?.Dispose();
            _snapshot = null;
            _sampler = null;
        }
    }

    /// <summary>
    /// 阻塞式消息循环。
    ///
    /// 用 MsgWaitForMultipleObjects 带超时等待：
    ///   · 有消息到达 → 立即返回并处理，响应无延迟；
    ///   · 无消息 → 线程休眠至多 50ms，不占 CPU；
    ///   · 每轮重新检查浮层是否仍存在，避免被外部关闭后无限挂死。
    /// </summary>
    private void PumpUntilFinished()
    {
        while (!_finished)
        {
            Application.DoEvents();

            if (_finished) break;

            // 浮层被外部关闭时结束会话，避免永久挂死
            if (_forms.Count == 0 || _forms.TrueForAll(f => f.IsDisposed || !f.Visible))
            {
                _finished = true;
                break;
            }

            Native.MsgWaitForMultipleObjects(0, IntPtr.Zero, false, 50, Native.QS_ALLINPUT);
        }
    }

    // ---- 输入：低级钩子（主）+ 16ms 轮询（兜底），共用同一状态机 ----

    private MouseHook? _hook;
    private System.Windows.Forms.Timer? _poll;

    private void StartInput()
    {
        _hook = new MouseHook();
        _hook.Down += e =>
        {
            if (_downCount++ == 0) LogFirstEvent("down", e);
            OnPointerDown(e.Position);
        };
        _hook.Move += e =>
        {
            if (_moveCount++ == 0) LogFirstEvent("move", e);
            OnPointerMove(e.Position);
        };
        _hook.Up += e =>
        {
            if (_upCount++ == 0) LogFirstEvent("up", e);
            OnPointerUp(e.Position);
        };
        // 右键：截图界面里随处可退出（菜单/弹层开着时先收起它们）
        _hook.RightDown += e => OnRightClick(e.Position);
        _hook.Install();

        // 轮询兜底：钩子被系统摘除 / 事件被丢弃 / 合成输入不走钩子时，
        // 仍能保证"按下开始、按住移动跟手、松开结束"。
        _poll = new System.Windows.Forms.Timer { Interval = PollIntervalMs };
        _poll.Tick += (_, _) => PollInput();
        _poll.Start();

        Log.Info($"[input] 输入通道就绪 hook={_hook.IsInstalled} poll={PollIntervalMs}ms");
    }

    private void LogFirstEvent(string kind, MouseHookEvent e) =>
        Log.Info($"[input] 首次 {kind} 事件 坐标=({e.Position.X},{e.Position.Y}) " +
                 $"注入={e.Injected}");

    private void StopInput()
    {
        _poll?.Stop();
        _poll?.Dispose();
        _poll = null;

        _hook?.Dispose();
        _hook = null;
    }

    /// <summary>轮询兜底通道：不依赖消息路由，直接读物理光标与按键状态。</summary>
    private void PollInput()
    {
        if (_finished || _modalOpen || _forms.Count == 0) return;

        // 被节流推迟的最后一帧：由这条 16ms 心跳补上，
        // 保证鼠标停下后画面一定追平（不会停在倒数第二帧）。
        if (_paintDeferred) RequestRedraw();

        // 功能条的状态提示是按时间到点消失的，借这个 16ms 心跳来收尾
        _bar.ClearStatusIfExpired();

        Native.GetCursorPos(out var p);
        var pt = new Point(p.X, p.Y);
        bool down = Native.IsLeftButtonDown();

        // 右键兜底：钩子被摘除 / 事件被丢弃时，轮询仍能感知"右键按下"。
        // 与钩子通道共用 260ms 去重，不会重复触发。
        bool rightDown = Native.IsRightButtonDown();
        if (rightDown && !_rightWasDown) OnRightClick(pt);
        _rightWasDown = rightDown;

        if (down)
        {
            if (_inkActive)
            {
                // 正在画标注：左键持续按下期间一律续画（轮询兜底）
                if (pt != _current) OnPointerMove(pt);
            }
            else if (!_dragging && !_downConsumed)
            {
                OnPointerDown(pt);       // 兜底：钩子没送出 Down 也能开始拖拽
            }
            else if (pt != _current)
            {
                // 按下已被钩子消费（例如点击胶囊）：轮询只负责悬停反馈，
                // 不能再次投递 Down，否则按住按钮会每 120ms 重复触发一次动作。
                OnPointerMove(pt);
            }
        }
        else if (_inkActive)
        {
            OnPointerUp(pt);             // 松开：结束这一笔
        }
        else if (_dragging || _movingAnnotation || _scalingText || _barDrag || _radiusDrag)
        {
            // 所有拖动态都要有 Up 兜底，否则钩子丢事件后元素/滑杆会一直粘在鼠标上。
            OnPointerUp(pt);
        }
        else if (pt != _current)
        {
            // 悬停兜底：钩子被系统摘除、或输入来自 SetCursorPos/远程桌面这类
            // 不产生 WM_MOUSEMOVE 的移动时，窗口高亮与光标形态全靠这条通道维持。
            // 这里只转发 Move，绝不投递 Down，所以不会重复触发点击。
            OnPointerMove(pt);
        }

        if (!_noInputWarned && _downCount == 0 && _moveCount == 0 &&
            _sessionClock.ElapsedMilliseconds > NoInputWarnMs)
        {
            _noInputWarned = true;
            Log.Info("[input] 警告：3 秒内没有收到任何鼠标事件。若此时拖动无效，" +
                     "说明浮层未获得输入（检查是否有旧版本实例占用、或浮层是否真的显示）。");
        }
    }

    private readonly System.Diagnostics.Stopwatch _sessionClock = System.Diagnostics.Stopwatch.StartNew();

    private long _lastDownTick;

    /// <summary>本帧右键是否按住（轮询兜底用：钩子被摘掉时仍能右键退出）。</summary>
    private bool _rightWasDown;

    private long _lastRightTick;

    /// <summary>
    /// 右键 = 随处退出截图（需求 3）。
    ///
    /// 不做"看场景分行为"的处理：无论光标在选区内、控件上、功能条上，
    /// 右键都是退出 —— 用户要的就是一个随时能走的出口。
    /// 唯一的例外是系统取色框打开期间（那是另一个模态窗口自己的右键）。
    /// </summary>
    private void OnRightClick(Point p)
    {
        if (_finished || _modalOpen) return;

        long now = Environment.TickCount64;
        if (now - _lastRightTick < 260) return;   // 钩子 + 轮询去重
        _lastRightTick = now;

        if (_popup != null) DismissPopup();
        if (_flyVisible) HideFlyout();

        Log.Info($"[input] 右键退出截图 at={p.X},{p.Y}");
        Selection = Rectangle.Empty;
        Finish();
    }


    /// <summary>当前选中的标注（文字元素可拖动、缩放、双击再次编辑）。</summary>
    private Core.Annotation? _selected;

    /// <summary>正在编辑文字时的不可见输入窗口。</summary>
    private TextInputForm? _textEditForm;

    /// <summary>正在编辑的文字标注（新建时已加入 _strokes，便于实时预览）。</summary>
    private Core.TextAnnotation? _editingText;

    private bool _editingIsNew;
    private string _editingOriginal = string.Empty;

    /// <summary>上一帧编辑文字的包围盒：新旧区域都要重绘，否则删字后会留下残影。</summary>
    private Rectangle _lastEditingBounds;

    /// <summary>编辑光标呼吸动画：定时器 + 相位。</summary>
    private System.Windows.Forms.Timer? _cursorBlinkTimer;
    private float _editingCursorPhase = 1f;

    /// <summary>刚结束文字编辑后的一小段时间内忽略"点空白新建"，避免关了又开。</summary>
    private long _suppressTextCreateUntil;

    /// <summary>本次编辑开始的时间戳：用于吞掉开启瞬间同一手势的重复按下。</summary>
    private long _textEditOpenedAt;

    /// <summary>
    /// 隐藏输入窗的"票据"：隐藏被投递到消息队列执行，若期间又重新开始编辑，
    /// 旧票据失效，避免"刚显示又被上一轮排队的 Hide 藏起来"。
    /// </summary>
    private int _textHideTicket;

    private Core.Annotation? _lastSelectedAnnotation;

    /// <summary>正在按住拖动选中的元素。</summary>
    private bool _movingAnnotation;

    /// <summary>正在拖右下角手柄缩放文字字号。</summary>
    private bool _scalingText;

    private Point _moveLastPoint;
    private RectangleF _scaleBounds;
    private Grip _scaleGrip = Grip.None;
    private Point _scaleStartPoint;
    private float _scaleLastSx = 1f;
    private float _scaleLastSy = 1f;

    private long _lastAnnotationClickTick;
    private Core.Annotation? _lastClickedAnnotation;

    /// <summary>命中已有标注（从后往前，后画的在上）。所有工具产生的元素都可选中。</summary>
    private Core.Annotation? HitAnnotationAt(Point p)
    {
        for (int i = _strokes.Count - 1; i >= 0; i--)
        {
            if (_strokes[i].HitTest(p)) return _strokes[i];
        }
        return null;
    }

    /// <summary>任意标注的屏幕包围盒（选中框与缩放手柄都按它计算）。</summary>
    private static RectangleF AnnotationBounds(Core.Annotation a)
    {
        switch (a)
        {
            case Core.RectAnnotation r: return r.Rect;
            case Core.EllipseAnnotation e: return e.Rect;
            case Core.MosaicAnnotation m: return m.Rect;
            case Core.BlurAnnotation b: return b.Rect;
            case Core.TranslationAnnotation tr: return tr.Rect;
            case Core.LineAnnotation l: return SegmentBounds(l.Start, l.End, l.StrokeWidth);
            case Core.ArrowAnnotation ar: return SegmentBounds(ar.Start, ar.End, ar.StrokeWidth);
            case Core.PenAnnotation p: return PointsBounds(p.Points, p.StrokeWidth);
            case Core.TextAnnotation t: return t.Bounds;
            case Core.NumberAnnotation n:
                return new RectangleF(n.Position.X - n.Radius, n.Position.Y - n.Radius,
                                      n.Radius * 2, n.Radius * 2);
            default: return RectangleF.Empty;
        }
    }

    private static RectangleF SegmentBounds(PointF a, PointF b, float stroke)
    {
        float pad = Math.Max(2f, stroke);
        return RectangleF.FromLTRB(
            MathF.Min(a.X, b.X) - pad, MathF.Min(a.Y, b.Y) - pad,
            MathF.Max(a.X, b.X) + pad, MathF.Max(a.Y, b.Y) + pad);
    }

    private static RectangleF PointsBounds(List<PointF> pts, float stroke)
    {
        if (pts.Count == 0) return RectangleF.Empty;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        foreach (var p in pts)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }

        float pad = Math.Max(2f, stroke);
        return RectangleF.FromLTRB(minX - pad, minY - pad, maxX + pad, maxY + pad);
    }

    /// <summary>
    /// 把标注几何限制在虚拟桌面附近。
    ///
    /// 缩放手柄贴到锚点时，累计比例可能把坐标推到几十万像素；
    /// GDI+ 在这种极端坐标下绘制会直接触发非托管崩溃（进程静默退出）。
    /// </summary>
    private void ClampInkGeometry(Core.Annotation a)
    {
        const float pad = 4000f;
        float l = _virtualBounds.Left - pad, t = _virtualBounds.Top - pad;
        float r = _virtualBounds.Right + pad, b = _virtualBounds.Bottom + pad;

        PointF ClampPt(PointF pt) => new(Math.Clamp(pt.X, l, r), Math.Clamp(pt.Y, t, b));

        RectangleF ClampRc(RectangleF rf) => new(
            Math.Clamp(rf.X, l, r),
            Math.Clamp(rf.Y, t, b),
            Math.Clamp(rf.Width, 4f, _virtualBounds.Width + pad * 2),
            Math.Clamp(rf.Height, 4f, _virtualBounds.Height + pad * 2));

        switch (a)
        {
            case Core.TextAnnotation tx: tx.Position = ClampPt(tx.Position); break;
            case Core.NumberAnnotation n: n.Position = ClampPt(n.Position); break;
            case Core.RectAnnotation rc: rc.Rect = ClampRc(rc.Rect); break;
            case Core.EllipseAnnotation el: el.Rect = ClampRc(el.Rect); break;
            case Core.MosaicAnnotation mo: mo.Rect = ClampRc(mo.Rect); break;
            case Core.BlurAnnotation bl: bl.Rect = ClampRc(bl.Rect); break;
            case Core.TranslationAnnotation tr: tr.Rect = ClampRc(tr.Rect); break;
            case Core.LineAnnotation ln:
                ln.Start = ClampPt(ln.Start);
                ln.End = ClampPt(ln.End);
                break;
            case Core.ArrowAnnotation ar:
                ar.Start = ClampPt(ar.Start);
                ar.End = ClampPt(ar.End);
                break;
            case Core.PenAnnotation pn:
                for (int i = 0; i < pn.Points.Count; i++) pn.Points[i] = ClampPt(pn.Points[i]);
                break;
        }
    }

    /// <summary>按 grip 拖动后的新包围盒（最小 6×6，不允许翻转）。</summary>
    private static RectangleF ResizeSelection(RectangleF start, Point from, Point to, Grip grip)
    {
        float dx = to.X - from.X, dy = to.Y - from.Y;
        float l = start.Left, t = start.Top, r = start.Right, b = start.Bottom;

        switch (grip)
        {
            case Grip.L: l += dx; break;
            case Grip.R: r += dx; break;
            case Grip.T: t += dy; break;
            case Grip.B: b += dy; break;
            case Grip.TL: l += dx; t += dy; break;
            case Grip.TR: r += dx; t += dy; break;
            case Grip.BL: l += dx; b += dy; break;
            case Grip.BR: r += dx; b += dy; break;
        }

        if (r - l < 6f)
        {
            if (grip is Grip.L or Grip.TL or Grip.BL) l = r - 6f; else r = l + 6f;
        }
        if (b - t < 6f)
        {
            if (grip is Grip.T or Grip.TL or Grip.TR) t = b - 6f; else b = t + 6f;
        }

        return RectangleF.FromLTRB(l, t, r, b);
    }

    /// <summary>grip 对应的固定锚点：拖动的对角（或对边）保持不动。</summary>
    private static PointF ScaleAnchor(RectangleF start, Grip grip) => grip switch
    {
        Grip.TL => new PointF(start.Right, start.Bottom),
        Grip.TR => new PointF(start.Left, start.Bottom),
        Grip.BL => new PointF(start.Right, start.Top),
        Grip.BR => new PointF(start.Left, start.Top),
        Grip.T => new PointF(start.Left, start.Bottom),
        Grip.B => new PointF(start.Left, start.Top),
        Grip.L => new PointF(start.Right, start.Top),
        Grip.R => new PointF(start.Left, start.Top),
        _ => new PointF(start.Left, start.Top)
    };

    /// <summary>把标注几何按 (sx, sy) 以 (ax, ay) 为锚点缩放（支持非等比）。</summary>
    private static void ScaleAnnotation(Core.Annotation a, float ax, float ay, float sx, float sy)
    {
        if (Math.Abs(sx - 1f) < 0.0001f && Math.Abs(sy - 1f) < 0.0001f) return;

        switch (a)
        {
            case Core.RectAnnotation r: r.Rect = ScaleRect(r.Rect, ax, ay, sx, sy); break;
            case Core.EllipseAnnotation e: e.Rect = ScaleRect(e.Rect, ax, ay, sx, sy); break;
            case Core.MosaicAnnotation m: m.Rect = ScaleRect(m.Rect, ax, ay, sx, sy); break;
            case Core.BlurAnnotation b: b.Rect = ScaleRect(b.Rect, ax, ay, sx, sy); break;
            case Core.TranslationAnnotation tr:
                // 译文的绘制以 SamplePatch（铺底/字号/位置）为准，Rect 只管命中。
                // 两者必须同比缩放，否则选中框变大而译文纹丝不动（2026-12-09 S3）。
                tr.Rect = ScaleRect(tr.Rect, ax, ay, sx, sy);
                if (tr.SamplePatch.Width > 0 && tr.SamplePatch.Height > 0)
                {
                    tr.SamplePatch = Rectangle.Round(ScaleRect(
                        new RectangleF(tr.SamplePatch.X, tr.SamplePatch.Y,
                                       tr.SamplePatch.Width, tr.SamplePatch.Height),
                        ax, ay, sx, sy));
                }
                tr.InkHeight = Math.Max(1, (int)Math.Round(tr.InkHeight * ((sx + sy) / 2f)));
                tr.ReleaseCachedResources();   // 清掉按旧尺寸缓存的字体/铺底，并重置目标字号
                break;
            case Core.LineAnnotation l:
                l.Start = ScalePoint(l.Start, ax, ay, sx, sy);
                l.End = ScalePoint(l.End, ax, ay, sx, sy);
                break;
            case Core.ArrowAnnotation ar:
                ar.Start = ScalePoint(ar.Start, ax, ay, sx, sy);
                ar.End = ScalePoint(ar.End, ax, ay, sx, sy);
                break;
            case Core.PenAnnotation p:
                for (int i = 0; i < p.Points.Count; i++)
                    p.Points[i] = ScalePoint(p.Points[i], ax, ay, sx, sy);
                break;
            case Core.TextAnnotation t:
                t.Position = ScalePoint(t.Position, ax, ay, sx, sy);
                t.FontSize = Math.Clamp(t.FontSize * ((sx + sy) / 2f), 8f, 300f);
                break;
            case Core.NumberAnnotation n:
                n.Position = ScalePoint(n.Position, ax, ay, sx, sy);
                n.Radius = Math.Clamp(n.Radius * ((sx + sy) / 2f), 6f, 120f);
                break;
        }
    }

    private static RectangleF ScaleRect(RectangleF r, float ax, float ay, float sx, float sy) => new(
        ax + (r.X - ax) * sx,
        ay + (r.Y - ay) * sy,
        r.Width * sx,
        r.Height * sy);

    private static PointF ScalePoint(PointF p, float ax, float ay, float sx, float sy) => new(
        ax + (p.X - ax) * sx,
        ay + (p.Y - ay) * sy);

    private static float Dist(Point a, PointF b)
    {
        float dx = a.X - b.X, dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>本次物理按下是否已被状态机消费；防止轮询通道在按住期间重复触发同一点击。</summary>
    private bool _downConsumed;

    /// <summary>
    /// 模态取色框打开期间为 true。输入走的是全局低级鼠标钩子，它不认识窗口归属，
    /// 取色框上的点击会原样送进状态机（选区被清空重画、点空白处还会结束会话）。
    /// 所以模态期间三个入口一起早退。
    /// </summary>
    private bool _modalOpen;

    private void OnPointerDown(Point p)
    {
        if (_finished || _dragging || _inkActive || _modalOpen) return;

        // 钩子与轮询兜底可能把同一次按下投递两遍（工具会被切成"开→关"），
        // 120ms 内的连续下行按一次处理。
        long now = Environment.TickCount64;
        if (now - _lastDownTick < 120) return;
        _lastDownTick = now;

        // 正在编辑文字时点击画布：先结束编辑。
        // 点在正在编辑的文字上时只结束编辑（不顺势把它拖走）；
        // 点其它位置则让本次点击继续生效（点工具/点元素都能立刻响应）。
        if (_editingText != null)
        {
            // 刚点开编辑的 120ms 内，把同一手势的重复投递直接吞掉：
            // 否则会出现"输入框刚显示就被自己确认成空文本"的抖动（日志里表现为
            // 开始后 100ms 即 cancel=false 长度=0），紧接着再次点开就进入崩溃高发路径。
            if (now - _textEditOpenedAt < 120) return;

            var editingHit = Rectangle.Round(AnnotationBounds(_editingText));
            editingHit.Inflate(6, 6);
            bool onEditingText = editingHit.Contains(p);

            CommitTextEdit(false);
            _suppressTextCreateUntil = now + 260;

            if (onEditingText) return;
        }
        _downConsumed = true;

        _radiusDrag = false;

        // 顶部功能条：它画在最上层，命中也要排在最前。
        // 菜单先判：点菜单项 = 切换截图方式；点菜单外面 = 只收起菜单（不开始框选）。
        if (_bar.Visible && _bar.MenuOpen)
        {
            int mi = _bar.MenuItemAt(p);
            if (mi >= 0)
            {
                CloseBarMenu();
                OnBarMenu((QuickBar.Menu)mi);
                return;
            }
            if (!_bar.Contains(p) && !_bar.ChipContains(p))
            {
                CloseBarMenu();
                return;
            }
        }

        // 收起态：小柄点一下把整条展开
        if (_bar.Visible && _bar.Collapsed)
        {
            if (_bar.ChipContains(p))
            {
                _bar.Collapsed = false;
                Log.Info("[bar] 展开");
                Redraw();
            }
            return;
        }

        // 按在条上的非按钮区域 = 拖动整条（参考图二的六点手柄就是这个用途）。
        if (_bar.Visible && _bar.Contains(p))
        {
            int hit = _bar.HitTest(p);
            if (hit == -1)
            {
                _barDrag = true;
                _barGrab = new Point(p.X - _bar.Bounds.Left, p.Y - _bar.Bounds.Top);
                Log.Info($"[bar] 开始拖动 位置={_bar.Bounds} 抓取点={_barGrab}");
            }
            else   // 外层已保证 Visible && !Collapsed && 点在条内，HitTest 只会返回 -1 或 >=0
            {
                OnBarButton((QuickBar.Btn)hit);
            }
            return;
        }

        // 命中优先级：颜色弹层 > 次级胶囊 > 主胶囊。
        // 三者都画在同一个分层窗口上，全部由这里统一分发。
        if (_popup != null)
        {
            if (_popup.Contains(p))
            {
                _popup.PointerDown(p);
                Redraw();
                return;
            }

            // 点了弹层以外的任何地方（另一个工具、主胶囊、选区、空白处）都要先收起色板。
            // 以前只在"选中颜色"或"收起次级胶囊"时才关，于是"弹着色板去选别的工具"
            // 会把色板一直留在画面上，看着像卡住了。
            bool onSwatch = _flyVisible && _fly is { } f && f.IsSwatchAt(p);
            DismissPopup();
            Log.Info($"[picker] dismiss reason=外部点击 at={p.X},{p.Y}");

            // 再点一次色块 = 收起（不能"关了又开"，观感是点了没反应）
            if (onSwatch)
            {
                Redraw();
                return;
            }
        }
        if (_flyVisible && _fly is { } fly && fly.Contains(p))
        {
            fly.PointerDown(p);
            Redraw();
            return;
        }

        // 胶囊命中（同一个图层，直接坐标命中）：点保存/取消/工具都在这里分发
        if (_pillScreen.Width > 8 && _pillScreen.Contains(p))
        {
            int cell = Ui.PillChrome.HitTest(_pillScreen, new Point(p.X - _pillScreen.Left, p.Y - _pillScreen.Top));
            if (cell >= 0)
            {
                OnPillActionClicked(Ui.PillChrome.ActionAt(cell));
                return;
            }
            return;   // 胶囊空白处：吞掉
        }

        // 选中已有元素（未选工具或文字工具时）：
        //   右下角手柄 → 缩放字号；双击 → 再次就地编辑；单击 → 选中并拖动。
        // 点空白只清空选中、不吞事件，后续仍按原逻辑处理选区拖动/新建文字。
        // 任意工具状态下都先尝试选中已有元素：
        //   手柄 → 缩放；元素体 → 选中并拖动；都没命中 → 继续按当前工具绘制。
        // 这样"用矩形/箭头画完一个元素"后，无需先取消工具就能点选它调整。
        {
            // 手柄：任意已选中元素都支持 8 个控制点缩放（4 角 + 4 边中点）
            // 编辑中不判手柄：空文本/刚创建的元素包围盒极小，8 个点会挤在一起
            if (_editingText == null && _selected != null)
            {
                var sb = Rectangle.Round(AnnotationBounds(_selected));
                if (!sb.IsEmpty && sb.Width >= 12 && sb.Height >= 12)
                {
                    var g = GripAt(sb, p);
                    if (g is not Grip.None and not Grip.Move)
                    {
                        _scalingText = true;
                        _scaleGrip = g;
                        _scaleBounds = AnnotationBounds(_selected);
                        _scaleStartPoint = p;
                        _scaleLastSx = 1f;
                        _scaleLastSy = 1f;
                        _dragging = false;
                        _grip = Grip.None;
                        return;
                    }
                }
            }

            var hitAnn = HitAnnotationAt(p);
            if (hitAnn != null)
            {
                long clickNow = Environment.TickCount64;
                bool doubleClick = ReferenceEquals(hitAnn, _lastClickedAnnotation)
                                   && clickNow - _lastAnnotationClickTick < 420;

                _lastClickedAnnotation = hitAnn;
                _lastAnnotationClickTick = clickNow;

                // 双击只对文字有"再次编辑"语义；其他类型保持选中
                if (doubleClick && hitAnn is Core.TextAnnotation dbl)
                {
                    _selected = dbl;
                    BeginTextInput(new Point((int)dbl.Position.X, (int)dbl.Position.Y), dbl);
                    return;
                }

                _selected = hitAnn;
                _movingAnnotation = true;
                _dragging = false;
                _grip = Grip.None;
                _moveLastPoint = p;
                Redraw();
                return;
            }

            if (_selected != null)
            {
                _selected = null;
                Redraw();
                // 不 return：继续按当前工具/选区逻辑处理这次按下
            }
        }

        // 文字工具：点击选区内空白处 → 就地编辑新建
        if (Tool == Core.AnnotationKind.Text && Selection.Contains(p))
        {
            // 刚刚结束编辑的那一次点击不要立刻又开一个新文字
            if (Environment.TickCount64 < _suppressTextCreateUntil) return;
            BeginTextInput(p);
            return;
        }

        // 已选绘制工具且点在选区内：直接在遮罩层上画，不碰选区
        if (Tool is { } tool && Selection.Contains(p))
        {
            _inkStart = new PointF(p.X, p.Y);
            _active = NewStroke(tool, _inkStart);
            _inkActive = _active != null;
            if (_active != null)
            {
                DropRedo();          // 新笔画让"重做"的历史作废（与常规编辑器语义一致）
                _strokes.Add(_active);
                _inkRevision++;
                Redraw();
                return;
            }
        }

        // 已有选区时：圆角工具条 → 控制点，都要在"清空控件"之前判定
        if (Selection.Width > 8 && Selection.Height > 8)
        {
            if (HandleToolbarClick(p)) return;

            // 边框外的"扩拉线"已取消（需求：中间控制点旁边的线不要了），
            // 拉边直接拖边中点的圆圈。
            _grip = GripAt(Selection, p);   // 8 个把手：四角 + 四边中点
            if (_grip != Grip.None)
            {
                _gripRect = Selection;
                _gripStart = p;
                _dragging = true;
                return;
            }
        }

        HideChrome();     // 真的要重画选区了，收掉胶囊与圆角条

        _start = _current = p;

        if (_mode == CaptureMode.Window)
        {
            UpdateHoverWindow();
            if (_hoverTarget is { } hit)
            {
                Selection = Rectangle.Intersect(hit.Bounds, _virtualBounds);
                Finish();
            }
            return;
        }

        _dragging = true;
        Selection = Rectangle.Empty;

        // 开始新框选：把"悬停整窗高亮"收掉，否则整窗框会和正在拉大的选区框叠在一起
        _hoverTarget = null;
        _hoverWindow = null;
        _hoverTitle = null;

        UpdateMagnifier();
        UpdateCursor(p);
        Redraw();
    }

    private void OnPointerMove(Point p)
    {
        if (_finished || _modalOpen) return;
        if (p == _current) return;
        _current = p;

        // 拖动功能条：整条跟着鼠标走（不碰选区、不碰任何标注）
        if (_barDrag)
        {
            _bar.MoveTo(new Point(p.X - _barGrab.X, p.Y - _barGrab.Y), _virtualBounds);
            UpdateCursor(p);
            RequestRedraw();
            return;
        }

        // 光标停在功能条 / 下拉菜单 / 收起小柄上：只更新条自身的悬停态
        bool onBar = _bar.Visible &&
                     (_bar.Contains(p) || _bar.MenuItemAt(p) >= 0 || _bar.ChipContains(p));
        if (onBar)
        {
            _bar.PointerMove(p);
            _barDrag = false;
            HideMagnifier();
            UpdateCursor(p);
            RequestRedraw();
            return;
        }
        _bar.PointerLeave();

        // 弹层/次级胶囊有自己的悬停与滑块拖动；它们消费事件时不改选区
        if (_popup != null)
        {
            _popup.PointerMove(p);
            if (_popup.Contains(p)) { HideMagnifier(); RequestRedraw(); return; }
            _popup.PointerLeave();
        }
        // 拖调节条时指针几乎必然滑出飞层（它只有一行高）：只要还在拖，
        // 就把移动继续喂给飞层，否则值会停在半路，事件还会继续往下走变成别的操作。
        if (_flyVisible && _fly is { } fly && (fly.Contains(p) || fly.DraggingSlider))
        {
            fly.PointerMove(p);
            HideMagnifier();
            RequestRedraw();
            return;
        }
        if (_flyVisible && _fly != null && _fly.HintText != null) { _fly.PointerLeave(); RequestRedraw(); }

        // 拖动选中的元素（任意类型）：按增量平移几何，边界不夹取
        if (_movingAnnotation && _selected is { } moving)
        {
            int dx = p.X - _moveLastPoint.X;
            int dy = p.Y - _moveLastPoint.Y;
            if (dx != 0 || dy != 0)
            {
                _moveLastPoint = p;
                ShiftBy(moving, dx, dy);
                ClampInkGeometry(moving);
                _inkRevision++;
            }
            UpdateCursor(p);
            RequestRedraw();
            return;
        }

        // 拖 8 个控制点之一：按拖动的边/角调整包围盒，再据此对几何做（可非等比）缩放
        if (_scalingText && _selected is { } scaling)
        {
            var nb = ResizeSelection(_scaleBounds, _scaleStartPoint, p, _scaleGrip);
            // 比例钳制：手柄贴近锚点时比值会爆掉，几何一旦飞到几十万像素，GDI+ 绘制会直接崩
            float sx = Math.Clamp(nb.Width / Math.Max(1f, _scaleBounds.Width), 0.05f, 20f);
            float sy = Math.Clamp(nb.Height / Math.Max(1f, _scaleBounds.Height), 0.05f, 20f);

            // 用增量比例逐步逼近，避免几何被反复整体重算带来的累积误差
            float dx = sx / _scaleLastSx;
            float dy = sy / _scaleLastSy;
            _scaleLastSx = sx;
            _scaleLastSy = sy;

            var anchor = ScaleAnchor(_scaleBounds, _scaleGrip);
            ScaleAnnotation(scaling, anchor.X, anchor.Y, dx, dy);
            ClampInkGeometry(scaling);

            UpdateCursor(p);
            _inkRevision++;
            RequestRedraw();
            return;
        }

        if (_active != null)
        {
            ExtendStroke(_active, _inkStart, p);
            RequestRedraw();
            return;
        }

        if (_radiusDrag && !_radiusSlider.IsEmpty)
        {
            SetRadiusFromX(p.X, _radiusSlider);
            return;
        }

        // 胶囊悬停高亮（同一图层的鼠标反馈）
        if (!_pillScreen.IsEmpty && !_dragging)
        {
            int cell = _pillScreen.Contains(p)
                ? Ui.PillChrome.HitTest(_pillScreen, new Point(p.X - _pillScreen.Left, p.Y - _pillScreen.Top))
                : -1;
            _pillHover = cell;
        }

        if (_dragging && _grip != Grip.None)
        {
            Selection = ResizeBy(_gripRect, _gripStart, p, _grip);

            // 拖控制点/整体平移时，圆角条与胶囊必须跟着选区走。
            // 以前只在"松手"时重排，而且 _grip != None 那条分支根本不重排 ——
            // 于是移动整块脏区时，两个控件都留在原地，像被钉在屏幕上。
            //
            // 也不再按"选区够不够大"决定显不显示：胶囊尺寸固定之后（595×38），
            // 窄选区的胶囊照样放得下，140×70 的门槛只会让用户把框缩小一点就
            // 找不到编辑工具（用户报的 1、2）。
            if (Selection.Width > 0 && Selection.Height > 0) LayoutChrome();
            else HideChrome();
        }
        else if (_dragging)
        {
            Selection = Normalize(_start, _current);
            ApplySnap();
        }
        else
        {
            UpdateHoverWindow(p);
        }

        UpdateMagnifier(p);
        UpdateCursor(p);
        RequestRedraw();
    }

    // ---------------- 光标形态 ----------------

    private Cursor? _cursor;
    private string _cursorName = "default";

    /// <summary>
    /// 按"鼠标下是什么"决定光标：脏区里是移动、控制点上是缩放、控件上是手型、
    /// 其余是十字（截图态默认）。只在形态真的变化时下发，避免每个鼠标消息都设一次。
    /// </summary>
    private void UpdateCursor(Point p)
    {
        var (wanted, name) = ComputeCursor(p);
        if (ReferenceEquals(wanted, _cursor) && name == _cursorName) return;

        _cursor = wanted;
        _cursorName = name;
        Log.Info($"[cursor] {name} at={p.X},{p.Y}");   // 真机脚本据此断言"脏区里是移动光标"
        foreach (var f in _forms) f.DesiredCursor = wanted;
    }

    private (Cursor Cursor, string Name) ComputeCursor(Point p)
    {
        // 选中的元素：8 个控制点上是对应方向的光标，元素体上是移动光标（编辑中不显示）
        if (_editingText == null && _selected is { } sel)
        {
            var sb = Rectangle.Round(AnnotationBounds(sel));
            if (!sb.IsEmpty)
            {
                var g = GripAt(sb, p);
                Cursor? cur = g switch
                {
                    Grip.TL or Grip.BR => Cursors.SizeNWSE,
                    Grip.TR or Grip.BL => Cursors.SizeNESW,
                    Grip.T or Grip.B => Cursors.SizeNS,
                    Grip.L or Grip.R => Cursors.SizeWE,
                    _ => null
                };
                if (cur != null) return (cur, "ink-scale");
            }
            if (sel.HitTest(p))
                return (Cursors.SizeAll, "ink-move");
        }

        // 未编辑（未选工具）时，脏区的 8 个把手按"拖动方向/调整尺寸"显示对应光标：
        //   四边中点 → 水平/垂直调整；四角 → 对角缩放；框内 → 整体移动。
        // 拖拽缩放过程中用已锁定的 _grip，避免把手随鼠标移动后命中漂移。
        if (Tool == null && Selection.Width > 8 && Selection.Height > 8)
        {
            var grip = _dragging && _grip != Grip.None ? _grip : GripAt(Selection, p);
            switch (grip)
            {
                case Grip.Move:
                    return (Cursors.SizeAll, "move");
                case Grip.L:
                case Grip.R:
                    return (Cursors.SizeWE, "resize-we");
                case Grip.T:
                case Grip.B:
                    return (Cursors.SizeNS, "resize-ns");
                case Grip.TL:
                case Grip.BR:
                    return (Cursors.SizeNWSE, "resize-nwse");
                case Grip.TR:
                case Grip.BL:
                    return (Cursors.SizeNESW, "resize-nesw");
            }
        }

        return (Cursors.Default, "arrow");
    }

    /// <summary>
    /// 布置底部控件：胶囊工具栏 + 圆角条 —— 全部画在遮罩层这一个图层上。
    ///
    /// 两条硬约束：
    ///   1) 谁都不能压住选区（脏区里是用户要截的画面，也是文字识别/翻译的目标）；
    ///   2) 圆角条不能在工具胶囊上方 —— 否则点完截图工具的视觉重心变成"两条叠在一起"。
    ///
    /// 所以圆角条的落位顺序是：**选区内侧上方 → 选区左右空白区 → 胶囊下方**，
    /// 贴顶截图（上方没位置）时自然会落到左右的空白区，而不是挤到胶囊上面去。
    /// </summary>
    private void LayoutChrome()
    {
        // 只有"还没有选区"才没有工具。以前这里是 140×70 的门槛 —— 那是胶囊宽度
        // 还随选区缩放的年代留下的：选得太窄，缩小的胶囊挤不下图标。
        // 现在胶囊尺寸固定，再卡这个门槛就变成"把框缩小一点，编辑工具全消失"。
        if (Selection.Width <= 0 || Selection.Height <= 0)
        {
            _pillScreen = Rectangle.Empty;
            RadiusBarScreen = Rectangle.Empty;
            return;
        }

        const int edge = 6;

        // 胶囊尺寸固定（用户明确要求：不随截图大小变化）。
        // 以前 width = min(595, 选区宽-28) 会让窄选区的胶囊跟着缩，
        // 图标、格位中心、点击坐标全部按比例缩放 —— 看着"忽大忽小"。
        int width = Math.Min(PillToolbar.BaseSize.Width, Math.Max(240, _virtualBounds.Width - edge * 2));
        int height = PillToolbar.BaseSize.Height;

        int x = Selection.Left + (Selection.Width - width) / 2;
        x = Math.Clamp(x, _virtualBounds.Left + edge,
            Math.Max(_virtualBounds.Left + edge, _virtualBounds.Right - width - edge));

        // 胶囊：默认选区下方 16px；下方放不下 → 翻到选区上方
        int pillY = Selection.Bottom + 16;
        if (pillY + height > _virtualBounds.Bottom - edge)
        {
            pillY = Selection.Top - height - 12;
            if (pillY < _virtualBounds.Top + edge)
                pillY = Math.Max(_virtualBounds.Top + edge, _virtualBounds.Bottom - height - edge);
        }

        _pillScreen = new Rectangle(x, pillY, width, height);
        RadiusBarScreen = PlaceRadiusBar(edge);
    }

    /// <summary>圆角条尺寸：比参考图（324×24）放大一圈 —— 24px 高时 8pt 字挤成一条，看不清。</summary>
    private const int BarW = 380;
    private const int BarH = 34;

    /// <summary>
    /// 给圆角条找一个"不压选区、不压胶囊"的位置。
    ///
    /// 用户要的锚法（第三轮修正）：**圆角条锚在脏区顶部那一条边上**，往屏幕中心那一侧偏 ——
    ///   脏区靠左（选区中心在屏幕左半）→ 条在脏区右上（贴顶、靠右）；
    ///   脏区靠右 → 条在脏区左上（贴顶、靠左）。
    /// 这样条始终和选区顶边同高、贴着选区的"内侧"边角，而不是跟胶囊竖直居中对齐。
    ///
    /// 只有当顶部这条边真放不下（选区顶贴屏、或两侧角没位置）时，才退到
    /// 左右空白 / 胶囊下方 / 屏幕四角等候选，最后再"重叠面积最小"兜底。
    /// </summary>
    private Rectangle PlaceRadiusBar(int edge)
    {
        var sel = Selection;
        var screen = _virtualBounds;
        int w = Math.Min(BarW, Math.Max(200, screen.Width - edge * 2));
        int h = BarH;

        Rectangle Clamp(Rectangle r) => new(
            Math.Clamp(r.X, screen.Left + edge, Math.Max(screen.Left + edge, screen.Right - r.Width - edge)),
            Math.Clamp(r.Y, screen.Top + edge, Math.Max(screen.Top + edge, screen.Bottom - r.Height - edge)),
            r.Width, r.Height);

        var barVisible = _bar.Visible && !_bar.Collapsed;

        bool Fits(Rectangle r) =>
            r.Left >= screen.Left + edge && r.Right <= screen.Right - edge &&
            r.Top >= screen.Top + edge && r.Bottom <= screen.Bottom - edge &&
            !r.IntersectsWith(sel) && !r.IntersectsWith(_pillScreen) &&
            // 功能条铺开时它的位置是禁区（它随时会被重新画出来）
            !(barVisible && r.IntersectsWith(_bar.Bounds));

        // 脏区靠左还是靠右：以选区中心在屏幕中心的哪一侧为准。
        bool selLeft = sel.Left + sel.Width / 2 < screen.Left + screen.Width / 2;

        // 顶部这条边的高度（贴选区顶、留 10px 间距）。
        int topY = sel.Top - h - 10;

        var candidates = new List<(string Name, Rectangle Rect)>();

        // ---- 首选：锚在脏区顶部、往屏幕中心那一侧偏 ----
        // 脏区靠左 → 条贴在脏区右上（右对齐选区右缘）；脏区靠右 → 条贴在脏区左上（左对齐选区左缘）。
        // 只有当顶部这条边放得下时才作候选（贴屏顶时硬塞会挤进标题栏）。
        if (sel.Top - screen.Top >= h + 24)
        {
            if (selLeft)
            {
                candidates.Add(("top-right", new Rectangle(sel.Right - w, topY, w, h)));
                candidates.Add(("top-left",  new Rectangle(sel.Left, topY, w, h)));
            }
            else
            {
                candidates.Add(("top-left",  new Rectangle(sel.Left, topY, w, h)));
                candidates.Add(("top-right", new Rectangle(sel.Right - w, topY, w, h)));
            }
        }

        // ---- 次级：贴顶放不下时，退到顶部边角外侧 / 左右空白 / 胶囊下方 / 屏幕角 ----
        // 圆角条必须**紧跟脏区（选区）**：横向锚点只用选区的边，不掺胶囊。
        // 之前用 max(sel.Right, pill.Right) —— 选区比胶囊（595）窄时胶囊会探出选区，
        // 锚点一下跳到胶囊外缘，圆角条脱离选区，视觉上就是"脏区低于 600 条停止跟随"。
        // 与胶囊重叠的候选会被 Fits() 里的 !IntersectsWith(_pillScreen) 跳过，不会真压胶囊。
        int rightEdge = sel.Right;
        int leftEdge = sel.Left;

        candidates.AddRange(new[]
        {
            // 顶部这条边放不下（贴屏顶）时，仍尽量靠选区顶部：放在选区顶边那一侧的外侧
            ("corner-right", new Rectangle(rightEdge + 10, sel.Top, w, h)),
            ("corner-left",  new Rectangle(leftEdge - w - 10, sel.Top, w, h)),

            // 左右空白区（与胶囊竖直居中对齐）
            ("right-pill",   new Rectangle(rightEdge + 10, _pillScreen.Top + (_pillScreen.Height - h) / 2, w, h)),
            ("left-pill",    new Rectangle(leftEdge - w - 10, _pillScreen.Top + (_pillScreen.Height - h) / 2, w, h)),

            // 胶囊下方（与前两级同列，像第三行工具）
            ("pill-below",   new Rectangle(_pillScreen.Left, _pillScreen.Bottom + 8, w, h)),

            // 屏幕四角的空白带（选区铺在某一角时，对角那片一定是空的）
            ("screen-tl",    new Rectangle(screen.Left + edge, screen.Top + edge, w, h)),
            ("screen-tr",    new Rectangle(screen.Right - w - edge, screen.Top + edge, w, h)),
            ("screen-bl",    new Rectangle(screen.Left + edge, screen.Bottom - h - edge, w, h)),
            ("screen-br",    new Rectangle(screen.Right - w - edge, screen.Bottom - h - edge, w, h)),
        });

        // 注意：刻意没有"胶囊上方"的候选 —— 圆角条压在工具胶囊头上是两个控件叠成
        // 一坨，用户明确不要（上一轮的需求 3）。

        foreach (var (name, rect) in candidates)
        {
            var r = Clamp(rect);
            if (!Fits(r)) continue;
            return CommitBar(r, name);
        }

        // 兜底：选区几乎占满整块屏幕 —— 选"压在选区和胶囊上最少"的那一个，
        // 而不是无条件回到选区上方（那会被夹到屏幕角上，看着像跑丢了）。
        Rectangle best = Clamp(candidates[0].Rect);
        string bestName = "clamp";
        long bestCost = long.MaxValue;

        foreach (var (name, rect) in candidates)
        {
            var r = Clamp(rect);
            long cost = OverlapArea(r, sel) * 1000L + OverlapArea(r, _pillScreen) * 600L;
            if (barVisible) cost += OverlapArea(r, _bar.Bounds) * 400L;
            if (cost < bestCost)
            {
                bestCost = cost;
                best = r;
                bestName = name + "/clamp";
            }
        }

        return CommitBar(best, bestName);
    }

    private Rectangle CommitBar(Rectangle r, string name)
    {
        Log.Info($"[chrome] 选区={Selection.X},{Selection.Y},{Selection.Width},{Selection.Height} " +
                 $"胶囊={_pillScreen.X},{_pillScreen.Y},{_pillScreen.Width},{_pillScreen.Height} " +
                 $"圆角条={r.X},{r.Y},{r.Width},{r.Height} 策略={name}");
        return r;
    }

    private static long OverlapArea(Rectangle a, Rectangle b)
    {
        if (b.Width <= 0 || b.Height <= 0) return 0;
        var i = Rectangle.Intersect(a, b);
        return i.Width <= 0 || i.Height <= 0 ? 0 : (long)i.Width * i.Height;
    }

    private void HideChrome()
    {
        _pillScreen = Rectangle.Empty;
        RadiusBarScreen = Rectangle.Empty;
        _pillHover = -1;
    }

    // ---------------- 顶部功能条（参考图二） ----------------

    /// <summary>
    /// 功能条什么时候收起（其余时候常显）：
    ///   1) 正在框选或拉伸脏区 —— 它挡着正在操作的画面（需求 9）；
    ///      移动整块脏区时不算，否则一按一松它就闪一下；
    ///   2) 脏区已经框出来了 —— 截图界面进入"出图"阶段，条不该再露脸；
    ///   3) 用户勾了圆圈选择框（收起成小柄）；
    ///   4) 它和工具栏挤在一起。
    /// 只改状态，不自己触发重绘（由 <see cref="Redraw"/> 统一算脏区）。
    /// </summary>
    private void SyncBarVisibility()
    {
        bool selecting = _dragging && _grip != Grip.Move;
        bool hasSelection = Selection.Width > 8 && Selection.Height > 8;
        bool collide = _pillScreen.Width > 0 && _bar.Bounds.IntersectsWith(_pillScreen);
        bool visible = !selecting && !hasSelection && !collide;

        // 收起态仍然"可见"（要留那个小柄），铺开态才真正画整条
        if (_bar.Visible == visible)
        {
            if (!visible) _barDrag = false;
            return;
        }

        _bar.Visible = visible;
        if (!visible)
        {
            _barDrag = false;
            _bar.MenuOpen = false;
        }
    }

    private void OnBarButton(QuickBar.Btn btn)
    {
        switch (btn)
        {
            // 「截图」= 下拉菜单：自由 / 窗口 / 全屏
            case QuickBar.Btn.Capture:
                _bar.MenuOpen = !_bar.MenuOpen;
                _bar.PointerLeave();
                Log.Info($"[bar] 截图菜单 {(_bar.MenuOpen ? "展开" : "收起")} 位置={_bar.MenuBounds}");
                Redraw();
                break;

            case QuickBar.Btn.Record:
                // 录制需要"重新框一次区域"，所以先结束本次截图会话，
                // 由 AppContext 看到 RecordRequested 后接着开录制流程。
                Log.Info("[bar] 录屏 → 结束截图会话并进入录制");
                RecordRequested = true;
                Finish();
                break;

            // 圆圈现在是选择框：点它只把功能条自己收起来（不动光标下的窗口）
            case QuickBar.Btn.HideBar:
                _bar.Collapsed = true;
                _bar.MenuOpen = false;
                _barDrag = false;
                Log.Info("[bar] 选择框勾选 → 隐藏功能条");
                Redraw();
                break;
        }
    }

    private void CloseBarMenu()
    {
        if (!_bar.MenuOpen) return;
        _bar.MenuOpen = false;
        _bar.PointerLeave();
        Redraw();
    }

    /// <summary>功能条下拉菜单：切换截图方式。</summary>
    private void OnBarMenu(QuickBar.Menu item)
    {
        Log.Info($"[bar] 菜单选择 {QuickBar.MenuLabel((int)item)}");
        _bar.CurrentMode = item;

        switch (item)
        {
            case QuickBar.Menu.Region:
                _mode = CaptureMode.Region;
                Selection = Rectangle.Empty;
                HideChrome();
                UpdateMagnifier();
                UpdateCursor(_current);
                Redraw();
                break;

            case QuickBar.Menu.Window:
                _mode = CaptureMode.Window;
                Selection = Rectangle.Empty;
                HideChrome();
                UpdateHoverWindow();
                UpdateCursor(_current);
                Redraw();
                break;

            case QuickBar.Menu.Fullscreen:
                // 整块虚拟桌面 = 脏区，直接出图（含圆角/阴影/保存策略）
                Selection = _virtualBounds;
                Log.Info($"[bar] 全屏截图 选区={Selection}");
                Finish();
                break;
        }
    }

    /// <summary>
    /// 「隐藏当前窗口」的旧实现（把光标下的窗口最小化后重新抓屏）。
    ///
    /// 只靠"遮罩层不画它"是没用的 —— 浮层底下本来就是快照，画面已经包含它了。
    /// 必须最小化之后重新抓屏，用户才能看到窗口后面的内容；
    /// 会话结束时统一还原（见 <see cref="RestoreHiddenWindows"/>），否则用户会以为窗口被关了。
    ///
    /// 现在那个圆圈已改成"收起功能条"的选择框，UI 上没有入口了；
    /// 逻辑本身是对的，保留着以便日后重新绑定或者做成设置项 ——
    /// 直接删掉的话，`_hiddenWindows` 那套还原机制也要一起拆。
    /// </summary>
    private void HideWindowUnderCursor()
    {
        Native.GetCursorPos(out var c);
        var pt = new Point(c.X, c.Y);

        var target = _hoverTarget;
        if (target == null)
        {
            var hwnd = Native.WindowFromPoint(new Native.POINT { X = pt.X, Y = pt.Y });
            var root = hwnd == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(hwnd, Native.GA_ROOT);
            if (root != IntPtr.Zero)
            {
                Native.GetWindowThreadProcessId(root, out var pid);
                if (pid != (uint)Environment.ProcessId && ScreenCapture.TryGetWindowRect(root, out var rect))
                    target = new WindowTarget(root, rect, ScreenCapture.GetWindowTitle(root));
            }
        }

        if (target == null)
        {
            _bar.SetStatus("光标下没有可隐藏的窗口", 1800);
            return;
        }

        Native.ShowWindow(target.Handle, 6);      // SW_MINIMIZE
        _hiddenWindows.Add(target.Handle);
        Log.Info($"[bar] 隐藏窗口 \"{target.Title}\" hwnd=0x{target.Handle.ToInt64():X}");

        WaitComposited(220);                      // 等 DWM 真的把它撤下去
        Recapture();

        var name = target.Title.Length > 16 ? target.Title[..16] + "…" : target.Title;
        _bar.SetStatus("已隐藏：" + name, 2000);
    }

    /// <summary>重新抓一次整块桌面并刷新底图（隐藏窗口之后用）。</summary>
    private void Recapture()
    {
        var desktop = ScreenCapture.CaptureDesktop(_virtualBounds);
        var old = _snapshot;

        _snapshot = desktop.Image;
        _windows = desktop.Windows;
        // 采样器会把整屏像素复制成 byte[]（4K 下约 33 MB）。只在真正需要
        // 放大镜取色时构造；关闭放大镜的会话不该为它付这 33 MB 分配与拷贝。
        _sampler = _settings.ShowMagnifier ? new SnapshotSampler(_snapshot) : null;
        old?.Dispose();

        foreach (var f in _forms)
        {
            f.Snapshot = _snapshot;     // 触发压暗底图重建
            f.Render(null);
        }

        _lastHover = null;
        UpdateHoverWindow();
        UpdateMagnifier();
        Redraw();

        Log.Info($"[bar] 已重新抓屏 快照={_snapshot?.Width}x{_snapshot?.Height} 可选窗口={_windows.Count}");
    }

    /// <summary>还原被「隐藏当前窗口」最小化的窗口。</summary>
    private void RestoreHiddenWindows()
    {
        foreach (var hwnd in _hiddenWindows)
        {
            try
            {
                if (Native.IsWindow(hwnd)) Native.ShowWindow(hwnd, 9);   // SW_RESTORE
            }
            catch (Exception ex)
            {
                Log.Info("[bar] 还原窗口失败: " + ex.Message);
            }
        }
        _hiddenWindows.Clear();
    }

    private void OnPillActionClicked(PillAction action)
    {
        // 文字编辑中点的胶囊动作：
        //   · 「取消」= 退出这次输入（回退），不是放弃整张截图；
        //   · 其它动作（保存/撤销…）先把编辑确认掉，再执行原动作。
        if (_editingText != null)
        {
            if (action is PillAction.Close)
            {
                CommitTextEdit(true);
                return;
            }
            CommitTextEdit(false);
        }

        switch (action)
        {
            case PillAction.Close:
                Selection = Rectangle.Empty;
                _finished = true;
                break;

            // 胶囊上的保存/确认：这一下才是"真正截图"——
            // 收起遮罩 → 实时抓屏 → 圆角 → 直接写文件
            case PillAction.Confirm:
            case PillAction.Save:
                SaveRequested = true;
                Finish();
                break;

            // 撤销：把最后一笔移进"回收站"，重做能取回来
            case PillAction.Undo:
                if (_strokes.Count > 0)
                {
                    var last = _strokes[^1];
                    _strokes.RemoveAt(_strokes.Count - 1);
                    _redo.Add(last);
                    // 撤销的对象可能正处于选中态：不清掉会留下幽灵选框，
                    // 且后续拖动手柄/改样式会作用到已不在画面上的对象（2026-12-09 H4）。
                    if (ReferenceEquals(_selected, last)) _selected = null;
                    if (ReferenceEquals(_editingText, last)) CommitTextEdit(true);
                    _inkRevision++;
                }
                Redraw();
                break;

            // 重做：取回最近一次被撤销的笔画
            case PillAction.Redo:
                if (_redo.Count > 0)
                {
                    var back = _redo[^1];
                    _redo.RemoveAt(_redo.Count - 1);
                    _strokes.Add(back);
                    _inkRevision++;
                }
                Redraw();
                break;

            // 钉在桌面：出图后直接钉出
            case PillAction.Pin:
                PinRequested = true;
                Finish();
                break;

            // 分享：出图后弹分享菜单
            case PillAction.Share:
                ShareRequested = true;
                Finish();
                break;

            // 识图 / 翻译：**留在截图界面里**跑 OCR。
            // 没有文字就只贴一条标签（不再弹空面板），翻译成功则把译文写回画面。
            case PillAction.Ocr:
                StartTextTask(translate: false);
                break;

            case PillAction.Translate:
                StartTextTask(translate: true);
                break;

            // 绘制类工具：就地切换 + 弹出次级胶囊，**不离开截图界面**
            default:
                ToggleFlyout(action);
                break;
        }
    }

    /// <summary>控制点命中半径（屏幕上好点，比视觉稍大）。</summary>
    private const int GripHit = 9;

    /// <summary>清空重做历史，并释放被丢弃笔画缓存的字体/中间位图。</summary>
    private void DropRedo()
    {
        foreach (var a in _redo) a.ReleaseCachedResources();
        _redo.Clear();
    }

    /// <summary>
    /// 等窗口变化被合成到屏幕。
    ///
    /// 原先固定 `PumpMessages(140/220)` 硬等，每次出图都要付满这段时间。
    /// `DwmFlush` 阻塞到下一次合成（约 1 帧）即返回，
    /// 只有 DWM 不可用（远程桌面 / 经典主题返回错误码）时才退回定时等待。
    /// </summary>
    private static void WaitComposited(int fallbackMs)
    {
        Application.DoEvents();

        if (Native.DwmFlush() == 0)
        {
            // 合成已完成；再泵一次消息，把窗口销毁等收尾消息处理掉
            Application.DoEvents();
            return;
        }

        var until = Environment.TickCount64 + fallbackMs;
        while (Environment.TickCount64 < until)
        {
            Application.DoEvents();
            System.Threading.Thread.Sleep(8);
        }
    }

    /// <summary>把标注按偏移平移到图片坐标。</summary>
    private static void ShiftBy(Core.Annotation a, float dx, float dy)
    {
        switch (a)
        {
            case Core.RectAnnotation r: r.Rect = Offset(r.Rect, dx, dy); break;
            case Core.EllipseAnnotation e: e.Rect = Offset(e.Rect, dx, dy); break;
            case Core.MosaicAnnotation m: m.Rect = Offset(m.Rect, dx, dy); break;
            case Core.BlurAnnotation b: b.Rect = Offset(b.Rect, dx, dy); break;
            case Core.LineAnnotation l: l.Start = new PointF(l.Start.X + dx, l.Start.Y + dy); l.End = new PointF(l.End.X + dx, l.End.Y + dy); break;
            case Core.ArrowAnnotation ar: ar.Start = new PointF(ar.Start.X + dx, ar.Start.Y + dy); ar.End = new PointF(ar.End.X + dx, ar.End.Y + dy); break;
            case Core.PenAnnotation p:
                for (int i = 0; i < p.Points.Count; i++) p.Points[i] = new PointF(p.Points[i].X + dx, p.Points[i].Y + dy);
                break;
            case Core.TextAnnotation t: t.Position = new PointF(t.Position.X + dx, t.Position.Y + dy); break;
            case Core.NumberAnnotation n: n.Position = new PointF(n.Position.X + dx, n.Position.Y + dy); break;

            // 译文原位替换：行框与"覆盖补丁"必须一起平移，否则背景还原会错位
            case Core.TranslationAnnotation tr:
                tr.Rect = Offset(tr.Rect, dx, dy);
                if (tr.SamplePatch.Width > 0 && tr.SamplePatch.Height > 0)
                    tr.SamplePatch = new Rectangle(
                        (int)Math.Round(tr.SamplePatch.X + dx),
                        (int)Math.Round(tr.SamplePatch.Y + dy),
                        tr.SamplePatch.Width, tr.SamplePatch.Height);
                break;
        }
    }

    private static RectangleF Offset(RectangleF r, float dx, float dy) => new(r.X + dx, r.Y + dy, r.Width, r.Height);

    /// <summary>保存瞬间从活屏抓取选区；失败返回 null。</summary>
    private static Bitmap? GrabLive(Rectangle screenRect)
    {
        Bitmap? bmp = null;
        try
        {
            bmp = new Bitmap(screenRect.Width, screenRect.Height, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(screenRect.Left, screenRect.Top, 0, 0, bmp.Size, CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch (Exception ex)
        {
            bmp?.Dispose();   // 锁屏/RDP 切换导致抓屏失败时不能留下大位图
            Log.Info("[overlay] 实时抓屏失败，退回快照: " + ex.Message);
            return null;
        }
    }

    /// <summary>从会话快照里裁出选区（兜底路径）。</summary>
    private Bitmap CropSnapshot(Rectangle clipped)
    {
        var bmp = new Bitmap(clipped.Width, clipped.Height, PixelFormat.Format32bppArgb);
        if (_snapshot == null) return bmp;

        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(_snapshot,
            new Rectangle(0, 0, clipped.Width, clipped.Height),
            new Rectangle(clipped.Left - _virtualBounds.Left, clipped.Top - _virtualBounds.Top,
                          clipped.Width, clipped.Height),
            GraphicsUnit.Pixel);
        return bmp;
    }

    /// <summary>把位图裁成圆角（抗锯齿 + 羽化），四角留透明。</summary>
    private static Bitmap ApplyRadius(Bitmap src, int radius) => Core.ImageRounder.Round(src, radius);


    /// <summary>选区八处控制点（四角 + 四边中点），屏幕坐标。</summary>
    public static IEnumerable<Point> GripPoints(Rectangle r)
    {
        int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
        yield return new Point(r.Left, r.Top);
        yield return new Point(cx, r.Top);
        yield return new Point(r.Right, r.Top);
        yield return new Point(r.Right, cy);
        yield return new Point(r.Right, r.Bottom);
        yield return new Point(cx, r.Bottom);
        yield return new Point(r.Left, r.Bottom);
        yield return new Point(r.Left, cy);
    }

    /// <summary>命中了哪个控制点（优先角落，其次边中点，最后整体平移）。</summary>
    public static Grip GripAt(Rectangle r, Point p)
    {
        bool Near(Point q) => Math.Abs(p.X - q.X) <= GripHit && Math.Abs(p.Y - q.Y) <= GripHit;

        int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;

        if (Near(new Point(r.Left, r.Top))) return Grip.TL;
        if (Near(new Point(r.Right, r.Top))) return Grip.TR;
        if (Near(new Point(r.Left, r.Bottom))) return Grip.BL;
        if (Near(new Point(r.Right, r.Bottom))) return Grip.BR;
        if (Near(new Point(cx, r.Top))) return Grip.T;
        if (Near(new Point(cx, r.Bottom))) return Grip.B;
        if (Near(new Point(r.Left, cy))) return Grip.L;
        if (Near(new Point(r.Right, cy))) return Grip.R;

        return r.Contains(p) ? Grip.Move : Grip.None;
    }

    private PointF _inkStart;

    /// <summary>建立一笔新标注（用 Annotation 类族，完整支持全部类型）。</summary>
    private Core.Annotation? NewStroke(Core.AnnotationKind tool, PointF p)
    {
        // 形状、箭头、画笔各有独立默认粗细，互不影响
        float width = tool switch
        {
            Core.AnnotationKind.Arrow => _arrowWidth,
            Core.AnnotationKind.Rectangle or Core.AnnotationKind.Ellipse or Core.AnnotationKind.Line => _shapeWidth,
            _ => _inkWidth
        };

        var draft = Ui.OverlayInk.New(tool, _inkColor, width, _inkFill, _snapshot);
        if (draft == null) return null;

        switch (draft)
        {
            case Core.PenAnnotation pen: pen.Points.Add(p); break;
            case Core.NumberAnnotation num:
                num.Position = p;
                num.Index = _strokes.Count(x => x is Core.NumberAnnotation) + 1;
                // 序号大小跟随"大小"滑杆（以字号为基准），否则滑杆对序号完全无效
                num.Radius = Math.Clamp(_inkFontSize * NumberRadiusPerFont, 6f, 120f);
                break;
            case Core.TextAnnotation txt: txt.Position = p; txt.FontSize = _inkFontSize; break;
            case Core.MosaicAnnotation mosaic: mosaic.SourceOrigin = _virtualBounds.Location; break;
            case Core.BlurAnnotation blur: blur.SourceOrigin = _virtualBounds.Location; break;
        }
        return draft;
    }

    private static void ExtendStroke(Core.Annotation draft, PointF start, PointF p)
    {
        Ui.OverlayInk.Extend(draft, start, p);
    }

    /// <summary>按抓取点拖动后的新选区（夹在虚拟桌面内，最小 24×24）。</summary>
    private Rectangle ResizeBy(Rectangle start, Point from, Point to, Grip grip)
    {
        int dx = to.X - from.X, dy = to.Y - from.Y;
        int l = start.Left, t = start.Top, rr = start.Right, b = start.Bottom;

        switch (grip)
        {
            case Grip.L: l += dx; break;
            case Grip.R: rr += dx; break;
            case Grip.T: t += dy; break;
            case Grip.B: b += dy; break;
            case Grip.TL: l += dx; t += dy; break;
            case Grip.TR: rr += dx; t += dy; break;
            case Grip.BL: l += dx; b += dy; break;
            case Grip.BR: rr += dx; b += dy; break;
            case Grip.Move:
                int w = start.Width, h = start.Height;
                l = Math.Clamp(start.Left + dx, _virtualBounds.Left, _virtualBounds.Right - w);
                t = Math.Clamp(start.Top + dy, _virtualBounds.Top, _virtualBounds.Bottom - h);
                return new Rectangle(l, t, w, h);
        }

        l = Math.Clamp(l, _virtualBounds.Left, _virtualBounds.Right - 24);
        rr = Math.Clamp(rr, l + 24, _virtualBounds.Right);
        t = Math.Clamp(t, _virtualBounds.Top, _virtualBounds.Bottom - 24);
        b = Math.Clamp(b, t + 24, _virtualBounds.Bottom);

        Radius = Math.Min(Radius, Math.Min(rr - l, b - t) / 2);
        return Rectangle.FromLTRB(l, t, rr, b);
    }
    /// <summary>
    /// 文字标注：就地编辑。
    ///
    /// 画布负责绘制文字与光标，另有一个**完全不可见**的小窗口只接收键盘/输入法，
    /// 因此既没有底色块，也不会挡住画布操作；窗口非模态，点画布任意位置即可结束编辑。
    /// <paramref name="existing"/> 为空表示新建；非空表示修改已有文字。
    /// </summary>
    private void BeginTextInput(Point p, Core.TextAnnotation? existing = null)
    {
        if (_editingText != null || _forms.Count == 0) return;

        _dragging = false;
        _grip = Grip.None;
        _radiusDrag = false;
        _inkActive = false;
        _active = null;
        // 不要在这里复位 _downConsumed：本方法由同一次按下触发，而 16ms 轮询通道
        // 见到 false 会在 120ms 宽限期后重复投递 Down，把刚打开的编辑器立即确认掉。
        // 消费标记只由 OnPointerUp / Run 复位。
        _movingAnnotation = false;
        _scalingText = false;

        Core.TextAnnotation ann;
        if (existing != null)
        {
            ann = existing;
            _editingIsNew = false;
            _editingOriginal = existing.Text;
        }
        else
        {
            // 新建时先落到画布上（空文本），这样输入过程就能实时预览
            ann = new Core.TextAnnotation
            {
                Kind = Core.AnnotationKind.Text,
                Position = new PointF(p.X, p.Y),
                Text = string.Empty,
                Stroke = _inkColor,
                FontSize = _inkFontSize
            };
            DropRedo();
            _strokes.Add(ann);
            _inkRevision++;
            _editingIsNew = true;
            _editingOriginal = string.Empty;
        }

        _editingText = ann;
        _selected = ann;

        var form = _forms[0];
        try
        {
            form.BeginInvoke(new Action(() => OpenTextEditor(ann)));
        }
        catch (Exception ex)
        {
            Log.Info("[overlay] 文字编辑入口投递失败: " + ex.Message);
            _editingText = null;
            if (_editingIsNew) { _strokes.Remove(ann); _selected = null; }
        }

        // 本方法运行在钩子回调栈上：只投递重绘，不做整窗渲染
        RequestRedraw();
    }

    /// <summary>创建不可见的输入窗口并开始接收键盘（在浮层消息队列里执行）。</summary>
    private void OpenTextEditor(Core.TextAnnotation ann)
    {
        if (!ReferenceEquals(_editingText, ann)) return;

        try
        {
            // 复用同一个输入窗：反复 new/Dispose 会让输入法上下文被反复销毁重建，
            // 在"点开—取消—再点开"的快节奏下会触发非托管崩溃。
            var input = _textEditForm ??= CreateTextEditor();

            _textHideTicket++;   // 作废上一轮排队的隐藏请求

            // 先换回调再 Reset：Reset 里 _box.Text = initial 会同步触发 TextEdited，
            // 顺序颠倒时执行的是上一轮的闭包（2026-12-09 M22）。
            input.SetHandlers(
                text =>
                {
                    if (!ReferenceEquals(_editingText, ann)) return;
                    ann.Text = text;

                    // 不递增 _inkRevision：每敲一个字符就重建"已提交笔画"的位图缓存
                    // 会让输入明显发滞。编辑中的文字作为 ActiveInk 单独绘制，
                    // 缓存内容保持不变，只有它自己的新旧区域需要重绘。
                    RequestRedraw();
                },
                () => CommitTextEdit(false),
                () => CommitTextEdit(true));

            // 回调已换新，此时赋值不会误触上一轮编辑的闭包
            input.Reset(new Point((int)ann.Position.X, (int)ann.Position.Y), ann.FontSize, ann.Text);

            _textEditOpenedAt = Environment.TickCount64;
            input.BeginInput();
            StartCursorBlink();
            Log.Info($"[text] 就地编辑开始 pos={ann.Position} 新建={_editingIsNew}");
        }
        catch (Exception ex)
        {
            Log.Info("[overlay] 文字编辑入口失败: " + ex.Message);
            CommitTextEdit(true);
        }
    }

    /// <summary>整场会话复用同一个输入窗；关闭时只清引用，不提交（提交只由明确的用户动作驱动）。</summary>
    private TextInputForm CreateTextEditor()
    {
        var input = new TextInputForm();
        input.FormClosed += (_, _) =>
        {
            // 外部关闭窗口时只断开引用，不动编辑状态：
            // 以前这里会自动提交，导致"窗口刚显示就被判定为空确认"的状态抖动。
            if (ReferenceEquals(_textEditForm, input)) _textEditForm = null;
        };
        return input;
    }

    /// <summary>编辑光标呼吸：50ms 一帧、1.2 秒一个周期（余弦平滑，无跳变）。</summary>
    private void StartCursorBlink()
    {
        if (_cursorBlinkTimer == null)
        {
            _cursorBlinkTimer = new System.Windows.Forms.Timer { Interval = 50 };
            _cursorBlinkTimer.Tick += (_, _) =>
            {
                if (_editingText == null) { _cursorBlinkTimer?.Stop(); return; }
                double t = Environment.TickCount64 % 1200 / 1200.0;
                _editingCursorPhase = (float)((1 - Math.Cos(t * Math.PI * 2)) / 2);
                RequestRedraw();
            };
        }

        _editingCursorPhase = 1f;
        _cursorBlinkTimer.Start();
    }

    private void StopCursorBlink()
    {
        _cursorBlinkTimer?.Stop();
        _editingCursorPhase = 1f;
    }

    /// <summary>结束文字编辑：cancel=true 撤销本次输入，否则确认。</summary>
    private void CommitTextEdit(bool cancel)
    {
        var ann = _editingText;
        if (ann == null) return;

        StopCursorBlink();

        var input = _textEditForm;
        _editingText = null;
        _textEditOpenedAt = 0;

        try
        {
            // 只隐藏，不销毁：保留输入法上下文供下次复用。
            // 且必须投递到消息队列再隐藏——本方法可能运行在全局低级鼠标钩子
            // 回调栈上（点击画布结束编辑），在那里改窗口可见性会拖长钩子回调，
            // 严重时被系统摘链或引发 IME 状态不一致。
            if (input != null)
            {
                int ticket = ++_textHideTicket;
                var owner = _forms.Count > 0 ? _forms[0] : null;
                if (owner != null)
                    owner.BeginInvoke(new Action(() =>
                    {
                        if (ticket != _textHideTicket) return;   // 期间已重新开始编辑，放弃这次隐藏
                        try { input.Hide(); } catch { }
                    }));
                else
                    input.Hide();
            }
        }
        catch
        {
            // 隐藏失败不影响状态收尾
        }

        bool isNew = _editingIsNew;
        string original = _editingOriginal;
        _editingIsNew = false;
        _editingOriginal = string.Empty;

        if (cancel)
        {
            if (isNew)
            {
                _strokes.Remove(ann);
                ann.ReleaseCachedResources();
                if (ReferenceEquals(_selected, ann)) _selected = null;
            }
            else
            {
                ann.Text = original;
            }
        }
        else if (isNew && string.IsNullOrEmpty(ann.Text))
        {
            // 没输入任何内容就确认：不留下空元素（同时释放它已缓存的字体，避免泄漏）
            _strokes.Remove(ann);
            ann.ReleaseCachedResources();
            if (ReferenceEquals(_selected, ann)) _selected = null;
        }
        else
        {
            _selected = ann;
        }

        _inkRevision++;
        // 同上：可能处在钩子回调栈（点画布结束编辑），交给消息泵合成一帧
        RequestRedraw();
        Log.Info($"[text] 就地编辑结束 cancel={cancel} 长度={ann.Text.Length}");
    }

    /// <summary>切到某标注工具（同步更新次级胶囊高亮）。</summary>
    private void SetTool(Core.AnnotationKind kind)
    {
        Tool = kind;
        // 不清除 _selected：用户选中对象后打开工具弹层多半是为了改颜色/粗细，
        // 清掉选中会让这些调整落到"下一个元素"的默认值上。
        // 真正要画新元素时，按下空白处会在命中失败的分支里自动取消选中。
        Log.Info($"[tool] active={kind}");   // 真机脚本据此断言"点了哪个工具"
        // 本方法可能运行在 WH_MOUSE_LL 回调栈上（点胶囊工具格），只投递不渲染。
        RequestRedraw();
    }

    /// <summary>弹出/收起次级胶囊（ToolFlyout）。</summary>
    private void ToggleFlyout(PillAction owner)
    {
        if (_flyVisible && _flyOwner == owner)
        {
            HideFlyout();
            return;
        }

        _flyVisible = true;
        _flyOwner = owner;
        var kind = PillActionToKind(owner) ?? Core.AnnotationKind.Rectangle;
        SetTool(kind);

        _fly ??= CreateFlyout();

        // 文字/序号弹层显示"当前生效的大小"：已选中元素时按其自身尺寸反推，
        // 否则滑杆会停在旧默认值上，用户一拖就跳变。
        int textSize = (int)Math.Round(
            _selected is Core.NumberAnnotation selNum ? selNum.Radius / NumberRadiusPerFont
            : _selected is Core.TextAnnotation selTxt ? selTxt.FontSize
            : _inkFontSize);

        switch (owner)
        {
            case PillAction.Shape:
                _fly.Configure(
                    new[]
                    {
                        new ToolFlyout.ToolButton(Core.AnnotationKind.Rectangle, IconKind.Rectangle),
                        new ToolFlyout.ToolButton(Core.AnnotationKind.Ellipse, IconKind.Ellipse),
                        new ToolFlyout.ToolButton(Core.AnnotationKind.Line, IconKind.Line),
                    },
                    kind, showFill: true, _inkFill,
                    "粗细", 1, 24, (int)Math.Round(_shapeWidth), _inkColor);
                break;

            case PillAction.Arrow:
                _fly.Configure(null, kind, false, false,
                    "粗细", 1, 24, (int)Math.Round(_arrowWidth), _inkColor);
                break;

            case PillAction.Pen:
                _fly.Configure(null, kind, false, false,
                    "粗细", 1, 24, (int)Math.Round(_inkWidth), _inkColor);
                break;

            case PillAction.Text:
                _fly.Configure(
                    new[]
                    {
                        new ToolFlyout.ToolButton(Core.AnnotationKind.Text, IconKind.Text),
                        new ToolFlyout.ToolButton(Core.AnnotationKind.Number, IconKind.Number),
                    },
                    kind, false, false,
                    "大小", 12, 72, Math.Clamp(textSize, 12, 72), _inkColor);
                break;

            case PillAction.Stipple:
                _fly.Configure(
                    new[]
                    {
                        new ToolFlyout.ToolButton(Core.AnnotationKind.Mosaic, IconKind.Mosaic),
                        new ToolFlyout.ToolButton(Core.AnnotationKind.Blur, IconKind.Blur),
                    },
                    kind, false, false,
                    "粗细", 1, 24, (int)Math.Round(_inkWidth), _inkColor);
                break;

            default:
                HideFlyout();
                return;
        }

        // 次级胶囊定位：头部与主胶囊左边缘对齐，宽度**固定**（需求 10：
        // 胶囊不随截图大小变化）。以前取"主胶囊一半"，主胶囊一变宽窄它就跟着抖。
        int flyW = Math.Max(FlyoutWidth, _fly.MinimumWidth);
        flyW = Math.Min(flyW, Math.Max(240, _virtualBounds.Width - 16));
        var flySize = new Size(flyW, PillToolbar.BaseSize.Height);
        const int gap = 8;

        int x = _pillScreen.Left;
        x = Math.Clamp(x, _virtualBounds.Left + 8,
            Math.Max(_virtualBounds.Left + 8, _virtualBounds.Right - flySize.Width - 8));

        int yBelow = _pillScreen.Bottom + gap;
        int y = yBelow + flySize.Height <= _virtualBounds.Bottom - 6
            ? yBelow
            : Math.Max(_virtualBounds.Top + 6, _pillScreen.Top - flySize.Height - gap);

        _fly.Place(new Point(x, y), flySize);
        Redraw();
    }

    private void HideFlyout()
    {
        if (!_flyVisible) return;
        _flyVisible = false;
        _fly?.PointerLeave();
        DismissPopup();
        Redraw();
    }

    /// <summary>
    /// 样式变更同时作用于"已选中元素"。
    ///
    /// 之前这些回调只改 `_inkColor/_inkWidth` 等默认值，效果仅体现在"下一个"新元素上，
    /// 于是画完再选中去改颜色/粗细/填充完全没有反应 —— 这正是"编辑完成后无法再修改"的根因。
    /// </summary>
    private void ApplyStyleChange(Color? color = null, float? width = null,
                                  float? shapeWidth = null, float? arrowWidth = null,
                                  float? fontSize = null, bool? filled = null)
    {
        if (color is { } c)
        {
            _inkColor = c;
            if (_selected != null) _selected.Stroke = c;
        }

        if (width is { } w)
        {
            _inkWidth = w;
            if (_selected is Core.PenAnnotation or Core.MosaicAnnotation or Core.BlurAnnotation)
                _selected.StrokeWidth = w;
        }

        if (shapeWidth is { } sw)
        {
            _shapeWidth = sw;
            if (_selected is Core.RectAnnotation or Core.EllipseAnnotation or Core.LineAnnotation)
                _selected.StrokeWidth = sw;
        }

        if (arrowWidth is { } aw)
        {
            _arrowWidth = aw;
            if (_selected is Core.ArrowAnnotation) _selected.StrokeWidth = aw;
        }

        if (fontSize is { } fs)
        {
            _inkFontSize = fs;
            switch (_selected)
            {
                case Core.TextAnnotation t: t.FontSize = fs; break;
                // 序号的大小由 Radius 决定，与字号无关；这里必须换算，
                // 否则文字工具弹层里的"大小"滑杆对序号完全无效。
                case Core.NumberAnnotation n:
                    n.Radius = Math.Clamp(fs * NumberRadiusPerFont, 6f, 120f);
                    break;
            }
        }

        if (filled is { } f)
        {
            _inkFill = f;
            switch (_selected)
            {
                case Core.RectAnnotation r: r.Filled = f; break;
                case Core.EllipseAnnotation e: e.Filled = f; break;
            }
        }

        if (_selected != null) _inkRevision++;
        // 滑杆拖动同样来自钩子回调栈：同步整帧渲染会把回调拖长，改为合帧投递。
        RequestRedraw();
    }

    /// <summary>次级胶囊宽度：固定值（不随选区/主胶囊缩放）。</summary>
    private const int FlyoutWidth = 300;

    private ToolFlyout CreateFlyout()
    {
        var fly = new ToolFlyout();
        fly.ToolPicked += kind => SetTool(kind);
        fly.SliderChanged += v =>
        {
            switch (_flyOwner)
            {
                case PillAction.Text: ApplyStyleChange(fontSize: v); break;
                case PillAction.Shape: ApplyStyleChange(shapeWidth: v); break;
                case PillAction.Arrow: ApplyStyleChange(arrowWidth: v); break;
                default: ApplyStyleChange(width: v); break;
            }
        };
        fly.FillToggled += filled => ApplyStyleChange(filled: filled);
        fly.SwatchClicked += ShowColorPicker;
        fly.Changed += OnChromeChanged;
        return fly;
    }

    private void ShowColorPicker()
    {
        DismissPopup();

        // 高度固定（与主胶囊一致）：色板卡片不会比旁边的次级胶囊高出一截
        var avoid = _flyVisible && _fly != null ? _fly.Bounds : _pillScreen;
        int capsuleH = PillToolbar.BaseSize.Height;

        _popup = new ColorPickerChrome(_inkColor, c =>
        {
            _fly?.SetSwatch(c);
            ApplyStyleChange(color: c);   // 已选中元素同步改色
            DismissPopup();
        }, capsuleH);
        _popup.Changed += OnChromeChanged;
        _popup.CustomColorRequested += ShowCustomColorDialog;

        var screen = _virtualBounds;
        Log.Info($"[picker] anchor={avoid.Right + 8},{avoid.Top} " +
                 $"fly={(_flyVisible && _fly != null ? _fly.Bounds.ToString() : "无")} " +
                 $"virtual={screen.X},{screen.Y},{screen.Width},{screen.Height}");

        // 优先落在次级胶囊下方、与主胶囊同一列起点对齐（三级控件同列）
        _popup.Place(avoid, screen, _pillScreen, _pillScreen.IsEmpty ? int.MinValue : _pillScreen.Left);
        Redraw();
    }

    private void ShowCustomColorDialog()
    {
        // 这里正处在全局低级鼠标钩子的回调里。直接 ShowDialog 会开一个嵌套消息泵，
        // 钩子在同一线程重入 —— 取色框上的每次点击都会被浮层当成选区操作。
        // 真机表现（ocrgui picker）：点"自定义…"后在取色框里点一下，
        // 选区被改成鼠标下那个窗口的尺寸，截图会话直接结束。
        // 所以先把输入封掉，再把弹窗投递到浮层消息队列，等本轮回调返回后再弹。
        var owner = _forms.FirstOrDefault();
        if (owner == null || _modalOpen) return;

        _modalOpen = true;
        _dragging = false;
        _grip = Grip.None;
        _radiusDrag = false;
        _inkActive = false;
        _active = null;
        _downConsumed = false;

        try
        {
            owner.BeginInvoke(new Action(() => RunCustomColorDialog(owner)));
        }
        catch (Exception ex)
        {
            Log.Info("[overlay] 自定义颜色框投递失败: " + ex.Message);
            _modalOpen = false;
        }
    }

    private void RunCustomColorDialog(Form owner)
    {
        try
        {
            using var dlg = new ColorDialog
            {
                FullOpen = true,
                Color = _inkColor,
                AnyColor = true
            };
            // 必须以浮层为所有者：否则模态框会落在全屏置顶浮层下面看不见。
            if (dlg.ShowDialog(owner) == DialogResult.OK)
            {
                _fly?.SetSwatch(dlg.Color);
                ApplyStyleChange(color: dlg.Color);   // 已选中元素同步改色
                DismissPopup();
                Log.Info($"[picker] 自定义颜色确认 #{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}");
            }
            else
            {
                Log.Info("[picker] 自定义颜色取消");
            }
            Redraw();
        }
        catch (Exception ex)
        {
            Log.Info("[overlay] 自定义颜色框失败: " + ex.Message);
        }
        finally
        {
            // 模态期间积压的鼠标事件全部丢弃；用当前光标位置重置基准，
            // 并把"上一次按下"的时间戳推到当下，避免关框那一下的残留被当成新一次拖拽起点。
            Native.GetCursorPos(out var c);
            _current = new Point(c.X, c.Y);
            _lastDownTick = Environment.TickCount64;
            _modalOpen = false;
        }
    }

    private void DismissPopup()
    {
        if (_popup == null) return;
        _popup.Changed -= OnChromeChanged;
        _popup.CustomColorRequested -= ShowCustomColorDialog;
        _popup = null;
        Redraw();
    }

    // ---------------- 识图 / 翻译（在截图界面内完成） ----------------
    //
    // 两个格位以前都是"先结束会话 → 出图 → 弹结果面板，再识别/翻译"：
    //   · 面板没有 owner、Manual 又没设坐标，直接落在**屏幕左上角**；
    //   · 截图里没有文字时，还会弹一个写着「未识别到文字」的空面板；
    //   · 翻译永远只把译文塞进面板，图上一个字都没变。
    // 现在改成在会话内跑 OCR，两个格位走**同一条写回路径**：
    //   · 没有文字 → 不弹任何窗口，只在对应格位上贴一条提示标签；
    //   · 识图成功 → 原文被采样背景填掉，按原字号重写识别结果，并复制到剪贴板；
    //   · 翻译成功 → 同一条路径，写入译文；
    //   两者都不结束会话，照常保存/钉/分享。

    /// <summary>OCR/翻译任务进行中（防止连点重复起任务）。</summary>
    private bool _textBusy;

    /// <summary>贴在某个胶囊格位上的状态标签（识别中/未识别到文字/已翻译…）。</summary>
    private string? _statusText;
    private PillAction _statusOwner = PillAction.None;
    private long _statusUntil;

    private System.Windows.Forms.Timer? _statusTimer;

    private void SetPillStatus(PillAction owner, string text, int holdMs)
    {
        _statusOwner = owner;
        _statusText = text;
        _statusUntil = Environment.TickCount64 + Math.Max(400, holdMs);

        if (_statusTimer == null)
        {
            _statusTimer = new System.Windows.Forms.Timer { Interval = 200 };
            _statusTimer.Tick += (_, _) =>
            {
                if (_statusText == null) { _statusTimer?.Stop(); return; }
                if (Environment.TickCount64 >= _statusUntil) ClearPillStatus();
            };
        }

        _statusTimer.Stop();
        _statusTimer.Start();
        Redraw();
    }

    private void ClearPillStatus()
    {
        _statusTimer?.Stop();
        if (_statusText == null) return;
        _statusText = null;
        _statusOwner = PillAction.None;
        Redraw();
    }

    /// <summary>把回调投递回浮层线程（OCR 在后台跑，结果必须回到 UI 线程改状态）。</summary>
    private void PostToOverlay(Action action)
    {
        var owner = _forms.FirstOrDefault();
        if (owner == null || _finished) return;
        try
        {
            if (owner.IsHandleCreated && !owner.IsDisposed) owner.BeginInvoke(action);
        }
        catch (Exception ex)
        {
            Log.Info("[text] 结果投递失败（会话可能已关闭）: " + ex.Message);
        }
    }

    /// <summary>模态面板关闭后，把浮层输入状态恢复到干净基准。</summary>
    private void ResetAfterModal()
    {
        Native.GetCursorPos(out var c);
        _current = new Point(c.X, c.Y);
        _lastDownTick = Environment.TickCount64;
        _dragging = false;
        _grip = Grip.None;
        _radiusDrag = false;
        _inkActive = false;
        _active = null;
        _downConsumed = false;
        _modalOpen = false;
        _movingAnnotation = false;
        _scalingText = false;
    }

    private void StartTextTask(bool translate)
    {
        if (_textBusy) return;

        var clipped = Rectangle.Intersect(Selection, _virtualBounds);
        if (clipped.Width < 8 || clipped.Height < 8 || _snapshot == null)
        {
            SetPillStatus(translate ? PillAction.Translate : PillAction.Ocr, "选区太小", 2200);
            return;
        }

        _textBusy = true;
        SetPillStatus(translate ? PillAction.Translate : PillAction.Ocr,
            translate ? "翻译中…" : "识别中…", 120000);

        Bitmap crop;
        try
        {
            // 识别用会话快照裁出的选区图（画面与最终出图一致，且不含遮罩/胶囊）
            crop = CropSnapshot(clipped);
        }
        catch (Exception ex)
        {
            _textBusy = false;
            Log.Info("[text] 裁剪选区失败: " + ex.Message);
            SetPillStatus(translate ? PillAction.Translate : PillAction.Ocr, "识别失败", 2600);
            return;
        }

        var settings = _settings;
        Log.Info($"[text] 开始{(translate ? "翻译" : "识别")} 选区={clipped}");

        _ = Task.Run(async () =>
        {
            IReadOnlyList<OcrLine> lines = Array.Empty<OcrLine>();
            string[]? translated = null;
            string? error = null;

            try
            {
                if (translate)
                {
                    // 翻译要"原位替换"，必须有**真实行框坐标**。在线 DeepSeek-OCR
                    // 纯文本模式不返回坐标，每行都用整图兜底矩形，字号推算会崩坏。
                    // 因此翻译走独立路径：优先带坐标的引擎，兜底坐标则回退本地 WinRT。
                    lines = await RecognizeForTranslateAsync(crop, settings);
                }
                else
                {
                    lines = await OcrService.RecognizeLinesAsync(crop, settings);
                }

                if (translate && lines.Count > 0)
                {
                    var source = lines.Select(l => l.Text).ToList();
                    translated = await TranslateService.TranslateLinesAsync(source, settings);
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                crop.Dispose();
            }

            PostToOverlay(() => OnTextTaskDone(translate, lines, translated, error, clipped));
        });
    }

    /// <summary>
    /// 翻译专用的识别：保证返回的每行都有**真实行框坐标**。
    ///
    /// 背景：在线 DeepSeek-OCR 纯文本模式（当前默认在线引擎）不返回坐标，
    /// 每行都用整幅图的兜底矩形 {0,0,w,h}——用它做原位替换会把一整屏高度
    /// 当成"一行"的字号，译文严重偏大。所以这里在坐标无效时回退本地 WinRT OCR
    /// （它返回精确的逐行 x/y/w/h），保证翻译写回定位正确。
    /// </summary>
    private async Task<IReadOnlyList<OcrLine>> RecognizeForTranslateAsync(Bitmap crop, AppSettings settings)
    {
        var lines = await OcrService.RecognizeLinesAsync(crop, settings);

        // 有真实坐标（各行行框互不相同、且不覆盖整图）就直接用
        if (HasRealCoordinates(lines, crop.Width, crop.Height))
            return lines;

        Log.Info("[text] 所选识别引擎未返回行框坐标，翻译改用本地 WinRT OCR 定位");

        // 回退本地 WinRT OCR 拿真实坐标；失败则退回原结果（文字提取仍可用）
        try
        {
            var local = await OcrService.RecognizeLinesLocalAsync(crop);
            if (local.Count > 0 && HasRealCoordinates(local, crop.Width, crop.Height))
                return local;
        }
        catch (Exception ex)
        {
            Log.Info("[text] 本地 WinRT OCR 定位回退失败: " + ex.Message);
        }

        return lines;
    }

    /// <summary>判断这批行是否有可用于原位替换的真实坐标（而非整图兜底矩形）。</summary>
    private static bool HasRealCoordinates(IReadOnlyList<OcrLine> lines, int imgW, int imgH)
    {
        if (lines.Count == 0) return false;

        // 至少有两行的行框互不相同 → 说明不是"每行都贴整图"的兜底坐标
        var first = lines[0].Bounds;
        for (int i = 1; i < lines.Count; i++)
        {
            if (lines[i].Bounds != first) return true;
        }

        // 全部相同时，只要不是"整幅图"那个兜底矩形就仍算有效（单行真实框）
        return first.Width < imgW || first.Height < imgH || first.X != 0 || first.Y != 0;
    }

    private void OnTextTaskDone(bool translate, IReadOnlyList<OcrLine> lines, string[]? translated,
        string? error, Rectangle clipped)
    {
        _textBusy = false;

        // 会话已经结束（用户在识别途中保存/取消）：标签无处可贴，结果也不再需要
        if (_finished) return;

        var pillOwner = translate ? PillAction.Translate : PillAction.Ocr;

        if (error != null)
        {
            Log.Info($"[text] {(translate ? "翻译" : "识别")}失败: {error}");
            SetPillStatus(pillOwner, translate ? "翻译失败" : "识别失败", 3000);
            return;
        }

        if (lines.Count == 0)
        {
            // 这是用户得到的**唯一**反馈（没有面板、没有弹窗），所以停留久一点
            Log.Info($"[text] {(translate ? "翻译" : "识别")}：选区里没有文字，停在截图界面并贴标签");
            SetPillStatus(pillOwner, "未识别到文字", 4500);
            return;
        }

        // ---- 文字提取（识图）与翻译走不同的收尾 ----
        // 翻译：把译文"原位替换"写回画面（原文被采样背景填掉，再按原字号重写译文）。
        // 文字提取：弹出双栏结果面板（左侧原图可缩放、右侧文本可选中复制），
        // 同时保留原有的"自动复制到剪贴板"，但**绝不碰图面** —— OCR 对代码/URL 等
        // 非自然语言文本识别本就有错别字，重写回画面会弄脏用户截图（历史 BUG）。
        if (!translate)
        {
            // 本地 OCR 的行框是真实坐标：按原图排版（缩进/同行/段间距）重建文本，
            // 在线纯文本 OCR 只有整图兜底坐标时自动退化为简单逐行拼接。
            string full = OcrService.BuildLayoutText(lines, clipped.Width, clipped.Height);
            bool copied = false;
            try
            {
                Clipboard.SetText(full);
                copied = true;
                Log.Info($"[text] 识别成功 {lines.Count} 行，已复制到剪贴板（未改动图面）");
            }
            catch (Exception ex)
            {
                Log.Info("[text] 复制到剪贴板失败: " + ex.Message);
            }

            // 全局低级鼠标钩子不认识窗口归属：弹出面板期间必须封住浮层输入，
            // 否则用户在文本框里选中/复制文字会被浮层当成选区拖拽。
            var host = _forms.FirstOrDefault();
            if (host != null)
            {
                _modalOpen = true;
                _dragging = false;
                _grip = Grip.None;
                _radiusDrag = false;
                _inkActive = false;
                _active = null;
                _downConsumed = false;

                try
                {
                    using var preview = CropSnapshot(clipped);
                    using var resultForm = new OcrResultForm(preview, full);
                    resultForm.ShowDialog(host);
                }
                catch (Exception ex)
                {
                    Log.Info("[text] 文字提取结果面板打开失败: " + ex.Message);
                }
                finally
                {
                    ResetAfterModal();
                }
            }

            SetPillStatus(pillOwner, $"已提取 {lines.Count} 行 · {(copied ? "已复制" : "复制失败")}", 3200);
            Redraw();
            return;
        }

        // 译文与原文逐行相同 → 公共接口没生效（翻译服务静默回退原文），
        // 这时把原文重画一遍等于撒谎，只在格位上提示失败。
        var src = lines.Select(l => l.Text).ToList();
        int changed = 0;
        for (int i = 0; i < src.Count && translated != null && i < translated.Length; i++)
        {
            var dst = translated[i]?.Trim();
            if (!string.IsNullOrWhiteSpace(dst) &&
                !string.Equals(src[i].Trim(), dst, StringComparison.OrdinalIgnoreCase))
                changed++;
        }

        if (changed == 0)
        {
            Log.Info("[text] 译文与原文完全一致，判定翻译未生效");
            SetPillStatus(pillOwner, "翻译失败", 3000);
            return;
        }

        int placed = ApplyTranslations(lines, translated!, clipped);
        TranslateApplied = placed > 0;

        Log.Info($"[text] 已把 {placed} 行译文写回选区画面（共 {lines.Count} 行）");

        SetPillStatus(pillOwner,
            placed > 0 ? $"已翻译 {placed} 行" : "处理失败",
            3200);
        Redraw();
    }

    /// <summary>
    /// 把译文写成"原位替换"标注：先按行框周边采样背景（把原文擦干净），
    /// 再在原行框里写译文。标注存屏幕坐标，出图时由 <see cref="OverlayInk"/> 平移回图片坐标。
    /// </summary>
    private int ApplyTranslations(IReadOnlyList<OcrLine> lines, string[] translated, Rectangle clipped)
    {
        // 重复翻译前先摘掉上一批，避免新旧译文叠在一起
        for (int i = _strokes.Count - 1; i >= 0; i--)
        {
            if (_strokes[i] is not Core.TranslationAnnotation old) continue;
            _strokes.RemoveAt(i);
            if (ReferenceEquals(_selected, old)) _selected = null;
            old.ReleaseCachedResources();
            _inkRevision++;
        }

        int added = 0;
        try
        {
            using var sheet = CropSnapshot(clipped);   // 采样用：与 OCR 同一张图
            for (int i = 0; i < lines.Count; i++)
            {
                var text = i < translated.Length ? translated[i]?.Trim() : null;
                if (string.IsNullOrWhiteSpace(text)) continue;

                var box = lines[i].Bounds;
                if (box.Width < 2 || box.Height < 2) continue;

                Log.Info($"[text] 行{i} {box} \"{lines[i].Text}\" → \"{text}\"");

                int padX = Math.Clamp((int)Math.Round(box.Height * 0.12), 2, 8);
                int padY = Math.Clamp((int)Math.Round(box.Height * 0.10), 1, 3);
                var bd = TextBackdrop.Sample(sheet, box, padX, padY);

                _inkRevision++;
                _strokes.Add(new Core.TranslationAnnotation
                {
                    Kind = Core.AnnotationKind.Text,
                    Rect = new RectangleF(clipped.Left + box.X, clipped.Top + box.Y, box.Width, box.Height),
                    Text = text!,
                    SourceText = lines[i].Text,
                    InkHeight = bd?.InkHeight ?? 0,
                    SamplePatch = ToScreen(bd?.Patch, clipped),
                    PadX = padX,
                    PadY = padY,
                    BackgroundColor = bd?.MainBackground ?? Color.White,
                    TextColor = bd?.TextColor ?? Color.FromArgb(24, 28, 36),
                    RowLeft = bd?.RowLeft,
                    RowRight = bd?.RowRight
                });
                added++;
            }
        }
        catch (Exception ex)
        {
            Log.Info("[text] 译文渲染准备失败: " + ex.Message);
        }

        if (added > 0) DropRedo();
        return added;
    }

    /// <summary>把图片坐标的矩形平移到屏幕坐标（空矩形原样返回）。</summary>
    private static Rectangle ToScreen(Rectangle? r, Rectangle origin) =>
        r is { Width: > 0, Height: > 0 } v
            ? new Rectangle(origin.Left + v.X, origin.Top + v.Y, v.Width, v.Height)
            : Rectangle.Empty;

    /// <summary>胶囊动作 → 标注类型。</summary>
    private static Core.AnnotationKind? PillActionToKind(PillAction action) => action switch
    {
        PillAction.Shape => Core.AnnotationKind.Rectangle,
        PillAction.Arrow => Core.AnnotationKind.Arrow,
        PillAction.Pen => Core.AnnotationKind.Pen,
        PillAction.Text => Core.AnnotationKind.Text,
        PillAction.Stipple => Core.AnnotationKind.Mosaic,
        _ => null
    };

    /// <summary>圆角滑杆拖动：按滑杆上的 x 换算成半径。</summary>
    private void SetRadiusFromX(int x, Rectangle slider)
    {
        float t = Math.Clamp((x - slider.Left) / (float)Math.Max(1, slider.Width), 0f, 1f);
        int limit = Math.Min(Math.Min(Selection.Width, Selection.Height) / 2, 400);
        Radius = (int)Math.Round(t * limit);
        RequestRedraw();   // 钩子栈上只投递，避免每移动一像素就整帧渲染
    }

    /// <summary>
    /// 圆角工具条内部几何：滑杆 / 阴影勾选框。
    ///
    /// 条改成 380×34（原 324×24 太细，8pt 字挤在一条缝里看不清），
    /// 内部按新的宽度重排：尺寸 18..、圆角 116..、滑杆 158..262、数值 276..、
    /// 阴影右对齐到勾选框左侧 10px、勾选框 15px 且右距 20。
    /// </summary>
    public static (Rectangle slider, Rectangle shadowBox, Rectangle confirm) ToolbarParts(Rectangle bar)
    {
        var slider = new Rectangle(bar.Left + 158, bar.Top + bar.Height / 2 - 2, 104, 4);
        var shadowBox = new Rectangle(bar.Right - 35, bar.Top + (bar.Height - 15) / 2, 15, 15);
        return (slider, shadowBox, Rectangle.Empty);
    }

    /// <summary>点圆角工具条：调圆角 / 切阴影。返回 true 表示事件被消费。</summary>
    private bool HandleToolbarClick(Point p)
    {
        var bar = RadiusBarScreen;
        if (bar.IsEmpty || !bar.Contains(p)) return false;

        var (slider, shadowBox, _) = ToolbarParts(bar);

        var hitSlider = slider;
        hitSlider.Inflate(0, 10);
        if (hitSlider.Contains(p))
        {
            _radiusDrag = true;
            _radiusSlider = slider;
            SetRadiusFromX(p.X, slider);
            return true;
        }

        if (shadowBox.Contains(p))
        {
            ShadowEnabled = !ShadowEnabled;
            Redraw();
            return true;
        }

        return true;
    }

    private void OnPointerUp(Point p)
    {
        if (_finished || _modalOpen) return;
        _downConsumed = false;

        // 拖动功能条结束
        if (_barDrag)
        {
            _barDrag = false;
            Log.Info($"[bar] 拖动结束 位置={_bar.Bounds}");
            UpdateCursor(p);
            Redraw();
            return;
        }

        // 次级胶囊的滑块拖动结束（同层手绘控件）
        _fly?.PointerUp();

        // 拖动/缩放选中元素结束
        if (_movingAnnotation || _scalingText)
        {
            _movingAnnotation = false;
            _scalingText = false;
            UpdateCursor(p);
            Redraw();
            return;
        }

        if (_active != null)
        {
            // 不要再按"点数 < 3 且时间 < 400ms"判为假事件直接 return：
            // 快速两笔时第二笔会被卡住，_active/_inkActive 无法复位，
            // 后续 400ms 内既不能下笔也不能重新框选。
            // 重复的 Up 本身就是幂等的（第一次已经把 _active 置空），
            // 笔画是否有效交给 IsValid 判定即可。
            if (!Ui.OverlayInk.IsValid(_active))
            {
                _strokes.Remove(_active);
                if (ReferenceEquals(_selected, _active)) _selected = null;
                _active.ReleaseCachedResources();
            }
            else
            {
                // 画完立即进入选中态：可马上拖 8 个控制点调大小、改颜色、再次编辑，
                // 不必"再点一下"才出现选框（与文字工具保持一致）。
                _selected = _active;
            }

            _active = null;
            _inkActive = false;
            // 这一笔从"草稿"变成"已提交"：缓存需要把它纳入，再重画
            _inkRevision++;
            Redraw();
            return;
        }

        if (_radiusDrag)
        {
            _radiusDrag = false;
            _radiusSlider = Rectangle.Empty;
            return;
        }

        if (!_dragging) return;

        // 拖动控制点/整体平移：收尾即可，选区保持不变
        if (_grip != Grip.None)
        {
            _dragging = false;
            _grip = Grip.None;
            ApplySnap();
            UpdateMagnifier();
            LayoutChrome();          // 松手时再排一次（拖动中途的重排可能被夹取过）
            UpdateCursor(p);
            Redraw();
            return;
        }

        _dragging = false;
        _current = p;
        Selection = Normalize(_start, _current);

        if (Selection.Width < 3 || Selection.Height < 3)
        {
            UpdateHoverWindow();

            // 单击窗口 = 把这个窗口整块设为脏区（自动识别窗口）。
            // 不结束会话：用户接着可以标注/识图/保存，和拖框选出来的选区一样。
            if (_hoverTarget is { } target)
            {
                Selection = Rectangle.Intersect(target.Bounds, _virtualBounds);
                _snapHint = null;
                Log.Info($"[window] 单击选中窗口 \"{target.Title}\" → " +
                         $"{Selection.X},{Selection.Y},{Selection.Width},{Selection.Height}");

                if (_mode == CaptureMode.Window)
                {
                    Finish();
                    return;
                }

                UpdateMagnifier();
                LayoutChrome();
                UpdateCursor(p);
                Redraw();
                return;
            }

            // 空白处单击：保持会话（Esc 才是取消）。旧版这里直接结束会话，
            // 于是"点一下桌面看看"就把整个截图界面关掉了。
            Selection = Rectangle.Empty;
            UpdateMagnifier();
            UpdateCursor(p);
            Redraw();
            return;
        }

        ApplySnap();
        _snapHint = null;

        UpdateMagnifier();
        LayoutChrome();
        UpdateCursor(p);
        Redraw();
    }

    private void Finish()
    {
        HideChrome();
        HideFlyout();
        DismissPopup();

        // 功能条属于"准备截图"的界面，出图/取消之后不该留下
        // —— 这里顺手把它的矩形立刻重画一遍，屏幕上不会残留一帧
        EraseBar();

        // 标签属于"截图界面上的提示"，会话结束后没有可贴的地方
        _statusTimer?.Stop();
        _statusText = null;
        _statusOwner = PillAction.None;

        _finished = true;
    }

    /// <summary>把功能条（含下拉菜单、收起小柄）从画面上擦掉并立即提交一帧。</summary>
    private void EraseBar()
    {
        var rect = _bar.DirtyBounds;
        bool wasVisible = _bar.Visible;

        _bar.Visible = false;
        _bar.MenuOpen = false;
        _bar.Collapsed = false;
        _barDrag = false;

        if (!wasVisible || rect.IsEmpty || _forms.Count == 0) return;

        foreach (var f in _forms)
            f.Render(Rectangle.Inflate(rect, 14, 60));
    }

    private static Rectangle Normalize(Point a, Point b) => Rectangle.FromLTRB(
        Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
        Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    private void ApplySnap()
    {
        if (_windows.Count == 0) return;

        const int T = 12;
        var best = Rectangle.Empty;
        int bestDist = int.MaxValue;

        foreach (var target in _windows)
        {
            var w = target.Bounds;
            int dx = SnapDist(Selection.Left, w.Left, w.Right);
            int dy = SnapDist(Selection.Top, w.Top, w.Bottom);
            int d = dx + dy;
            if (d < bestDist && dx <= T && dy <= T)
            {
                bestDist = d;
                best = w;
            }
        }

        if (bestDist < int.MaxValue)
        {
            _snapHint = best;
            Selection = new Rectangle(
                Snap(Selection.Left, best.Left, best.Right),
                Snap(Selection.Top, best.Top, best.Bottom),
                Selection.Width, Selection.Height);
        }
    }

    private static int SnapDist(int v, int lo, int hi)
    {
        if (v < lo) return lo - v;
        if (v > hi) return v - hi;
        return 0;
    }

    private static int Snap(int v, int lo, int hi)
    {
        if (v < lo) return lo;
        if (v > hi) return hi;
        return v;
    }

    /// <summary>
    /// 光标下是哪个窗口。
    ///
    /// 列表来自 <see cref="ScreenCapture.EnumerateTargets"/>，**按 z 序从上到下**排好，
    /// 所以第一个包含光标的矩形就是"看起来在最上面的那个窗口"，
    /// 不需要自己比较堆叠顺序（用窗口面积排序会把全屏的浏览器误判成桌面）。
    ///
    /// 已经有选区时不再整窗高亮：那时鼠标是在调选区、画标注，再叠一层整窗框只会更乱。
    /// </summary>
    private void UpdateHoverWindow(Point? at = null)
    {
        if (Selection.Width > 8 || _windows.Count == 0)
        {
            _hoverTarget = null;
            _hoverWindow = null;
            _hoverTitle = null;
            return;
        }

        var pt = at ?? ReadCursorPos();

        WindowTarget? found = null;
        foreach (var w in _windows)
        {
            if (w.Bounds.Contains(pt)) { found = w; break; }
        }

        // 光标停在顶部功能条上时不提示窗口（条是自己的 UI，不是待截目标）
        if (found != null && _bar.Visible && _bar.Contains(pt))
            found = null;

        // 只在高亮目标真的变了时记一笔：真机脚本据此断言"移上去就高亮"（需求 4）
        if (!Equals(found, _hoverTarget))
            Log.Info(found is null
                ? "[hover] 无"
                : $"[hover] 窗口 \"{Describe(found)}\" → {found.Bounds}");

        _hoverTarget = found;
        _hoverWindow = found?.Bounds;
        _hoverTitle = found is null ? null : Describe(found);
    }

    /// <summary>
    /// 悬停标签文案：程序名 → 窗口标题 → 窗口尺寸。
    ///
    /// 用户要的是"在程序名后面加上窗口信息"：只知道标题（"xxx.txt - 记事本"）
    /// 没法判断这是哪个程序、这块有多大的画面，所以把 exe 名和 W×H 一起带上。
    /// </summary>
    private static string Describe(WindowTarget w)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(w.Process)) parts.Add(w.Process);
        if (!string.IsNullOrWhiteSpace(w.Title)) parts.Add(w.Title.Trim());
        parts.Add($"{w.Bounds.Width} × {w.Bounds.Height}");
        return string.Join(" · ", parts);
    }

    private void UpdateMagnifier(Point? at = null)
    {
        if (_sampler == null) return;

        // 镜片只在"还没框出选区"或"正在拖动/拉伸选区"时出。
        //
        // 之前是"只要采样点落在画面内就一直画"，于是选区定好以后把鼠标移向胶囊、
        // 次级胶囊或圆角条时，镜片（11×11 网格）会跟着指针压在这些控件上——
        // 正好盖住"粗细"滑杆和数值，看着像是调节条渲染错乱。
        if (!_dragging && Selection.Width > 8)
        {
            HideMagnifier();
            return;
        }

        // 调用方通常已经持有最新坐标，避免每帧再查一次光标
        var pt = at ?? ReadCursorPos();

        foreach (var f in _forms)
        {
            if (!_magnifierBuffers.TryGetValue(f, out var buf)) continue;

            var rel = new Point(pt.X - f.PixelOrigin.X, pt.Y - f.PixelOrigin.Y);
            if (rel.X < 0 || rel.Y < 0 || rel.X >= f.PixelSize.Width || rel.Y >= f.PixelSize.Height)
            {
                f.MagnifierPixels = null;
                continue;
            }

            // 采样 11×11 网格。SnapshotSampler 按快照位图局部坐标索引，
            // 快照 (0,0) 对应虚拟桌面原点，因此必须用 rel（已减 PixelOrigin），
            // 不能直接用 GetCursorPos 的屏幕坐标，否则多屏负坐标下取色整段偏移。
            int half = MagnifierGrid / 2;
            int localX = rel.X - half;
            int localY = rel.Y - half;

            // 一次 LockBits 直接写 11×11 像素。原先逐格 SetPixel（121 次/帧）
            // 每次都要做格式与边界检查，在低配机器上属于每帧固定开销。
            var data = buf.LockBits(new Rectangle(0, 0, MagnifierGrid, MagnifierGrid),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                unsafe
                {
                    var scan = (byte*)data.Scan0;
                    for (int gy = 0; gy < MagnifierGrid; gy++)
                    {
                        var row = scan + gy * data.Stride;
                        for (int gx = 0; gx < MagnifierGrid; gx++)
                        {
                            var c = _sampler.Sample(localX + gx, localY + gy);
                            row[gx * 4 + 0] = c.B;
                            row[gx * 4 + 1] = c.G;
                            row[gx * 4 + 2] = c.R;
                            row[gx * 4 + 3] = 255;
                        }
                    }
                }
            }
            finally
            {
                buf.UnlockBits(data);
            }

            f.MagnifierPixels = buf;
            f.PixelColor = _sampler.Sample(rel.X, rel.Y);
        }
    }

    private static Point ReadCursorPos()
    {
        Native.GetCursorPos(out var p);
        return new Point(p.X, p.Y);
    }

    /// <summary>收起放大镜（悬停控件、选区已成、鼠标离开画面时都要清）。</summary>
    private void HideMagnifier()
    {
        foreach (var f in _forms) f.MagnifierPixels = null;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // 模态框（文字输入 / 取色 / OCR 结果面板）显示期间，Esc/Enter 属于模态框，
        // 不能被浮层当成"取消截图/确认保存"，否则会话会在模态框仍打开时被结束。
        if (_finished || _modalOpen) return;

        // 文字编辑中：键盘本应由输入窗接收。若焦点意外仍在浮层（不可见输入窗未激活），
        // Esc 只能"退出文字编辑"，其余按键一律忽略 ——
        // 否则 Enter 会结束整个截图、Delete 会把正在编辑的文字删掉。
        if (_editingText != null)
        {
            if (e.KeyCode == Keys.Escape)
            {
                CommitTextEdit(true);
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            return;
        }

        switch (e.KeyCode)
        {
            case Keys.Escape:
                // 分层退出：先取消元素选中，再退出截图会话
                if (_selected != null)
                {
                    _selected = null;
                    Redraw();
                    e.Handled = true;
                    break;
                }
                Selection = Rectangle.Empty;
                _finished = true;
                e.Handled = true;
                break;

            case Keys.Delete:
                // 删除选中元素（与常规编辑器一致）
                if (_selected != null)
                {
                    DropRedo();
                    _strokes.Remove(_selected);
                    _selected.ReleaseCachedResources();
                    _selected = null;
                    _inkRevision++;
                    Redraw();
                    e.Handled = true;
                }
                break;

            case Keys.Enter:
                if (Selection.Width > 0) Finish();
                e.Handled = true;
                break;
        }
    }

    private Rectangle _lastFlyRect;
    private Rectangle _lastPickerRect;
    private Rectangle _lastBarRect;
    private string? _lastHint;
    private Point _lastHintPos;

    /// <summary>手绘控件内部状态变化（选中项、色块、悬停、滑块）请求重绘。</summary>
    private bool _chromeDirty;

    private void OnChromeChanged()
    {
        _chromeDirty = true;
        // 控件内部的悬停/选中变化同样可能发生在钩子回调里（例如拖功能条），
        // 走合帧投递，避免在钩子栈上同步渲染。
        RequestRedraw();
    }

    /// <summary>提示条的屏幕矩形（与 OverlayForm.DrawHint 的排版一致）。</summary>
    private static Rectangle HintRect(Point screenPos, string text) =>
        new(screenPos.X, screenPos.Y, LabelWidth(text), 26);

    /// <summary>提示条宽度估算（中文按 ~13px/字，留出左右内边距）。</summary>
    private static int LabelWidth(string text) => Math.Max(24, text.Length * 13 + 20);

    /// <summary>
    /// 把标签居中贴在第 <paramref name="index"/> 个胶囊格位上方。
    /// 胶囊贴屏幕顶边时改贴到胶囊下方 —— 不允许标签被裁掉。
    /// </summary>
    private Point CellLabelPos(int index, string text)
    {
        if (_pillScreen.IsEmpty) return Point.Empty;

        float s = _pillScreen.Width / (float)PillToolbar.BaseSize.Width;
        var cell = PillChrome.CellRect(index, s, _pillScreen.Height);
        int w = LabelWidth(text);

        int x = Math.Clamp(
            _pillScreen.Left + cell.Left + cell.Width / 2 - w / 2,
            _virtualBounds.Left + 6,
            Math.Max(_virtualBounds.Left + 6, _virtualBounds.Right - w - 6));

        int y = _pillScreen.Top - 32;
        if (y < _virtualBounds.Top + 6)
        {
            y = _pillScreen.Bottom + 8;
            if (y + 26 > _virtualBounds.Bottom - 4)
                y = Math.Max(_virtualBounds.Top + 6, _pillScreen.Top - 32);
        }

        return new Point(x, y);
    }

    /// <summary>是否已有一帧重绘在消息队列中排队（合帧用）。</summary>
    private bool _paintPosted;

    /// <summary>上一帧渲染完成的时间戳（Stopwatch tick），用于背压节流。</summary>
    private long _lastRenderTicks;

    /// <summary>单帧渲染耗时的指数滑动平均（毫秒），初始按 4 ms 估计。</summary>
    private double _renderMsAvg = 4;

    /// <summary>因节流被推迟的那一帧（停止移动后由心跳补上）。</summary>
    private bool _paintDeferred;

    private static readonly double TickToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>两帧之间的最小间隔（毫秒），随实测渲染耗时自适应。</summary>
    private int PaintIntervalMs => Math.Clamp((int)Math.Ceiling(_renderMsAvg * 1.6), 6, 40);

    /// <summary>
    /// 请求一次重绘但不立即执行。
    ///
    /// 鼠标事件来自 WH_MOUSE_LL 钩子，回调运行在 UI 线程；直接在这里同步
    /// 渲染会让每次鼠标移动都排队等整帧绘制 + UpdateLayeredWindow 完成，
    /// 表现为鼠标轨迹/光标滞后，严重时钩子被系统摘链。
    /// 这里只投递一条消息，由消息泵统一合成一帧，同一轮内的多次移动自动合并。
    /// </summary>
    private void RequestRedraw()
    {
        if (_finished) { Redraw(); return; }
        if (_paintPosted) return;

        var f = _forms.Count > 0 ? _forms[0] : null;
        if (f == null) { Redraw(); return; }

        // 背压：UI 线程同时承担"鼠标钩子回调"与"渲染"。
        // 低配机上单帧可能 5–20 ms，若每个鼠标移动都立刻渲染，UI 线程会被
        // 渲染占满，钩子回调只能排队 —— 表现就是光标与画面不跟手。
        // 按实测单帧耗时的约 1.6 倍设置最小间隔，把 CPU 让给输入处理。
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if ((now - _lastRenderTicks) * TickToMs < PaintIntervalMs)
        {
            _paintDeferred = true;   // 最后一帧由 16 ms 心跳补
            return;
        }

        _paintPosted = true;
        if (!f.PostRedraw())
        {
            // 窗口已销毁或投递失败：直接同步画，避免画面停在旧状态
            _paintPosted = false;
            Redraw();
        }
    }

    private void OnRedrawRequested()
    {
        _paintPosted = false;
        if (_finished) return;
        Redraw();
    }

    /// <summary>重绘：把当前状态同步到浮层并提交一帧。</summary>
    private void Redraw()
    {
        long renderStart = System.Diagnostics.Stopwatch.GetTimestamp();

        // 功能条显隐只取决于"有没有选区 / 是否在拖拽"，统一在这里收敛
        SyncBarVisibility();

        bool selectionChanged = Selection != _lastSelection;
        bool cursorChanged = _current != _lastCursor;
        bool snapChanged = _snapHint != _lastSnap;
        bool hoverChanged = _hoverWindow != _lastHover;

        bool dragEnded = _lastDragging && !_dragging;
        bool radiusChanged = Radius != _lastRadius;
        bool radiusBarChanged = RadiusBarScreen != _lastRadiusBarScreen;
        bool shadowChanged = ShadowEnabled != _lastShadowEnabled;

        // 标注变化（含正在绘制）也要算"有变化"，否则会在下面提前 continue
        bool inkChanged = _active != null || _strokes.Count != _lastStrokeCount;

        // 编辑中的文字每帧都在变，但 _inkRevision 保持不变（避免重建笔画缓存），
        // 所以必须单独把它的新旧包围盒并进脏区；编辑结束时也要擦掉残余的光标与边框。
        Rectangle editingDirty = Rectangle.Empty;
        if (_editingText != null)
        {
            var cur = Rectangle.Round(AnnotationBounds(_editingText));
            cur.Width = Math.Max(cur.Width, OverlayForm.EditBoxMinWidth);
            cur.Height = Math.Max(cur.Height, 20);
            cur.Inflate(10, 10);
            editingDirty = cur;
            if (!_lastEditingBounds.IsEmpty) editingDirty = Union(editingDirty, _lastEditingBounds);
            _lastEditingBounds = cur;
        }
        else if (!_lastEditingBounds.IsEmpty)
        {
            editingDirty = _lastEditingBounds;
            _lastEditingBounds = Rectangle.Empty;
        }

        // 标注内容变化（拖动/缩放/改色/改字号/重译）只递增 _inkRevision，不改变笔画数量。
        // 必须单独检测并把新旧包围盒并入脏区，否则 Render 根本不会被调用 —— 画面不跟手。
        bool inkRevisionChanged = _inkRevision != _lastInkRevision;
        Rectangle inkDirty = Rectangle.Empty;
        if (inkRevisionChanged)
        {
            var cur = _selected != null ? Rectangle.Round(AnnotationBounds(_selected)) : Rectangle.Empty;
            if (!cur.IsEmpty) cur.Inflate(6, 6);
            inkDirty = cur;
            if (!_lastInkDirty.IsEmpty) inkDirty = Union(inkDirty, _lastInkDirty);
            _lastInkDirty = cur;
        }

        bool anyChange = selectionChanged || cursorChanged || snapChanged || hoverChanged
                         || radiusChanged || radiusBarChanged || shadowChanged
                         || dragEnded || inkChanged || inkRevisionChanged || !editingDirty.IsEmpty;

        // 元素选中框的出现/消失也要触发重绘（它画在选区之上）
        bool inkSelectionChanged = !ReferenceEquals(_selected, _lastSelectedAnnotation);
        anyChange |= inkSelectionChanged;

        // 同层手绘控件：矩形、可见性、悬停提示变化都要重画。
        // 先保存旧值：下面算脏区时必须用"旧矩形"擦掉残留，不能先用当前值覆盖。
        var oldFlyRect = _lastFlyRect;
        var oldPickerRect = _lastPickerRect;
        var oldBarRect = _lastBarRect;
        var oldHint = _lastHint;
        var oldHintPos = _lastHintPos;

        var flyRect = _flyVisible && _fly != null ? _fly.Bounds : Rectangle.Empty;
        var pickerRect = _popup?.Bounds ?? Rectangle.Empty;
        // 功能条：DirtyBounds 把下拉菜单、收起小柄一起算进来，否则菜单收起后留残影
        var barRect = _bar.Visible ? _bar.DirtyBounds : Rectangle.Empty;
        var hint = _flyVisible ? _fly?.HintText : null;
        var hintPos = _fly?.HintPos ?? Point.Empty;

        // 状态标签（识别中/未识别到文字/已翻译…）贴在**对应的那个格位**上。
        // 优先级高于悬停提示：点完格位鼠标还停在它上面，这时悬停文案会把结果盖掉
        // （实测：点"文字提取"后标签显示的是"文字提取"而不是"未识别到文字"）。
        if (hint == null && _statusText != null && !_pillScreen.IsEmpty)
        {
            int idx = Array.FindIndex(PillToolbar.Cells, c => c.Action == _statusOwner);
            if (idx >= 0)
            {
                hint = _statusText;
                hintPos = CellLabelPos(idx, _statusText);
            }
        }

        // 主胶囊悬停也走同一张位图提示，不再依赖旧的独立 HintTip 窗口。
        if (hint == null && _pillHover >= 0 && !_pillScreen.IsEmpty)
        {
            var text = PillChrome.HintOf(PillChrome.ActionAt(_pillHover));
            if (!string.IsNullOrEmpty(text))
            {
                hint = text;
                hintPos = CellLabelPos(_pillHover, text!);
            }
        }
        bool chromeChanged = flyRect != oldFlyRect || pickerRect != oldPickerRect
                             || barRect != oldBarRect
                             || hint != oldHint || hintPos != oldHintPos;
        anyChange |= chromeChanged || _chromeDirty;

        // 镜片的显示/隐藏常发生在"光标没动"的时候（例如刚拖完选区，镜片按设计收起）。
        // 不把它算作变化、不失效它的矩形，画面上就会留一块放大的残影。
        bool magNow = _forms.Count > 0 && _forms[0].MagnifierVisible
                      && _forms[0].MagnifierPixels != null;
        anyChange |= magNow != _lastMagVisible;

        _lastFlyRect = flyRect;
        _lastPickerRect = pickerRect;
        _lastBarRect = barRect;
        _lastHint = hint;
        _lastHintPos = hintPos;
        _lastRadius = Radius;
        _lastDragging = _dragging;
        _lastStrokeCount = _strokes.Count;

        foreach (var f in _forms)
        {
            f.Selection = Selection;
            f.SelectionScreen = Selection;
            f.Radius = Radius;
            f.RadiusBar = RadiusBarScreen;
            f.PillScreen = _pillScreen;
            f.PillHover = _pillHover;
            f.ShadowEnabled = ShadowEnabled;
            f.Ink = _strokes;
            f.InkRevision = _inkRevision;
            // 编辑中的文字走"活跃绘制"通道：不进缓存，所以缓存不必因每个字符重建
            f.ActiveInk = _active ?? (Core.Annotation?)_editingText;
            f.EditingText = _editingText;
            f.EditingCursorPhase = _editingCursorPhase;
            // 编辑文字时不画选框与 8 个手柄：它们会挡住文字，也会干扰"看到自己正在打什么"
            f.SelectedBounds = (_editingText == null && _selected != null)
                ? Rectangle.Round(AnnotationBounds(_selected))
                : Rectangle.Empty;
            f.CursorPos = _current;
            f.SnapHint = _snapHint;
            f.Dragging = _dragging;
            f.HoverWindow = _hoverWindow;
            f.HoverTitle = _hoverTitle;
            f.Flyout = _flyVisible ? _fly : null;
            f.Picker = _popup;
            f.Bar = _bar;
            f.HintText = hint;
            f.HintPos = hintPos;

            if (!anyChange) continue;

            var dirty = Rectangle.Empty;

            if (selectionChanged)
            {
                // 边框 2px、控制点 8px 都骑在边框上，向内外各扩 4px 才能擦干净
                if (_lastSelection.Width > 0)
                    dirty = Union(dirty, Rectangle.Inflate(_lastSelection, 4, 4));
                if (Selection.Width > 0)
                    dirty = Union(dirty, Rectangle.Inflate(Selection, 4, 4));
            }

            // 圆角工具条贴在选区外侧，不属于选区矩形。
            // 新旧矩形都要并入脏区：只并入当前矩形时， HideChrome() 之后
            // 旧位置不会被擦掉，会留下"刮刮奖"式重影。
            if (!RadiusBarScreen.IsEmpty) dirty = Union(dirty, RadiusBarScreen);
            if (!_lastRadiusBarScreen.IsEmpty) dirty = Union(dirty, _lastRadiusBarScreen);


            if (radiusChanged && Selection.Width > 8)
                dirty = Union(dirty, Selection);

            // 标注变化（新画一笔/撤销/译文写回）都发生在选区里：
            // 必须把整块选区并入脏区，否则脏区只覆盖胶囊或标签时，
            // 画面看起来"什么都没变"（分层窗口没有系统重绘兜底）。
            if (inkChanged && Selection.Width > 8)
                dirty = Union(dirty, Selection);

            // 选中框/缩放手柄画在选区之上，选中态变化时整块选区失效
            if (inkSelectionChanged && Selection.Width > 8)
                dirty = Union(dirty, Selection);

            // 编辑中的文字只需重绘自身新旧区域，不必整块选区重画
            if (!editingDirty.IsEmpty)
                dirty = Union(dirty, editingDirty);

            // 被拖动/缩放/改样式的标注：只失效它自己的新旧包围盒。
            // 老位置靠 _lastInkDirty 擦除，无需整块选区重画。
            if (!inkDirty.IsEmpty)
                dirty = Union(dirty, inkDirty);

            // 胶囊（含悬停高亮）：矩形或悬停格位变化都重画
            if (_pillScreen != _lastPillScreen || _pillHover != _lastPillHover)
            {
                if (!_lastPillScreen.IsEmpty) dirty = Union(dirty, _lastPillScreen);
                if (!_pillScreen.IsEmpty) dirty = Union(dirty, _pillScreen);
            }
            _lastPillScreen = _pillScreen;
            _lastPillHover = _pillHover;

            if (cursorChanged)
            {
                // 只有"镜片正在显示"或"正在拖选（显示尺寸标签）"时，光标移动才需要
                // 产生脏区。否则鼠标在空白处移动会白白触发一次局部重绘。
                if (f.MagnifierPixels != null || _dragging || _lastDragging)
                {
                    // 首帧 _lastCursor 是哨兵值，减 PixelOrigin 会整数回绕；
                    // 此时只需失效当前光标位置。
                    if (_lastCursor.X != int.MinValue)
                    {
                        dirty = Union(dirty, MagnifierScreenRect(f, _lastCursor));
                        dirty = Union(dirty, SizeBadgeScreenRect(f, _lastCursor));
                    }
                    dirty = Union(dirty, MagnifierScreenRect(f, _current));
                    dirty = Union(dirty, SizeBadgeScreenRect(f, _current));
                }
            }

            if (dragEnded && _lastCursor.X != int.MinValue)
                dirty = Union(dirty, SizeBadgeScreenRect(f, _lastCursor));

            // 镜片刚收起/刚出现：把它的矩形并进脏区（否则残影留在原位）
            if (magNow != _lastMagVisible && _current.X != int.MinValue)
                dirty = Union(dirty, MagnifierScreenRect(f, _current));

            if (selectionChanged && _dragging)
                dirty = Union(dirty, SizeBadgeScreenRect(f, _current));

            if (snapChanged)
            {
                if (_lastSnap.HasValue) dirty = Union(dirty, _lastSnap.Value);
                if (_snapHint.HasValue) dirty = Union(dirty, _snapHint.Value);
            }

            if (hoverChanged)
            {
                if (_lastHover.HasValue) dirty = Union(dirty, _lastHover.Value);
                if (_hoverWindow.HasValue) dirty = Union(dirty, _hoverWindow.Value);
            }

            // 同层控件的旧/新矩形都要失效，否则隐藏时留下残影
            if (!oldFlyRect.IsEmpty) dirty = Union(dirty, oldFlyRect);
            if (!flyRect.IsEmpty) dirty = Union(dirty, flyRect);
            if (!oldPickerRect.IsEmpty) dirty = Union(dirty, oldPickerRect);
            if (!pickerRect.IsEmpty) dirty = Union(dirty, pickerRect);

            // 功能条：阴影向外扩散、状态提示画在条下方 34px，脏区要一起覆盖
            if (!oldBarRect.IsEmpty) dirty = Union(dirty, BarDirty(oldBarRect));
            if (!barRect.IsEmpty) dirty = Union(dirty, BarDirty(barRect));
            if (!string.IsNullOrEmpty(oldHint))
                dirty = Union(dirty, HintRect(oldHintPos, oldHint!));
            if (!string.IsNullOrEmpty(hint))
                dirty = Union(dirty, HintRect(hintPos, hint!));

            // 分层窗口没有 OnPaint 路径：直接把脏区画进同一张位图并提交。
            // 脏区为空说明本帧没有任何像素需要更新 —— 此时若传 null 会退化成
            // 整窗重绘 + 全屏提交，反而比不画更慢，直接跳过。
            if (!dirty.IsEmpty) f.Render(dirty);
        }

        _lastSelection = Selection;
        _lastCursor = _current;
        _lastSnap = _snapHint;
        _lastHover = _hoverWindow;
        _lastMagVisible = magNow;
        _lastRadiusBarScreen = RadiusBarScreen;
        _lastShadowEnabled = ShadowEnabled;
        _lastSelectedAnnotation = _selected;
        _lastInkRevision = _inkRevision;
        _chromeDirty = false;

        // 记录本帧耗时：供背压节流估算最小帧间隔。
        // 慢机器上单帧越久，间隔拉得越大，UI 线程才有空处理鼠标钩子回调。
        long renderDone = System.Diagnostics.Stopwatch.GetTimestamp();
        double frameMs = (renderDone - renderStart) * TickToMs;
        _renderMsAvg = _renderMsAvg * 0.7 + frameMs * 0.3;
        _lastRenderTicks = renderDone;
        _paintDeferred = false;
    }

    private static Rectangle Union(Rectangle a, Rectangle b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        return Rectangle.Union(a, b);
    }

    /// <summary>功能条的失效区域：含外扩阴影与条下方的状态提示。</summary>
    private static Rectangle BarDirty(Rectangle bar) =>
        new(bar.Left - 12, bar.Top - 12, bar.Width + 24, bar.Height + 56);

    private static Rectangle MagnifierScreenRect(OverlayForm f, Point cursor)
    {
        var local = new Point(cursor.X - f.PixelOrigin.X, cursor.Y - f.PixelOrigin.Y);
        var r = OverlayForm.GetMagnifierBounds(local, f.PixelSize);
        // dirty 是屏幕坐标（Render 里会 ToLocal），这里必须加回窗口原点，
        // 否则多显示器负坐标下放大镜脏区整体偏移，旧位置留残影、新位置不刷新。
        return new Rectangle(f.PixelOrigin.X + r.X, f.PixelOrigin.Y + r.Y, r.Width, r.Height);
    }

    private static Rectangle SizeBadgeScreenRect(OverlayForm f, Point cursor)
    {
        var local = new Point(cursor.X - f.PixelOrigin.X, cursor.Y - f.PixelOrigin.Y);
        var box = OverlayForm.GetSizeBadgeBounds(local, f.PixelSize);
        return new Rectangle(f.PixelOrigin.X + box.X, f.PixelOrigin.Y + box.Y, box.Width, box.Height);
    }

    public void Dispose()
    {
        HideFlyout();
        DismissPopup();
        _fly = null;

        _bar.Changed -= OnChromeChanged;
        _bar.Visible = false;

        StopInput();

        _statusTimer?.Stop();
        _statusTimer?.Dispose();
        _statusTimer = null;
        _statusText = null;

        foreach (var f in _forms)
        {
            f.Close();
            f.Dispose();
        }
        _forms.Clear();

        foreach (var b in _magnifierBuffers.Values) b.Dispose();
        _magnifierBuffers.Clear();

        _snapshot?.Dispose();
        _snapshot = null;
        _sampler = null;
    }
}

/// <summary>快照的像素采样器（一次 LockBits，纯内存读取）。</summary>
internal sealed class SnapshotSampler
{
    private readonly byte[] _buf;
    private readonly int _stride;
    private readonly int _w, _h;

    public SnapshotSampler(Bitmap bmp)
    {
        _w = bmp.Width;
        _h = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, _w, _h),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        _stride = data.Stride;
        _buf = new byte[_stride * _h];
        try { System.Runtime.InteropServices.Marshal.Copy(data.Scan0, _buf, 0, _buf.Length); }
        finally { bmp.UnlockBits(data); }
    }

    public Color Sample(int x, int y)
    {
        if (x < 0 || y < 0 || x >= _w || y >= _h) return Color.Black;
        int i = y * _stride + x * 4;
        // BGRA 顺序
        return Color.FromArgb(255, _buf[i + 2], _buf[i + 1], _buf[i]);
    }
}
