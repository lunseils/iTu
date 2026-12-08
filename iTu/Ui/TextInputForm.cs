using System.Runtime.InteropServices;

namespace iTu.Ui;

/// <summary>
/// 文字输入的"键盘入口"。
///
/// 画面上的文字由画布（OverlayForm）实时绘制，这个窗口只负责接收键盘与输入法：
///   · 完全不可见（Opacity≈0、8×8），因此不会出现任何底色块，
///     也不会挡住画布上的拖动/选中操作；
///   · 保留真实 TextBox，中文输入法（组合串、候选窗）才能正常工作；
///   · 非模态：点击画布其它位置即结束编辑，不会被"卡"在输入流程里。
///
/// **整场会话只创建一个实例**：反复 new/Dispose 会让输入法上下文被反复销毁重建，
/// 在快速"点开—取消—再点开"的节奏下曾触发非托管崩溃。这里改为复用 + <see cref="Reset"/>。
/// </summary>
public sealed class TextInputForm : Form
{
    private readonly TextBox _box;

    /// <summary>文本框当前字体；由本类持有并释放，避免 Control 与自己重复释放同一个 GDI+ 对象。</summary>
    private Font? _boxFont;

    /// <summary>内容变化（逐字符），用于画布实时预览。</summary>
    public event Action<string>? TextEdited;

    /// <summary>回车确认。</summary>
    public event Action? CommitRequested;

    /// <summary>Esc 取消。</summary>
    public event Action? CancelRequested;

    public TextInputForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;

        // 几乎完全透明：既看不见，又能正常拿焦点、接输入法候选窗
        Opacity = 0.01;
        Size = new Size(8, 8);

        _box = new TextBox
        {
            BorderStyle = BorderStyle.None,
            Multiline = false,
            Location = new Point(0, 0),
            Width = 8
        };

        _box.TextChanged += (_, _) => TextEdited?.Invoke(_box.Text);
        _box.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                CommitRequested?.Invoke();
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                CancelRequested?.Invoke();
            }
        };

        Controls.Add(_box);
        ClientSize = new Size(8, 8);
    }

    /// <summary>一次性替换三组回调：复用窗口时避免旧委托累积。</summary>
    public void SetHandlers(Action<string>? textEdited, Action? commit, Action? cancel)
    {
        TextEdited = textEdited;
        CommitRequested = commit;
        CancelRequested = cancel;
    }

    /// <summary>
    /// 重新绑定一次编辑上下文。复用同一个窗口意味着复用同一个输入法上下文，
    /// 避免"销毁—重建 IME"的竞态。
    /// </summary>
    public void Reset(Point anchor, float fontSize, string initial)
    {
        Location = anchor;

        float px = Math.Max(10f, fontSize);
        if (_boxFont == null || Math.Abs(_boxFont.Size - px) > 0.01f)
        {
            // 先摘掉 Control 对旧字体的引用，再释放：否则 Control.Dispose 会二次释放同一对象
            _box.Font = null;
            _boxFont?.Dispose();
            _boxFont = new Font("Microsoft YaHei UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
            _box.Font = _boxFont;
        }

        _box.Text = initial ?? string.Empty;
        _box.SelectAll();
    }

    /// <summary>显示并抢焦点，把键盘输入接过来。</summary>
    public void BeginInput()
    {
        if (!Visible) Show();
        Activate();
        // 不可见/置顶窗口的 Activate 可能被前台锁拦下，强制置前才能稳定收到键盘与输入法
        SetForegroundWindow(Handle);
        _box.Focus();
        _box.SelectAll();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _box.Font = null;
            _boxFont?.Dispose();
            _boxFont = null;
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
