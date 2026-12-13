namespace S5A9LauncherUI.Controls;

/// <summary>换肤时由窗体统一驱动：控件只需要把内嵌子控件的颜色刷成当前 token。</summary>
public interface IThemed
{
    void ApplyTheme();
}
