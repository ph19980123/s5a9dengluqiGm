// 只读目录浏览窗口 —— v1.22.1
//
// 为什么不用 explorer.exe：本机（Win10 精简 / 受限账户）从进程里拉起 explorer 会直接
// 0xc0000142（"应用程序无法正常启动"），弹一堆系统错误框。所以「打开目录」改成自己画一个
// 只读窗口：列名称/大小/修改时间，双击 exe/zip 用 Process.Start 打开**文件**（这条在本机正常），
// 双击子目录就地进入。彻底不碰系统 shell。

using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

namespace S5A9Gen;

internal sealed class DirBrowserForm : Form
{
    private readonly string _dir;
    private readonly ListView _list;
    private readonly Label _status;
    private readonly TextBox _path;
    private readonly Button _btnEnter;
    private readonly Button _btnCopy;

    private DirBrowserForm(string dir, string title)
    {
        _dir = dir;
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        Width = 880;
        Height = 580;
        MinimumSize = new Size(620, 420);
        BackColor = Color.FromArgb(23, 22, 27);
        ForeColor = Color.FromArgb(232, 228, 220);
        Font = new Font("Microsoft YaHei UI", 9F);
        MinimizeBox = false;
        ShowIcon = false;

        _path = new TextBox
        {
            Dock = DockStyle.Top,
            ReadOnly = true,
            Text = dir,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(32, 31, 38),
            ForeColor = Color.FromArgb(226, 214, 196),
            Margin = new Padding(0),
        };

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(26, 25, 31),
            ForeColor = Color.FromArgb(232, 228, 220),
        };
        _list.Columns.Add("名称", 420);
        _list.Columns.Add("大小", 110, HorizontalAlignment.Right);
        _list.Columns.Add("修改时间", 150);
        _list.DoubleClick += (_, _) => ActivateSelected();

        _status = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 26,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(176, 172, 164),
            Padding = new Padding(4, 0, 0, 0),
        };

        var bar = new Panel { Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(0, 8, 0, 8) };
        _btnEnter = MkBtn("进入选中子目录", 132);
        _btnEnter.Location = new Point(0, 8);
        _btnEnter.Click += (_, _) => ActivateSelected();
        _btnCopy = MkBtn("复制路径", 96);
        _btnCopy.Location = new Point(142, 8);
        _btnCopy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(_path.Text);
                _status.Text = "路径已复制：" + _path.Text;
            }
            catch (Exception ex)
            {
                _status.Text = "复制失败：" + ex.Message;
            }
        };
        var btnRefresh = MkBtn("刷新", 72);
        btnRefresh.Location = new Point(248, 8);
        btnRefresh.Click += (_, _) => Reload();
        var btnClose = MkBtn("关闭", 72);
        btnClose.Location = new Point(330, 8);
        btnClose.Click += (_, _) => Close();
        bar.Controls.Add(_btnEnter);
        bar.Controls.Add(_btnCopy);
        bar.Controls.Add(btnRefresh);
        bar.Controls.Add(btnClose);

        var pad = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 10, 12, 6) };
        pad.Controls.Add(_list);
        pad.Controls.Add(_path);
        var pathPad = new Panel { Dock = DockStyle.Top, Height = 30, Padding = new Padding(0, 0, 0, 4) };
        pathPad.Controls.Add(new Label { Dock = DockStyle.Top, Text = "目录：", Height = 20, ForeColor = Color.FromArgb(176, 172, 164) });
        pad.Controls.Add(pathPad);
        _path.BringToFront();

        Controls.Add(pad);
        Controls.Add(_status);
        Controls.Add(bar);

        Reload();
    }

    private static Button MkBtn(string text, int w) => new()
    {
        Text = text,
        Width = w,
        Height = 28,
        FlatStyle = FlatStyle.Flat,
        BackColor = Color.FromArgb(48, 46, 55),
        ForeColor = Color.FromArgb(236, 232, 224),
        FlatAppearance = { BorderSize = 0 },
    };

    /// <summary>弹一个只读目录窗口。目录不存在时只显示提示，不抛异常、不弹系统框。</summary>
    internal static void ShowDir(IWin32Window? owner, string dir, string title)
    {
        using var f = new DirBrowserForm(dir, title);
        if (owner is null) f.ShowDialog();
        else f.ShowDialog(owner);
    }

    private void Reload()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        var subs = 0;
        var files = 0;
        try
        {
            if (!Directory.Exists(_dir))
            {
                _status.Text = "目录不存在：" + _dir;
                return;
            }
            foreach (var d in Directory.GetDirectories(_dir))
            {
                var di = new DirectoryInfo(d);
                var it = new ListViewItem(di.Name) { ForeColor = Color.FromArgb(226, 200, 150) };
                it.SubItems.Add("<目录>");
                it.SubItems.Add(Stamp(di.LastWriteTime));
                _list.Items.Add(it);
                subs++;
            }
            foreach (var f in Directory.GetFiles(_dir))
            {
                var fi = new FileInfo(f);
                var it = new ListViewItem(fi.Name);
                it.SubItems.Add(FmtSize(fi.Length));
                it.SubItems.Add(Stamp(fi.LastWriteTime));
                _list.Items.Add(it);
                files++;
            }
            _status.Text = string.Format(CultureInfo.InvariantCulture,
                "共 {0} 个子目录、{1} 个文件{2}", subs, files,
                File.Exists(Path.Combine(_dir, "package.json")) || File.Exists(Path.Combine(_dir, "pack.json"))
                    ? "（这里看着像生成出来的品牌包）" : "");
        }
        catch (Exception ex)
        {
            _status.Text = "读目录失败：" + ex.Message;
        }
        finally
        {
            _list.EndUpdate();
        }
    }

    private void ActivateSelected()
    {
        if (_list.SelectedItems.Count == 0)
        {
            _status.Text = "先选中一个子目录或文件";
            return;
        }
        var name = _list.SelectedItems[0].Text;
        var full = Path.Combine(_path.Text, name);
        try
        {
            if (Directory.Exists(full))
            {
                var dlg = new DirBrowserForm(full, Text + " › " + name);
                dlg.ShowDialog(this);
                dlg.Dispose();
                Reload();
                return;
            }
            if (File.Exists(full))
            {
                // 打开“文件”走 shell 关联（本机正常）；打开“目录”一律不调 shell，改用本窗口内进入
                Process.Start(new ProcessStartInfo { FileName = full, UseShellExecute = true });
                _status.Text = "已交给系统打开文件：" + name;
                return;
            }
            _status.Text = "选中项已不存在：" + full;
        }
        catch (Exception ex)
        {
            _status.Text = "打开失败：" + ex.Message;
        }
    }

    private static string FmtSize(long n)
    {
        if (n < 1024) return n.ToString(CultureInfo.InvariantCulture) + " B";
        if (n < 1024L * 1024) return (n / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        if (n < 1024L * 1024 * 1024) return (n / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        return (n / 1024.0 / 1024.0 / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
    }

    private static string Stamp(DateTime t) => t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
