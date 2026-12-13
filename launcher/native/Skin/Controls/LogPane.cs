using System.Drawing.Drawing2D;

namespace S5A9LauncherUI.Controls;

/// <summary>日志区：等宽字体 + 圆角裁切 + 富文本着色（信息/成功/警告/错误）。</summary>
public sealed class LogPane : Panel, IThemed
{
    private readonly RichTextBox _rtb = new();
    private bool _hover;

    public RichTextBox Inner => _rtb;
    public int MaxLines { get; set; } = 2000;

    public LogPane()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw
               | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        DoubleBuffered = true;

        _rtb.BorderStyle = BorderStyle.None;
        _rtb.Font = Fonts.Mono(9f);
        _rtb.BackColor = Theme.P.LogBg;
        _rtb.ForeColor = Theme.P.LogFg;
        _rtb.ReadOnly = true;
        _rtb.WordWrap = false;
        // 隐藏系统滚动条：原生滚动条在深色皮肤上是一道白条，观感很差；
        // 滚轮始终可用，追加日志时自动 ScrollToCaret，保持最新一条可见。
        _rtb.ScrollBars = RichTextBoxScrollBars.None;
        _rtb.DetectUrls = false;
        _rtb.ShortcutsEnabled = true;
        _rtb.MouseEnter += (_, _) => { _hover = true; Invalidate(); };
        _rtb.MouseLeave += (_, _) => { _hover = false; Invalidate(); };
        Controls.Add(_rtb);

        Resize += (_, _) => ApplyRegion();
        MouseEnter += (_, _) => { _hover = true; Invalidate(); };
        MouseLeave += (_, _) => { _hover = false; Invalidate(); };
    }

    private void ApplyRegion()
    {
        using var path = Draw.Round(new RectangleF(0, 0, Width, Height), 9f);
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }

    public void ApplyTheme()
    {
        var p = Theme.P;
        _rtb.BackColor = p.LogBg;
        _rtb.ForeColor = p.LogFg;
        Invalidate();
    }

    public void Append(string text, LogLevel level = LogLevel.Info, bool timestamp = true)
    {
        var p = Theme.P;
        var color = level switch
        {
            LogLevel.Ok => p.Success,
            LogLevel.Warn => p.Warn,
            LogLevel.Error => p.Error,
            LogLevel.Accent => p.GoldBright,
            _ => p.LogFg,
        };
        if (timestamp)
        {
            _rtb.SelectionStart = _rtb.TextLength;
            _rtb.SelectionLength = 0;
            _rtb.SelectionColor = p.LogMuted;
            _rtb.AppendText($"[{DateTime.Now:HH:mm:ss}] ");
        }
        _rtb.SelectionStart = _rtb.TextLength;
        _rtb.SelectionLength = 0;
        _rtb.SelectionColor = color;
        _rtb.AppendText(text + Environment.NewLine);
        _rtb.SelectionColor = p.LogFg;

        var lines = _rtb.Lines;
        if (lines.Length > MaxLines)
        {
            int cut = lines.Length - MaxLines;
            int idx = 0;
            for (int i = 0; i < cut; i++) idx += lines[i].Length + 1;
            _rtb.Select(0, idx);
            _rtb.SelectedText = "";
        }
        _rtb.SelectionStart = _rtb.TextLength;
        _rtb.ScrollToCaret();
    }

    public void ClearLog()
    {
        _rtb.Clear();
        ApplyTheme();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        const int pad = 8;
        _rtb.SetBounds(pad, pad, Math.Max(10, Width - pad * 2 - 2), Math.Max(10, Height - pad * 2));
        ApplyRegion();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = Theme.P;
        var r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        Draw.FillRound(g, r, 9f, p.LogBg);
        Draw.StrokeRound(g, r, 9f, Palette.A(_hover ? p.GoldLine : p.Hairline, p.Dark ? 210 : 190), 1f);
    }
}

public enum LogLevel { Info, Ok, Warn, Error, Accent }
