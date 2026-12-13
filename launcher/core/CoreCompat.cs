// S5A9Launcher.Core —— 链接编译兼容层（只有本文件是新写的，Program.cs 一字未动）
//
// WinForms 的 ApplicationConfiguration.Initialize() 由 SDK 的 source generator 只对 WinExe 生成；
// Core 是 Library，所以这里补一个等价实现，让链接进来的 Program.Main 仍能编译。
// 注意：必须留在**全局命名空间** —— Program.cs 里是无命名空间的 Program 类，
// 调用的是未限定名的 ApplicationConfiguration.Initialize()。

using System;

/// <summary>与 WinForms 生成的 ApplicationConfiguration 等价的垫片（仅 Library 编译期需要）。</summary>
internal static class ApplicationConfiguration
{
    public static void Initialize()
    {
        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
    }
}
