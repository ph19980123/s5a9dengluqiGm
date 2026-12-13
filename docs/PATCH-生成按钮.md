# PATCH — 主登录器加「生成登录器」按钮

> 目标：在 `S5A9Launcher`（v1.8）「操作」卡片**第二行末尾**加一个 `生成登录器` 按钮，点了直接拉起
> `S5A9Gen.exe`（品牌生成器），不改动现有 `720×706 → 860×932` 皮肤布局的任何一个坐标。
>
> 行号基准：`S5A9Launcher\Program.cs` @ 2026-12-10 22:31（3060 行，v1.8 改造进行中）。
> v1.8 还在改这个文件，**请按下面的"锚点"定位，不要只认行号**；锚点用的是唯一出现的原文片段。

---

## 0. 为什么按钮放这里（布局论证，先看再动手）

`Program.cs:1976` 的 `Card()` 把每张卡固定成 `732 × h` 贴在 `x = 64` 上，`LayoutAll()`（`Program.cs:2045`）
只做两件事：整卡按 `_ox` 左右居中、按 DPI 比例缩放。**卡片内部的按钮坐标是卡片局部坐标，与窗口 720/860 无关**，
所以往卡片里加一个固定尺寸的按钮，不会影响最小窗口（720×830）到默认窗口（860×976）的任何表现。

「操作」卡片现状（`Program.cs:1900-1929`）：

```
Card(_cardOps, 552, 172);          // 卡片：高 172，内部三行按钮
第 1 行  y=40   h=34 : 测试连接 18  · 保存配置 150 · 检查客户端 268 · 开始游戏 400(w314)   → 占到 x=714
第 2 行  y=84   h=30 : 注册账号 18  · 改密 136 · GM 网页 240 · GM 设置 358(w110)          → 占到 x=468 ← 空 476..714
第 3 行  y=122  h=30 : 打开客户端目录 18(w150) · 验证登录 176(w110) · 提示文字 296(w418)   → 占到 x=714
```

第二行右边有 **476 → 714 共 238px 空位**，新按钮占 `476..586`，与「GM 设置」同宽 110、间隔 8px，
右端还留 128px 余量（以后再加一个按钮也不会挤到第三行）。**卡片高度 172 不变、第三行不动、卡片位置不变。**

---

## 1. 字段声明（插在 `_btnProbe` 之后）

**锚点**（`Program.cs:1684`）：

```csharp
    private readonly S5A9LauncherUI.Controls.SkinButton _btnProbe = new();
```

**改成**：

```csharp
    private readonly S5A9LauncherUI.Controls.SkinButton _btnProbe = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnGen = new();       // v1.8：生成登录器
```

---

## 2. 按钮本体（插在「操作」卡片第三行之前）

**锚点**（`Program.cs:1926-1929` 这一段的结尾；也就是 `验证登录` 之后、`hint` 之前）：

```csharp
        Btn(_btnProbe, "验证登录", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.Terminal, 176, 122, 110, 30, "verifyBtn");
        _btnProbe.Click += (_, _) => BeginInvoke(new Action(() => _ = ProbeLoginAsync()));
        var hint = Lbl(_cardOps, "验证登录＝只向 15101 做一次原生握手，不改账号数据", 296, 126, 418, "probeHint");
```

**改成**（新增 3 行 + 保持原有 3 行不动，新按钮坐标 `476, 84, 110, 30` = 第二行末尾）：

```csharp
        Btn(_btnProbe, "验证登录", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.Terminal, 176, 122, 110, 30, "verifyBtn");
        _btnProbe.Click += (_, _) => BeginInvoke(new Action(() => _ = ProbeLoginAsync()));
        var hint = Lbl(_cardOps, "验证登录＝只向 15101 做一次原生握手，不改账号数据", 296, 126, 418, "probeHint");
        hint.Font = S5A9LauncherUI.Fonts.Tiny;

        // v1.8：生成登录器（S5A9Gen）—— 放在「操作」卡片第二行末尾，第二行 468 之后还有 238px 空位
        Btn(_btnGen, "生成登录器", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.Diamond, 476, 84, 110, 30, "genBtn");
        _btnGen.Click += (_, _) => BeginInvoke(new Action(OpenGenerator));
```

