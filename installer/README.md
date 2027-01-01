# Decklet 安装包

`Decklet.iss` 是 [Inno Setup](https://jrsoftware.org/isinfo.php) 脚本，由仓库根目录的 `build-installer.ps1` 调用。
产物：`installer\out\Decklet-Setup-<版本>.exe`。默认是 **self-contained** 安装包（1.0.4 约 72.5 MB，
解压后约 104 MB）：自带 .NET 10 Desktop Runtime 与 WPF 原生库，目标机器不需要预装 .NET。
单文件内的托管程序集做了压缩，启动时要先解压，因此首次启动会比依赖运行时版稍慢。

## 构建

```powershell
winget install JRSoftware.InnoSetup          # Inno Setup 6.5+，装到 %LOCALAPPDATA%\Programs\Inno Setup 6
# 简体中文语言包（非官方，Inno 不自带）：下载后放到 Inno Setup 目录的 Languages\ 下，保存为 UTF-8 with BOM
#   https://raw.githubusercontent.com/jrsoftware/issrc/is-6_7_3/Files/Languages/Unofficial/ChineseSimplified.isl
#   → %LOCALAPPDATA%\Programs\Inno Setup 6\Languages\ChineseSimplified.isl

.\build-installer.ps1                     # 发布自包含版（publish-self-contained）+ 打包插件 + 编译安装包
.\build-installer.ps1 -SkipPublish        # 只重新编译安装包（改 .iss 后用）
.\build-installer.ps1 -FrameworkDependent # 可选：较小的依赖运行时版（约 11 MB，不捆绑 .NET）
```

版本号来自 `src/Decklet.App/Decklet.App.csproj` 的 `<Version>`（必须三段 `a.b.c`）。

## 发布新版本

由 GitHub Actions 构建，本机不用装 Inno Setup（`.github\workflows\`）：

| 做什么 | 怎么触发 | 产物 |
|---|---|---|
| 发布主程序 | 改 `Decklet.App.csproj` 的 `<Version>` → 提交 → 推 tag `v<版本>`（必须与 `<Version>` 一致，否则构建失败） | Release `v<版本>`，附件 `Decklet-Setup-<版本>.exe` |
| 发布插件 | 改各插件 `plugin.json` 的 `version` → 提交 → 推 tag `plugins-v<任意序号>`，或 Actions 页手动运行 | 滚动 Release `plugins`：`index.json` + 各插件 zip（旧 zip 会被替换） |

```powershell
git tag -a v1.0.4 -m "Decklet 1.0.4"; git push origin v1.0.4
git tag -a plugins-v3 -m "插件更新";     git push origin plugins-v3
```

应用内更新读取的就是这两个 Release：主程序读 `releases/latest` 里名为 `Decklet-Setup-<版本>.exe` 的附件（校验 GitHub 给的 sha256 `digest`），
插件读 `releases/download/plugins/index.json`（每项带 sha256 与最低主程序版本）。所以 Release 必须是公开仓库的非预发布版本，且附件名不能改。

## 安装行为

| 项目 | 取值 |
|---|---|
| 安装范围 | per-user，不需要管理员，不写 HKLM |
| 安装目录 | 默认 `%LOCALAPPDATA%\Programs\Decklet`；每次都显示"选择安装目录"页可改到任意目录（如 `F:\T-Tools\Decklet`），升级时预填上次目录（改了就装到新目录，旧目录的文件先卸载）；也可用 `/DIR="x:\path"` 指定 |
| 选项 | 桌面快捷方式（默认不勾）、开机自启（默认勾，写 `HKCU\...\Run\Decklet`） |
| 快捷方式 | 开始菜单：Decklet、Decklet 设置（`--settings`） |
| 依赖 | 默认自带 .NET 10 Desktop Runtime 与 WPF 原生库，无需另装 .NET。只有 `-FrameworkDependent` 构建才依赖已安装的 .NET 10 Desktop Runtime；缺失时由向导从微软官方 `aka.ms` 直链下载并静默安装，需联网 |
| 升级 | 同 AppId，默认沿用上次安装目录（目录页可改）；若上次取消"开机自启"，会清掉上次写入的 Run 值 |
| 卸载 | 先向运行中的实例发 `Decklet.exe --exit` 等其退出，再删文件/注册表/快捷方式；`%APPDATA%\Decklet`（设置、日志、插件、蓝牙配置）保留 |

### 运行时检测顺序（仅 `-FrameworkDependent` 构建）

`DOTNET_ROOT` → 注册表 `HKLM\SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedhost\Path` → `C:\Program Files\dotnet` → `%LOCALAPPDATA%\Microsoft\dotnet`，
任一根目录下存在 `shared\Microsoft.WindowsDesktop.App\<主版本.次版本.补丁>\PresentationFramework.dll` 即视为已安装
（共享框架目录里没有 `Microsoft.WindowsDesktop.App.dll`，不能用它判断）。

### 静默安装 / 卸载

```powershell
Decklet-Setup-1.0.4.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TASKS="autostart,desktopicon" /LOG="$env:TEMP\decklet-setup.log"
"%LOCALAPPDATA%\Programs\Decklet\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
```

注意：开关拼写是 `/VERYSILENT`。`/TASKS=` 里 `!autostart` 表示取消该任务。自包含版的静默安装不需要联网；
可选的 framework-dependent 版缺运行时时，静默模式会自动下载安装（不弹确认）。
PowerShell 下带 `/DIR=` 时要把整个参数括起来：`"/DIR=F:\T-Tools\Decklet"`（`Start-Process -ArgumentList '/DIR="F:\x"'` 这种写法会把引号传坏，安装器以退出码 1 失败）。

## 调试"缺运行时"分支（仅 framework-dependent 构建）

不用卸载本机的 .NET，用 ISPP 宏覆盖编译一个 framework-dependent 测试包即可（先确保存在
`publish-framework-dependent`，可运行 `.\build-installer.ps1 -FrameworkDependent` 生成；
下面的临时编译不会覆盖正式产物）：

```powershell
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" /DAppVersion=1.0.4 /DSourceDir=..\publish-framework-dependent `
    /DFrameworkDependent /DRuntimeMajor=99 "/DRuntimeUrl=https://invalid.invalid/runtime.exe" `
    /Oout-test /FDecklet-Setup-test Decklet.iss
```

`RuntimeMajor=99` 让检测必失败；无效 URL 让下载失败并中止安装（什么都不写）。换回真实 URL 即可测试完整下载安装流程。
自包含版不包含这段运行时检测代码，也没有安装前下载步骤。
