# Decklet（快板）

> 本地优先、零联网、零遥测的 Windows 场景化动作面板。

Decklet 是一个开源的 Windows 效率工具：按下快捷键（后续版本支持鼠标中键），在光标处弹出一块"动作卡组"，**根据当前前台程序自动切换**对应动作，一键执行。灵感来自 [Quicker](https://getquicker.net/)，但做了彻底的取舍：

| | Quicker | Decklet |
|---|---|---|
| 动作编辑 | 可视化积木编辑器 | **动作即文件**（JSON + PowerShell 脚本，AI / 文本编辑器直接写） |
| 动作获取 | 云端动作市场 | 文件夹复制 / GitHub 仓库，天然离线 |
| 联网 | 市场、同步、部分动作 | **从不联网，没有任何网络代码** |
| 账号/遥测 | 有 | 无 |

## 功能

v0.1：

- 系统托盘常驻，`Ctrl+;` 唤起面板（可改）
- 按前台程序自动切换"场景"（浏览器 / 资源管理器 / 任意程序…）
- 六种动作类型：
  - `openUrl` 打开网址
  - `openFile` 打开文件 / 文件夹
  - `launchApp` 启动程序（支持管理员方式）
  - `runCommand` 执行命令
  - `sendKeys` 向原窗口发送按键组合
  - `powerShell` 运行内联或文件脚本
- 全部配置为本地 JSON，改完保存，下次唤起即生效（或托盘"重新加载配置"）

v0.2 新增：

- 可视化设置界面（托盘"设置…"）：通用 / 场景 / 动作 三页签，编辑在内存副本上进行，保存整体落盘
- 内置 CMD / PowerShell 终端动作（普通 + 管理员四种）
- 动作包导入导出（见下文"动作包"）
- 开机自启（设置通用页开关，免管理员；程序移动位置后自动跟随修正）
- 界面主题：跟随系统 / 深色 / 浅色（设置通用页切换，保存后立即生效）
- 崩溃自恢复：计划任务看门狗每分钟自检，进程不在就自动拉起（设置通用页开关，免管理员；托盘「彻底退出（含看门狗）」可一并关闭）
- `openTerminal` 智能目录动作：识别前台文件管理器（Windows 资源管理器 / Pulse）的当前目录，按规则（每行「检测文件=指令」）开终端执行——比如当前目录有 `nginx.exe` 就启动 Nginx，多个命中时面板内让你选

## 快速开始

需要 .NET 10 SDK（构建机）。运行依赖 Avalonia（三个本地 UI 包，无联网、无遥测）。

```powershell
dotnet build F:\C-Code\MySelf\Decklet\Decklet.slnx -c Release
F:\C-Code\MySelf\Decklet\src\Decklet.App\bin\Release\net10.0-windows\Decklet.exe
```

发布单文件便携版：

```powershell
dotnet publish F:\C-Code\MySelf\Decklet\src\Decklet.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o F:\C-Code\MySelf\Decklet\publish
```

## 数据与配置

数据目录按以下顺序解析：

1. 环境变量 `DECKLET_DATA` 指定的目录
2. exe 旁已存在 `data\` 目录（便携模式）
3. `%AppData%\Decklet`（默认）

```
<数据目录>\
├── settings.json        # 快捷键、面板外观
├── scenes.json          # 场景 → 进程匹配 → 动作卡组
├── actions\<id>\        # 每个动作一个文件夹
│   ├── action.json      # 动作定义（类型、参数、图标）
│   └── script.ps1       # 可选：脚本文件
└── logs\                # 运行日志（保留 7 天）
```

### 动作包（分享动作）

设置界面动作页可把动作打包成 `.decklet.zip` 分享：选中一个或多个动作（Ctrl+点击多选）→「导出所选…」。包内是若干 `actions/<id>/` 文件夹加一个可选的 `pack.json`（包名/作者/版本），对方在动作页点「导入包…」即可一键导入；动作 id 与现有冲突时会先询问"跳过"还是"覆盖"。导出的动作包可以直接发给别人，也可以托管在 GitHub 仓库里——这就是 Decklet 的"动作市场"。

### 改快捷键

两种方式任选：

1. 托盘右键 →「设置…」→ 通用页 → 点击快捷键输入框按下组合键 → 保存
2. 直接编辑 `settings.json`：

```json
{ "version": 1, "hotkey": "Ctrl+;", "theme": "system", "panel": { "columns": 6, "buttonSize": 80, "opacity": 0.97 } }
```

`theme` 可选 `system`（跟随系统）/ `dark` / `light`，也可以在设置窗口里切换。

支持修饰键 `Ctrl` `Alt` `Shift` `Win` + 字母 / 数字 / `F1`-`F12` / `;` `-` `=` `[` `]` `\` `,` `.` `/` `` ` `` 等键名。文件保存后在托盘点"重新加载配置"（或下次唤起面板时自动重载）。

### 加一个场景

`scenes.json` 中，`match.processNames` 匹配前台进程（大小写不敏感，带不带 `.exe` 都行）；`actions` 是动作 id 的有序卡组；**匹配表为空的场景是默认场景**，所有未命中的程序都会落到它：

```json
{
  "version": 1,
  "scenes": [
    { "id": "browser", "name": "浏览器", "match": { "processNames": ["chrome.exe", "msedge.exe", "firefox.exe"] },
      "actions": ["browser-reopen-tab", "browser-new-tab"] },
    { "id": "global", "name": "全局", "match": { "processNames": [] },
      "actions": ["open-downloads", "open-github"] }
  ]
}
```

### 加一个动作

新建 `actions\my-action\action.json`：

```json
{
  "id": "my-action",
  "name": "打开临时目录",
  "icon": "🗂",
  "type": "openFile",
  "params": { "path": "%TEMP%" }
}
```

然后在任意场景的 `actions` 数组里加入 `"my-action"` 即可。各类型参数见 `SPEC.md` 附录。

`openTerminal` 的动作文件示例（在资源管理器当前目录按文件识别开终端）：

```json
{
  "id": "run-project",
  "name": "启动当前项目",
  "icon": "▶",
  "type": "openTerminal",
  "params": {
    "shell": "cmd",
    "dirSource": "explorer",
    "rules": "package.json=npm run dev\npackage.json=npm test\ndocker-compose.yml=docker compose up -d",
    "keepOpen": "true"
  }
}
```

规则按行书写、按顺序匹配；**同一检测文件可以配多行**（比如 `package.json` 同时给出 dev/test 两条命令），目录里命中多条时会弹面板让你选。某条规则需要管理员或执行后保留窗口，在行尾加 `|admin` / `|keep`（如 `nginx.exe=start /b nginx.exe|admin`），只作用于该条。

## 路线图

- v0.1 ✅ 快捷键面板 + 场景 + 六种动作
- v0.2 ✅ 设置界面、内置终端动作、动作包导入导出、开机自启、崩溃自恢复（看门狗）
- v0.3 鼠标中键/长按唤起、光标跟随、按应用黑名单
- v1.0 正式开源发布（双语 README、发布包）
- 远期 剪贴板历史、文本缩写、"自然语言 → 动作"生成向导、资源管理器"在此处打开终端"

## 许可

MIT。Windows 品牌与第三方商标归各自所有者；本项目与 Quicker 无隶属关系。

## 已知边界（诚实声明）

- 面向个人自用与极客分享；分发时因使用全局快捷键 + 按键注入 + 脚本执行，**可能被杀毒软件误报**（这是此类工具的通病），介意者请自行审查代码后从源码构建。
- 不支持游戏反作弊场景、不感知浏览器标签页内容（那是浏览器扩展的地盘）。
- 对以管理员身份运行的前台窗口发送按键时，Decklet 自身也需以管理员运行（右键 → 以管理员身份运行）。