> 说明：
> * `Btn(...)` 是 `Program.cs:2032` 的落位助手，签名 `Btn(SkinButton b, string text, BtnRole role, Glyph glyph, int x, int y, int w, int h, string name)`；
>   它会把 `Name` 和 `AccessibleName` 都设成 `"genBtn"`，UIA 脚本能直接按名字点到。
> * `BeginInvoke(...)`：与 `注册账号/改密/验证登录` 保持一致，点击处理器立刻返回，避免 UIA `Invoke` 卡住。
> * 想更"高级"的图标就把 `Glyph.Diamond` 换成 `Glyph.Wand`（见第 5 节），不换也能用。

---

## 3. 拉起生成器的实现（插在「GM 网页」区块之前）

**锚点**（`Program.cs:2876-2878`）：

```csharp
        SyncGmUrl();
    }

    // ---------------------------------------------------------------- GM 网页
```

**在 `// ---- GM 网页` 注释之前插入两个方法**：

```csharp
    // ---------------------------------------------------------------- 生成登录器（S5A9Gen）

    /// <summary>
    /// 找 S5A9Gen.exe：① 登录器同目录（交付包形态）② 仓库里的构建/发布目录（开发形态）。
    /// 生成器必须能读到它自己旁边的 payload\ 目录，所以一律用"exe 所在目录"当工作目录。
    /// </summary>
    private static string? ResolveGeneratorPath()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var candidates = new[]
        {
            Path.Combine(baseDir, "S5A9Gen.exe"),
            Path.Combine(baseDir, "gen", "S5A9Gen.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "S5A9Gen", "bin", "Release", "net10.0-windows", "win-x64", "S5A9Gen.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "S5A9Gen", "bin", "Release", "net10.0-windows", "win-x64", "S5A9Gen.exe")),
        };
        foreach (var p in candidates)
            if (File.Exists(p)) return p;
        return null;
    }

    private void OpenGenerator()
    {
        try
        {
            var exe = ResolveGeneratorPath();
            if (exe == null)
            {
                SetStatus("没找到 S5A9Gen.exe（放在登录器同目录，或用 dotnet build 出来的 S5A9Gen\\bin\\Release\\…）", BadColor);
                Log("生成登录器：没找到 S5A9Gen.exe");
                return;
            }
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
            using var proc = System.Diagnostics.Process.Start(psi);
            SetStatus("已打开生成器：" + exe, OkColor);
            Log("生成登录器：已拉起 " + exe);
        }
        catch (Exception ex)
        {
            SetStatus("打开生成器失败：" + ex.Message, BadColor);
            Log("生成登录器失败：" + ex);
        }
    }
```

> * `SetStatus(string text, Color color)` 在 `Program.cs:2145`，`Log(string)` 在 `Program.cs:3052` —— 与现有代码同一对助手，不要另造。
> * 颜色直接用 `LauncherForm` 里已有的 `OkColor` / `WarnColor` / `BadColor` / `MutedColor`（现有 `SetStatus(...)` 调用都是这么写的，
>   别去碰 `S5A9LauncherUI.Theme.P`）。
> * 若想连"生成完自动刷新登录器"一起做，把 `Process.Start` 换成 `WaitForExitAsync()` 后再调 `_ = CheckClientAsync()`；**默认不要做**，
>   生成器要填一堆参数，阻塞式等待体验更差。
> * 若想连"生成完自动刷新登录器"一起做，把 `Process.Start` 换成 `psi.WaitForExit()` 的异步版本在生成器退出后调 `_ = CheckClientAsync()`；**默认不要做**，生成器要填一堆参数，阻塞式等待体验更差。

