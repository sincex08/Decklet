# Decklet 架构与决策记录（ARCHITECTURE）

每次会话动手前先读本文件；重大决策以 ADR 形式追加，不删旧条目。

## 分层

```
┌─────────────────────────────────────────────┐
│ Decklet.App (Avalonia 11 + Fluent主题)        │  UI：面板窗口、设置窗口、
│                                              │  装配（托盘/热键在 Platform）
├─────────────────────────────────────────────┤
│ Decklet.Platform (net10.0-windows)           │  Win32：前台窗口/UWP、SendInput、
│                                              │  NativeShell(消息窗口+托盘+菜单)、
│                                              │  DPI/定位、动作执行器
├─────────────────────────────────────────────┤
│ Decklet.Core (net10.0, 纯逻辑可测)           │  配置模型、场景匹配、按键/热键解析、
│                                              │  JSON 存储、种子数据、日志
└─────────────────────────────────────────────┘
依赖方向：App → Platform → Core（禁止反向）
```

- Core 不引用任何 Windows API，保证 xunit 可测。
- App 为 Avalonia 桌面应用（FluentTheme，跟随系统/深色/浅色三档 = `RequestedThemeVariant`）。
- 热键/托盘/右键菜单是框架无关的原生实现（Platform `NativeShell`：HWND_MESSAGE 消息窗口 + Shell_NotifyIcon），UI 框架只订阅事件——UI 栈可整体替换而 Platform/Core 不动。

## 数据流（唤起 → 执行）

```
WM_HOTKEY → PanelService.Toggle()
  → 重读配置(LoadAll)
  → Foreground.Get()（记录原窗口 hwnd；UWP 枚举子窗口取真实进程）
  → SceneMatcher.Match(进程名) → Scene
  → PanelWindow.ShowScene(卡组) → 定位到光标所在显示器工作区 → 显示
点击槽位 → PanelService.ExecuteAction
  → Hide 面板 → Task.Run(ActionExecutor.Execute)
  → sendKeys 类型：Focus.Restore(原hwnd) + 100ms → SendInput
  → 其他类型：直接 Process.Start / SendInput(text)
```

## 数据布局

见 README「数据与配置」。写入均为 临时文件 + 原子替换。首次运行种子数据写入全部三类文件。

## ADR

