# Decklet 安装包

`Decklet.iss` 是 [Inno Setup](https://jrsoftware.org/isinfo.php) 脚本，由仓库根目录的 `build-installer.ps1` 调用。
产物：`installer\out\Decklet-Setup-<版本>.exe`（约 11 MB，framework-dependent，不捆绑 .NET 运行时）。

## 构建

```powershell
winget install JRSoftware.InnoSetup          # Inno Setup 6.5+，装到 %LOCALAPPDATA%\Programs\Inno Setup 6
# 简体中文语言包（非官方，Inno 不自带）：下载后放到 Inno Setup 目录的 Languages\ 下，保存为 UTF-8 with BOM
#   https://raw.githubusercontent.com/jrsoftware/issrc/is-6_7_3/Files/Languages/Unofficial/ChineseSimplified.isl
#   → %LOCALAPPDATA%\Programs\Inno Setup 6\Languages\ChineseSimplified.isl

.\build-installer.ps1              # 发布 + 打包插件 + 编译安装包
.\build-installer.ps1 -SkipPublish # 只重新编译安装包（改 .iss 后用）
```

版本号来自 `src/Decklet.App/Decklet.App.csproj` 的 `<Version>`（必须三段 `a.b.c`）。

## 发布新版本

由 GitHub Actions 构建，本机不用装 Inno Setup（`.github\workflows\`）：

| 做什么 | 怎么触发 | 产物 |
|---|---|---|
| 发布主程序 | 改 `Decklet.App.csproj` 的 `<Version>` → 在 `docs/releases/v<版本>.md` 写更新说明 → 提交 → 推 tag `v<版本>`（必须与 `<Version>` 一致，否则构建失败） | Release `v<版本>`，附件 `Decklet-Setup-<版本>.exe` |
| 发布插件 | 改各插件 `plugin.json` 的 `version` → 提交 → 推 tag `plugins-v<任意序号>`，或 Actions 页手动运行 | 滚动 Release `plugins`：`index.json` + 各插件 zip（旧 zip 会被替换） |

```powershell
git tag -a v1.0.3 -m "Decklet 1.0.3"; git push origin v1.0.3
git tag -a plugins-v2 -m "插件更新";     git push origin plugins-v2
```

应用内更新读取的就是这两个 Release：主程序读 `releases/latest` 里名为 `Decklet-Setup-<版本>.exe` 的附件（校验 GitHub 给的 sha256 `digest`），
插件读 `releases/download/plugins/index.json`（每项带 sha256 与最低主程序版本）。所以 Release 必须是公开仓库的非预发布版本，且附件名不能改。

Release 说明必须言简意赅：只写 `## 新增功能` 和 `## 修复内容` 两个模块，逐条用 `1.` `2.` 编号，每条一句话说清重点。

## 安装行为

| 项目 | 取值 |
|---|---|
| 安装范围 | per-user，不需要管理员，不写 HKLM |
| 安装目录 | 默认 `%LOCALAPPDATA%\Programs\Decklet`；每次都显示"选择安装目录"页可改到任意目录（如 `F:\T-Tools\Decklet`），升级时预填上次目录（改了就装到新目录，旧目录的文件先卸载）；也可用 `/DIR="x:\path"` 指定 |
| 选项 | 桌面快捷方式（默认不勾）、开机自启（默认勾，写 `HKCU\...\Run\Decklet`） |
| 快捷方式 | 开始菜单：Decklet、Decklet 设置（`--settings`） |
| 依赖 | .NET 10 Desktop Runtime 或更高的主版本（应用显式设置 `<RollForward>Major</RollForward>`）：已安装则跳过；缺失时向导内从微软官方（`aka.ms` 直链）下载并静默安装 .NET 10，需联网 |
| 升级 | 同 AppId，默认沿用上次安装目录（目录页可改）；若上次取消"开机自启"，会清掉上次写入的 Run 值 |
| 卸载 | 先询问是否保留个人数据（默认保留；删除需再次确认），然后向运行中的实例发 `Decklet.exe --exit` 等待退出，再删文件/注册表/快捷方式。保留的 `%APPDATA%\Decklet`（设置、日志、插件、蓝牙配置）会在同一用户重新安装时自动恢复；只有明确删除才清除该目录 |

### 运行时检测顺序

`DOTNET_ROOT_X64` → `DOTNET_ROOT` → 注册表 `HKLM\SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedhost\Path` → `C:\Program Files\dotnet` → `%LOCALAPPDATA%\Microsoft\dotnet`，
任一根目录下存在 `shared\Microsoft.WindowsDesktop.App\<主版本.次版本.补丁>\PresentationFramework.dll` 即视为已安装
（共享框架目录里没有 `Microsoft.WindowsDesktop.App.dll`，不能用它判断）。
检测接受主版本 `>= 10`，而 apphost 的前滚策略由 `Decklet.App.csproj` 的 `<RollForward>Major</RollForward>` 保证一致
（.NET 默认的 `Minor` 不会跨主版本，会把只装了更高主版本运行时的机器误挡在启动弹窗前）；`build-installer.ps1` 会校验该属性。

### 静默安装 / 卸载

```powershell
Decklet-Setup-1.0.1.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TASKS="autostart,desktopicon" /LOG="$env:TEMP\decklet-setup.log"
"%LOCALAPPDATA%\Programs\Decklet\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART

# 静默卸载并明确清除设置、插件、RunCmd 命令、蓝牙受信任记录和日志
"%LOCALAPPDATA%\Programs\Decklet\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLEARDATA=1
```

注意：开关拼写是 `/VERYSILENT`。静默卸载默认保留 `%APPDATA%\Decklet`；只有显式传入 `/CLEARDATA=1` 才删除。该开关不会删除接收文件的目录或你自己的命令引用的文件，仅清理 Decklet 的用户数据目录；删除后重新安装为全新配置。保留数据时，重新安装（同一 Windows 用户）会自动读取设置、已启用插件及插件数据；开机自启、桌面快捷方式仍按安装器任务选项重新选择。

`/TASKS=` 里 `!autostart` 表示取消该任务。缺运行时时静默模式会自动下载安装（不弹确认）。
PowerShell 下带 `/DIR=` 时要把整个参数括起来：`"/DIR=F:\T-Tools\Decklet"`（`Start-Process -ArgumentList '/DIR="F:\x"'` 这种写法会把引号传坏，安装器以退出码 1 失败）。

## 调试"缺运行时"分支

不用卸载本机的 .NET，用 ISPP 宏覆盖编译一个测试包即可：

```powershell
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" /DAppVersion=1.0.1 /DSourceDir=..\publish-framework-dependent `
    /DRuntimeMajor=99 "/DRuntimeUrl=https://invalid.invalid/runtime.exe" /Oout-test /FDecklet-Setup-test Decklet.iss
```

`RuntimeMajor=99` 让检测必失败；无效 URL 让下载失败并中止安装（什么都不写）。换回真实 URL 即可测试完整下载安装流程。