---

## 4. csproj 改动（二选一，推荐 A）

### A. 把生成器产物带到登录器旁边（推荐；不引入编译期依赖）

`S5A9Launcher.csproj` 现在只有一段 `wallpaper\**` 拷贝（`S5A9Launcher.csproj:26-30`）。在它**后面**追加：

```xml
  <!-- v1.8：把品牌生成器（S5A9Gen）的构建产物放到登录器旁边，[生成登录器] 按钮直接拉起 -->
  <ItemGroup Condition="Exists('$(MSBuildThisFileDirectory)..\S5A9Gen\bin\Release\net10.0-windows\win-x64\S5A9Gen.exe')">
    <None Include="..\S5A9Gen\bin\Release\net10.0-windows\win-x64\S5A9Gen.exe"
          Link="gen\S5A9Gen.exe" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
    <None Include="..\S5A9Gen\bin\Release\net10.0-windows\win-x64\payload\**\*.*"
          Link="gen\payload\%(RecursiveDir)%(Filename)%(Extension)"
          CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
  </ItemGroup>
```

要点：

* `Link="gen\..."` 让产物落到 `bin\...\gen\S5A9Gen.exe` + `gen\payload\`，与 `ResolveGeneratorPath()` 的第 2 个候选（`baseDir\gen\S5A9Gen.exe`）对上；
* **`payload\` 必须整目录跟着走**：生成器靠 `payload\` 里的 `S5A9Launcher.exe` / `S5A9Launcher.Web.exe` / `payload\ui\*` 出包，少了就是"生成失败：找不到素材"；
* `CopyToPublishDirectory` 让 `dotnet publish`（单文件）旁边也有 `gen\`（单文件 exe 不能把 gen 打进包，只能并列输出）；
* 若生成器用**单文件发布版**（`_pub\gen-single\S5A9Gen.exe` 49,430,430 B + `payload\` 244 个文件），把上面的 `Include` 直接指向发布目录即可（`ExcludeFromSingleFile=true` 保证 payload 在 exe 外面）。

### B. 用 ProjectReference 只保证"构建顺序"，不引用程序集（不推荐但可用）

```xml
  <ItemGroup>
    <ProjectReference Include="..\S5A9Gen\S5A9Gen.csproj">
      <ReferenceOutputAssembly>false</ReferenceOutputAssembly>   <!-- 不把生成器的类型编进登录器 -->
      <Private>false</Private>
      <SkipGetTargetFrameworkProperties>true</SkipGetTargetFrameworkProperties>
    </ProjectReference>
  </ItemGroup>