- **D1 技术栈**：~~C#/.NET 10 LTS + WPF~~ →（2026-11-02 修订，见 D20）C#/.NET 10 LTS + Avalonia。原理由：Win32 互操作资料充分；后因 UI 观感与布局不达预期、WPF-UI 试点失败（D20），换 Avalonia Fluent。
- **D2 托盘~~用 WinForms NotifyIcon~~** →（2026-11-02 修订）Platform `NativeShell`：HWND_MESSAGE 消息窗口 + Shell_NotifyIcon + CreatePopupMenu，框架无关（托盘菜单、气泡、热键 WM_HOTKEY 都派发到该窗口）。图标 = 纯像素数学生成 32x32 ICO（不依赖渲染栈），写临时文件后 LoadImage 加载（CreateIconFromResource 实测本机返回空句柄）。托盘右键菜单经 UI 派发器调度执行（**不在原生 WndProc 里跑 TrackPopupMenu**，嵌套消息泵会冲击 Avalonia 消息循环）。
- **D20 Avalonia 迁移（2026-11-02）**：UI 栈 WPF → Avalonia 11 + FluentTheme。动机：WPF 手写控件模板路线观感有上限，WPF-UI 试点仍不达标（导航/滚动条/布局）。迁移面 = App 层五个界面文件 + Program/App 装配；Core/Platform 零改动复用。附带：①热键/托盘抽到 Platform `NativeShell`，与 UI 框架解耦；②修复热键捕获 bug——设置窗口打开期间暂停全局热键（SuspendHotkey/ResumeHotkey），捕获框内按当前组合键不再触发面板；③设置窗口确认框/文件选择器改用 Avalonia StorageProvider + 自制 Dialogs（Avalonia 无 MessageBox）；④D15（WPF/WinForms 类型冲突别名）、D18（手写主题字典）随 WPF 退役失效；面板窗口沿用 D9 屏外先显定位策略，Avalonia 下 Position 为物理像素、×RenderScaling 换算。面板保持深色浮层不随主题。零第三方依赖约定按 D1 修订放宽为"轻量离线"（Avalonia 三个包均为纯本地）。
- **D21 崩溃自恢复 = 计划任务看门狗（2026-11-03）**：不设常驻监督进程——创建 Windows 计划任务 `Decklet Watchdog`（`schtasks /SC MINUTE /MO 1`，免管理员），每分钟执行 `Decklet.exe --watchdog-check`：以单实例互斥体判定主进程是否缺席（WaitOne(0) 拿到锁=没人运行），缺席则 `Process.Start` 静默拉起后立即退出；GUI 子系统运行无黑窗闪烁。权衡：恢复延迟最长约 1 分钟，换取零额外常驻进程/零常驻内存；用户主动"退出"时看门狗会在下一分钟把程序拉起来（预期内行为，彻底退出需关掉看门狗开关）。开关在设置通用页，随保存经 `Watchdog.SetEnabled` 创建/删除任务。托盘菜单另有「彻底退出（含看门狗）」：先删任务再退进程，普通"退出"保持"被看门狗拉回"语义便于自恢复验证。备选方案（独立 watchdog 进程、父子托管）因需维护退出联动而未采用。
- **D22 文件管理器目录源（2026-11-05）**：`FolderSource.GetForegroundFolder(hwnd)` 按前台进程名分派——`explorer` → Shell COM（D19）；`pulse` → 读 `%LOCALAPPDATA%\Pulse\session.json`（Pulse 无 UIA 树、无目录查询 IPC，但会把窗口矩形/活动标签/各 pane 路径实时落盘）。Pulse 解析策略：windows[] 按前台窗口矩形匹配（±8px，失败退 focusedWindow）→ activeTab 的 panes[] 路径按"叶子名出现在窗口标题"优先 → 兜底顶层 `path`；剥 `\\?\` 前缀，`Directory.Exists` 校验，虚拟位置为 null。session.json 写入频繁，读取带 3 次短重试。场景匹配层面把 `pulse.exe` 加入 explorer 场景（种子与用户配置均已加）；按键类动作（Alt+Up/Ctrl+Shift+N）依赖 Pulse 自身快捷键支持。
- **D3 动作 = 单动作一文件夹，而非"包级 manifest"**（对原计划的修正）：槽位布局属于场景（scenes.json），动作才能跨场景复用；"动作包" = 一组动作文件夹的 zip（v0.2 实现导入导出）。
- **D4 v0.1 前不用 git**：按用户要求，回退靠 `_snapshots/` 目录快照。v0.1 验收后再 git init。
- **D5 唤起方式 v0.1 用 RegisterHotKey**（消息驱动，稳定、无全局钩子开销）；鼠标中键拦截（WH_MOUSE_LL 低级钩子）留给 v0.3，那是本项目打磨重心，不与首版纠缠。
- **D6 UWP 识别**：前台进程为 ApplicationFrameHost 时，EnumChildWindows 找 `Windows.UI.Core.CoreWindow` 子窗口取真实应用进程名。
- **D7 焦点还原**：面板激活会抢走前台；sendKeys 执行前 SetForegroundWindow(原窗口)，失败时 AttachThreadInput 兜底，再等 100ms 注入。
- **D8 常驻稳定性**：UI 线程异常 Handler 吞掉并落日志不退出；后台动作全部 try/catch；日志 7 天自动清理。v0.2 加看门狗自重启。
- **D9 多显示器 DPI**：app.manifest 声明 PerMonitorV2；面板定位 = GetCursorPos → MonitorFromPoint → GetDpiForMonitor 换算 DIP → GetMonitorInfo 工作区钳制。首帧先透明，定位后再显示，避免闪跳。（2026-10-26 两次修正：① 透明手段盖不住重新 Show 时的滞留帧——隐藏期间 Opacity 变更不会被合成，Show() 会先把上次位置的旧帧呈出来闪一下，定位必须在 Show 之前完成；② 旧帧依然会合成在"新"位置闪一次——改为 Show 前先停到屏外坐标（-32000），滞留帧合成在屏外不可见，Render 回调内再 Background 级回调：定位到光标 + 恢复不透明度，此时前台缓冲已是新内容。）
- **D10 内联 PowerShell 用 -EncodedCommand（UTF-16 Base64）**：彻底规避引号/换行转义问题。
- **D11 配置热重载**：每次 Toggle 前重读（文件极小，成本可忽略），热键文本变化时自动重注册。不引入 FileSystemWatcher（少一个后台线程与竞态源）。
- **D12 设置窗口 = 内存副本 + 保存时整体落盘**：三页签（通用/场景/动作）都在克隆数据上编辑，"保存"写回全部配置文件并触发 ReloadFromDisk（热键差异自动重注册），"取消"丢弃。**"应用" = 与保存相同的落盘与重载，但不关闭窗口**，便于改一项应用一项（如换主题后立即看效果）；已应用的内容不再随"取消"回滚。动作删除 = 删文件夹，保存时自动从场景摘除引用并告知。
- **D13 种子升级语义**：内置动作目录"缺则补、永不覆盖"；scenes.json 以 `seedVersion` 字段区分——缺失或低于当前版本时一次性把缺失内置动作合并进默认场景并打标，之后视为用户自有配置永不再动（避免覆盖用户删除）。新增内置动作时 SeedData.Version+1 并加入默认场景。
- **D14 JSON 大小写策略**：写出 camelCase（PropertyNamingPolicy），读取 PropertyNameCaseInsensitive=true——手编文件（README 教 camelCase）与早期 PascalCase 文件都能读。教训：v0.1 曾只默认 PascalCase，README 示例会静默失效。
- **D15 WPF/WinForms 类型冲突**：两者同启时以 GlobalUsings.cs 集中做全局别名（Application/Button/Color/Brush/Orientation 等）；文件内如需另一侧类型则全限定。NativeMethods 对外公开，经别名 `Decklet.Platform.Win32.NativeMethods` 使用。
- **D16 动作包格式与导入策略**：包 = `<名称>.decklet.zip`，内含若干 `actions/<id>/` 文件夹（action.json + 附属文件）+ 可选 `pack.json`（包名/作者/版本，为将来动作包仓库铺路）。打包/解包是纯文件逻辑放 Core（可测）。导入先解压到数据目录**同卷**临时目录，逐动作校验（action.json 存在、可解析、id 与文件夹名一致）后 `Directory.Move` 原子合并；zip 条目名白名单校验拒绝 `..` 与非法字符（防 Zip Slip）。id 冲突默认跳过、可选整体覆盖——场景按 id 引用动作，静默改名会断引用。导入导出立即生效，不参与设置窗口"保存/取消"事务；未保存的新动作无磁盘文件不可导出。
- **D17 开机自启 = HKCU Run 键**：`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，值 `Decklet` = 带引号的 exe 全路径。免管理员、无需计划任务。**注册表是唯一事实源，不写 settings.json**（避免两处状态漂移）；设置窗口通用页 CheckBox 在"保存"时读写注册表，窗口打开时从注册表回填。便携模式坑：exe 移动后注册表路径失效 → 每次启动 `FixPathIfEnabled` 检测"已启用但路径不符"并静默校正。Run 键值的解析/比对是纯字符串逻辑放 Core（`AutostartEntry`，可测），注册表读写放 Platform。
- **D18 设置界面主题体系**：颜色全部抽成 App 级主题字典（`Themes/Dark.xaml`、`Themes/Light.xaml`），设置窗口样式一律 `{DynamicResource}` 引用，运行时换字典即全局换肤。三档：system（读 `HKCU\...\Themes\Personalize\AppsUseLightTheme`，失败按深色）/ dark / light，存 settings.json 的 `theme`，保存后经 `ApplyTheme` 即时生效。代码后置画笔（热键框合法/非法边框）用 `SetResourceReference` 跟随主题。**枚举命名避坑：.NET 10 WPF 新增 `System.Windows.ThemeMode`，本项目枚举叫 `UiTheme`**。启动时校验必需键齐全（DynamicResource 对缺失键不报错只回退默认色，会把问题藏住）。面板窗口是瞬时浮层，不做双主题、保持深色。系统主题探测在 Platform，值解析在 Core（可测）。
- **D19 openTerminal 智能目录动作**：`dirSource` = explorer / fixed / none。explorer 经 Shell COM `IShellWindows` 取前台资源管理器**活动标签**目录——必须在专用 STA 线程调用（2 秒超时防挂），Win11 多标签共享 HWND、`Document.Folder.Self.Path` 即活动标签路径；此电脑/快速访问等虚拟位置返回 null（气泡提示不支持）。`rules` 是每行「检测文件=指令」的多行文本，解析与匹配是 Core 纯逻辑（可测）。分流：0 命中托盘气泡、1 命中直接执行、**≥2 命中面板原地切换为指令选择页**（复用槽位交互：数字键/点击/方向键+回车，Esc 关闭不执行）。openTerminal **不经 `ActionExecutor.Execute` 直调**，由 PanelService 编排：解析在后台线程，结果回 UI 线程分流；选择页是通用基建，可供将来"动态候选"类动作复用。执行体：**命令经临时启动脚本执行**——cmd 生成 `%TEMP%\decklet-<id>.cmd`（`chcp 65001` + `title` + `echo 执行: xxx` + 命令 + `echo 完成（退出码 N）`），以 `/k call|/c call` 打开，窗口内可见"执行了什么、是否成功"；powershell 用 `-EncodedCommand` 执行同构的 Write-Host 包装脚本（keepOpen 加 `-NoExit`）；可选 elevated。**面板标题栏在资源管理器前台时补显"当前生效目录"**：面板先弹出，Shell COM 解析在后台完成后再回填（代际计数防旧结果串场），让用户点动作前就能确认 openTerminal 实际作用的目录。设置窗口对该类型动态生成专用规则表格（每行：检测文件/指令/管理员/保持窗口三态下拉，可增删；规则级覆盖未选时回落动作级默认）。**（2026-11-02 增补）** 规则文本行格式升级为 `检测文件=指令[|admin][|keep]`，标记从行尾剥离、大小写不敏感，Core 层 Parse/ToLine 互转可测；执行器 RunTerminal 接收整条 TerminalRule，规则级 admin/keep 优先于动作级参数。同轮全局表单易用性改造：布尔参数三态下拉（默认/true/false，未选不写入键）、引擎可编辑下拉（预置 powershell.exe/pwsh.exe）、标签自适应宽度（最长 220 + 省略号 + ToolTip）。

## 测试策略

- 单元测试覆盖 Core：热键/按键解析、场景匹配（进程名归一化、默认回落）、配置种子与读写。
- GUI/钩子/焦点行为无法自动化 → `TEST-CHECKLIST.md` 人工验收（每阶段交付时更新）。

## 目录

```
Decklet\
├── Decklet.slnx             # .NET 10 默认解决方案格式
├── src\Decklet.Core\        # 纯逻辑
├── src\Decklet.Platform\    # Win32 互操作 + NativeShell(消息窗口/托盘)
├── src\Decklet.App\         # Avalonia 主程序（AssemblyName=Decklet）
├── tests\Decklet.Core.Tests\
└── ~~_snapshots\~~           # 已随 git 启用退役（2026-11-02）
```