```

只用它来"先构建 S5A9Gen 再构建登录器"；产物拷贝仍然要写在 A 的 `ItemGroup` 里。
**不要**直接 `ProjectReference` + 引用类型（`ReferenceOutputAssembly=true`）：那会把 WinForms + Authenticode + 4 个生成器源文件
一起并进登录器，登录器从 1 个 exe 变成依赖链，且生成的 exe 与登录器签名/版本会互相牵连。

---

## 5. 图标资源位置（按钮图标是画出来的，不是图片）

主登录器**没有任何 .ico / png 资源参与控件绘制**：全部图标都是在 `Glyphs.Paint()` 里手绘 16×16 网格
（`S5A9LauncherUI\Theme\Glyphs.cs:18` 起 `switch (kind)`）。所以「生成登录器」按钮的图标有两种做法：

* **不动代码**（默认，本补丁采用）：用现成的 `S5A9LauncherUI.Glyph.Diamond`（菱形/宝石，视觉上等于"出包/品牌"），
  枚举定义在 `S5A9LauncherUI\Theme\Glyphs.cs:5-12`。
* **加一个"魔杖"图标**（可选）：`Glyph` 枚举加一个成员，并在 `Glyphs.Paint` 的 `switch` 里加一个 `case`。
  **项目里有两份同名文件，必须同步改**（登录器把 UI 源码直接编进来，`S5A9LauncherUI` 项目是一份镜像）：
  * `D:\deepseek work\launcher\S5A9LauncherUI\Theme\Glyphs.cs`
  * `D:\deepseek work\launcher\S5A9Launcher\Skin\Theme\Glyphs.cs`

  ```csharp
  // 枚举里加（放在 Diamond 旁边）
  Wand,

  // Glyphs.Paint 的 switch 里加
  case Glyph.Wand:
  {
      g.DrawLine(pen, P(3, 13f), P(10.5f, 5.5f));           // 杖身（斜线）
      g.DrawEllipse(pen, R(9.2f, 2.2f, 4.2f, 4.2f));        // 杖头圆
      g.DrawLine(pen, P(11.3f, 1.2f), P(11.3f, 1.9f));      // 三根小芒
      g.DrawLine(pen, P(13.4f, 4.3f), P(14.1f, 4.3f));
      g.DrawLine(pen, P(13f, 1.6f), P(13.6f, 2.2f));
      break;
  }
  ```

* 产品侧的品牌图标（**不是**按钮用的）：`D:\deepseek work\launcher\S5A9Gen\payload\app.ico`（62,080 B，7 个尺寸 → group 32512），
  生成器会把它打进生成的 `S5A9Launcher.exe`。主登录器自己的 exe 不设 `ApplicationIcon`：图标由生成器在出包时改写资源
  （`S5A9Gen\ResourcePatcher.cs`），所以**不要**在主 csproj 里加 `<ApplicationIcon>`，否则和生成器的资源改写打架。

---

## 6. 合入步骤

1. 第 1 节：加 `_btnGen` 字段（锚点 `_btnProbe` 声明）。
2. 第 2 节：在「操作」卡片第二行末尾加按钮（坐标 `476, 84, 110, 30`）。
3. 第 3 节：加 `ResolveGeneratorPath()` + `OpenGenerator()`（插在 GM 网页区块之前）。
4. 第 4 节：csproj 追加 `gen\` 拷贝（方案 A）。
5. `dotnet build -c Release`（`Directory.Build.targets` 会自动签名并校验，签名不是 Valid 会直接让构建失败）。
6. `dotnet run` 或直接跑 `bin\Release\net10.0-windows\win-x64\S5A9Launcher.exe`：
   * 目视：「操作」卡片第二行出现 `生成登录器`，右侧留白不变，窗口拉到 720×830 与 860×976 都不叠不压；
   * 点击：弹出 `S5A9 登录器生成器` 窗口，标题栏无「未签名」提示，状态栏出现 `已打开生成器：gen\S5A9Gen.exe`；
   * 没放 `S5A9Gen.exe` 时：状态栏红字 `没找到 S5A9Gen.exe（…）`，**不能崩**。
7. UIA 回归（v1.8 的验收脚本可直接用）：`AccessibleName = "genBtn"` → 按名字 Invoke 一次，断言生成器进程出现。

## 7. 注意事项（合入时最容易踩的三件事）

1. **`_cardOps` 高度是 172、`_cardLog` 在 y=732**：新按钮只能塞在第二行 `y=84`（或第三行空位），
   不要把按钮放到 `y > 130` 或把卡片撑高，否则会和「运行日志」卡片重叠（`Program.cs:1903` / `1934`）。
2. **第二行不要挤占 476 以前的坐标**：`注册账号 / 改密 / GM 网页 / GM 设置` 是等距排到 468，
   插进 468 左边会把「GM 设置」挤歪。
3. **`Program.cs` 正被 v1.8 改动**：上面的行号会漂。锚点字符串（`_btnProbe` 声明、`verifyBtn` 那三行、`// ---- GM 网页` 注释）
   在文件里唯一，按锚点插入即可；插入后 `dotnet build` 出现"重复定义 `_btnGen`"就说明有人已经加过，放弃第 1 节。
