; Decklet 安装脚本（Inno Setup 6.5+）
;
; 由 build-installer.ps1 调用：
;   ISCC.exe /DAppVersion=1.0.4 /DSourceDir=..\publish-self-contained Decklet.iss
;
; 默认安装包自带 .NET 10 Desktop Runtime（self-contained），目标机器无需另装 .NET。
; 可选：以 /DFrameworkDependent 编译 framework-dependent 的较小安装包；那种模式会检测
; .NET 10 Desktop Runtime，缺失时在向导内下载并静默安装（需联网）。
; 安装模式 per-user（不需要管理员），安装到 %LOCALAPPDATA%\Programs\Decklet。

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish-self-contained"
#endif

#define AppName "Decklet"
#define AppPublisher "Decklet"
#define AppExeName "Decklet.exe"
; 固定 AppId：升级安装时据此识别旧版本并先卸载。
#define AppId "{{D7B4E1A2-3C5F-4B6E-9A8D-0E1F2A3B4C5D}"
; 以下 .NET 宏只在 FrameworkDependent 构建中使用，供其中的运行时检测/安装代码引用。
; .NET 主版本号（与 csproj 的 TargetFramework net10.0 对齐）。
; 可用 ISCC 的 /DRuntimeMajor= /DRuntimeUrl= 覆盖，便于测试“缺运行时”分支。
#ifndef RuntimeMajor
#define RuntimeMajor 10
#endif
#ifndef RuntimeUrl
#define RuntimeUrl "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe"
#endif

[Setup]
AppId={#AppId}
AppName={#AppName}
AppPublisher={#AppPublisher}
; 版本号必须三段（a.b.c），csproj 的 <Version> 保持这种格式即可。
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
; 在“应用和功能”里显示的名称
UninstallDisplayName={#AppName}
DefaultDirName={localappdata}\Programs\{#AppName}
; 每次都显示“选择安装目录”页（可改到任意目录，如 F:\T-Tools\Decklet）；
; 升级时页面预填上次目录（UsePreviousAppDir=yes），想换目录直接改即可（旧目录的文件会先卸载）。
DisableDirPage=no
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=out
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
SetupIconFile=..\src\Decklet.App\Assets\decklet.ico
UninstallDisplayIcon={app}\{#AppExeName}
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
WizardStyle=modern
; 程序是 x64 发布：只允许 64 位 Windows，并以 64 位模式安装（注册表/Program Files 视图正确）。
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; per-user 安装：不写 HKLM、不需要 UAC。
PrivilegesRequired=lowest
; 运行中的 Decklet 会锁住 exe；让安装器提示用户先关闭。
CloseApplications=yes
CloseApplicationsFilter={#AppExeName}
RestartApplications=no
; 升级时沿用上次的安装目录。
UsePreviousAppDir=yes
; 系统语言能匹配到内置语言（简中/英文）时直接选用，不再弹“选择安装语言”框；
; 该框在 /VERYSILENT 下也不会被抑制，不设 auto 会让静默安装一直卡住。
ShowLanguageDialog=auto

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.TypeFull=完整安装
english.TypeFull=Full installation
chinesesimplified.TaskDesktopIcon=创建桌面快捷方式
chinesesimplified.TaskAdditionalIcons=附加快捷方式
chinesesimplified.TaskAutoStart=开机自动启动 Decklet
chinesesimplified.TaskLaunchAtLogin=自动启动
english.TaskDesktopIcon=Create a desktop shortcut
english.TaskAdditionalIcons=Additional shortcuts
english.TaskAutoStart=Start Decklet automatically at login
english.TaskLaunchAtLogin=Automatic startup
chinesesimplified.RunDecklet=启动 Decklet
english.RunDecklet=Start Decklet
#ifdef FrameworkDependent
chinesesimplified.RuntimeMissing=未检测到 .NET {#RuntimeMajor} Desktop Runtime。%n%nDecklet 需要它才能运行（约 60 MB，来自 Microsoft 官方）。%n%n是否现在下载并安装？
english.RuntimeMissing=The .NET {#RuntimeMajor} Desktop Runtime was not detected.%n%nDecklet requires it to run (about 60 MB, from Microsoft).%n%nDownload and install it now?
chinesesimplified.RuntimeDownloadFailed=下载 .NET Desktop Runtime 失败：%n%n%1%n%n请检查网络连接后重试，或手动从以下页面下载安装：%n%2
english.RuntimeDownloadFailed=Failed to download the .NET Desktop Runtime:%n%n%1%n%nCheck your network connection and try again, or download it manually from:%n%2
chinesesimplified.RuntimeInstallFailed=.NET Desktop Runtime 安装程序返回了错误代码 %1。%n%n请手动从以下页面下载安装后，再运行本安装程序：%n%2
english.RuntimeInstallFailed=The .NET Desktop Runtime installer returned exit code %1.%n%nPlease install it manually from the following page, then run this setup again:%n%2
chinesesimplified.RuntimeInstallIncomplete=.NET Desktop Runtime 安装程序已结束，但未检测到运行时。%n%n请手动从以下页面下载安装后，再运行本安装程序：%n%1
english.RuntimeInstallIncomplete=The .NET Desktop Runtime installer finished, but the runtime was not detected.%n%nPlease install it manually from the following page, then run this setup again:%n%1
chinesesimplified.RuntimeInstallReboot=.NET Desktop Runtime 已安装，但需要重启电脑才能生效。%n%n请重启后再运行本安装程序。
english.RuntimeInstallReboot=The .NET Desktop Runtime was installed, but Windows must be restarted for it to take effect.%n%nPlease restart your computer and run this setup again.
chinesesimplified.RuntimeDownloadTitle=正在准备安装
chinesesimplified.RuntimeDownloadDesc=正在下载 .NET Desktop Runtime…
english.RuntimeDownloadTitle=Preparing to Install
english.RuntimeDownloadDesc=Downloading the .NET Desktop Runtime…
chinesesimplified.RuntimeDownloadAborted=.NET Desktop Runtime 下载未完成，Decklet 未安装。%n%n请检查网络后重新运行本安装程序，或先手动安装 .NET Desktop Runtime。
english.RuntimeDownloadAborted=The .NET Desktop Runtime download did not complete; Decklet was not installed.%n%nCheck your network connection and run this setup again, or install the .NET Desktop Runtime manually first.
chinesesimplified.RuntimeInstalling=正在安装 .NET Desktop Runtime，请稍候…
english.RuntimeInstalling=Installing the .NET Desktop Runtime, please wait…
#endif
chinesesimplified.SettingsShortcut=Decklet 设置
english.SettingsShortcut=Decklet Settings

[Types]
Name: "full"; Description: "{cm:TypeFull}"

[Tasks]
Name: "desktopicon"; Description: "{cm:TaskDesktopIcon}"; GroupDescription: "{cm:TaskAdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "{cm:TaskAutoStart}"; GroupDescription: "{cm:TaskLaunchAtLogin}"

[Files]
; 发布目录的全部内容（Decklet.exe + plugins\seed\...）。
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\{cm:SettingsShortcut}"; Filename: "{app}\{#AppExeName}"; Parameters: "--settings"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
; 开机自启（per-user，无需管理员）。卸载时由 Inno 自动删除该值。
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExeName}"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
; 安装结束后由用户决定是否立即启动。
Filename: "{app}\{#AppExeName}"; Description: "{cm:RunDecklet}"; Flags: nowait postinstall skipifsilent
; 静默更新（Decklet 以 /SILENT /NORESTART /UPDATE=1 启动本安装包）：安装完成后直接重新启动程序。
; 不带 postinstall，所以非静默安装不会出现复选框；Check: 保证只有更新流程会触发。
Filename: "{app}\{#AppExeName}"; Flags: nowait; Check: ShouldRelaunchAfterUpdate

[UninstallRun]
; 卸载前先退出正在运行的实例（单实例互斥体名 Global\Decklet_SingleInstance，--exit 见 Program.cs）。
Filename: "{app}\{#AppExeName}"; Parameters: "--exit"; Flags: runhidden waituntilterminated; RunOnceId: "ExitDecklet"

[UninstallDelete]
; 用户数据（%APPDATA%\Decklet：设置、日志、已安装插件、蓝牙配置）保留，不随卸载删除。
Type: filesandordirs; Name: "{app}\logs"

[Code]
const
  // .NET Desktop Runtime 的最低主版本号（与 [Setup] 上方的 RuntimeMajor 宏一致）。
  RequiredRuntimeMajor = {#RuntimeMajor};
  RuntimeDownloadUrl = '{#RuntimeUrl}';
  RuntimeManualUrl = 'https://dotnet.microsoft.com/download/dotnet/{#RuntimeMajor}/runtime';
  RuntimeInstallerName = 'windowsdesktop-runtime-win-x64.exe';

var
  // 仅在 FrameworkDependent 构建中使用；在默认构建中不引用这两个变量。
  RuntimeDownloadPage: TDownloadWizardPage;
  RuntimeInstalledBySetup: Boolean;

// ── 静默更新 ──────────────────────────────────────────────────────────────
// Decklet 检查到新版本后下载安装包并以 "/SILENT /NORESTART /UPDATE=1" 启动：不显示任何
// 页面，安装完成后由 [Run] 重新启动程序。其余行为（任务选择沿用上次、自启值处理、
// 运行时检测）与手动升级完全一致，这里只识别 UPDATE 参数。

function IsUpdateInstall(): Boolean;
begin
  Result := ExpandConstant('{param:UPDATE|0}') = '1';
end;

// 本机 Inno Setup 6.7 的 [Run] Check 只接受无参原型（带 Params: String 会报 Invalid prototype）。
function ShouldRelaunchAfterUpdate(): Boolean;
begin
  Result := IsUpdateInstall();
end;

#ifdef FrameworkDependent
// ── .NET Desktop Runtime 检测（仅 framework-dependent 构建）─────────────────
//
// 官方注册表只记录 host（sharedhost\Version），不区分 Console / ASP.NET / Desktop，
// 因此以文件系统为准：寻找 <dotnet 根>\shared\Microsoft.WindowsDesktop.App\<主.次.*>\PresentationFramework.dll。
// 注意：共享框架目录里没有 Microsoft.WindowsDesktop.App.dll（只有 .version、deps.json 和各程序集），
// 不能拿它当标记；PresentationFramework.dll 是 WPF 核心，缺了程序必然起不来。
// dotnet 根目录按 apphost 的解析顺序尝试：DOTNET_ROOT → 注册表 host 路径 → Program Files → 用户级安装。

function RuntimeExistsUnder(const DotnetRoot: String): Boolean;
var
  sharedDir: String;
  findRec: TFindRec;
  major, minor: Integer;
  p: Integer;
begin
  Result := False;
  if DotnetRoot = '' then
    Exit;
  sharedDir := AddBackslash(DotnetRoot) + 'shared\Microsoft.WindowsDesktop.App';
  if not DirExists(sharedDir) then
    Exit;
  if FindFirst(sharedDir + '\*', findRec) then
  begin
    try
      repeat
        if (findRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0) and (findRec.Name <> '.') and (findRec.Name <> '..') then
        begin
          major := StrToIntDef(Copy(findRec.Name, 1, Pos('.', findRec.Name) - 1), -1);
          p := Pos('.', findRec.Name);
          minor := StrToIntDef(Copy(findRec.Name, p + 1, Pos('.', Copy(findRec.Name, p + 1, Length(findRec.Name))) - 1), -1);
          if (major > RequiredRuntimeMajor) or ((major = RequiredRuntimeMajor) and (minor >= 0)) then
            if FileExists(sharedDir + '\' + findRec.Name + '\PresentationFramework.dll') then
            begin
              Result := True;
              Exit;
            end;
        end;
      until not FindNext(findRec);
    finally
      FindClose(findRec);
    end;
  end;
end;

function IsRuntimeInstalled(): Boolean;
var
  hostPath: String;
begin
  if RuntimeExistsUnder(GetEnv('DOTNET_ROOT')) then
  begin
    Result := True;
    Exit;
  end;
  // 注册表：HKLM\SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedhost\Path（安装器以 64 位模式运行，视图正确）。
  if RegQueryStringValue(HKLM, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedhost', 'Path', hostPath) then
    if RuntimeExistsUnder(hostPath) then
    begin
      Result := True;
      Exit;
    end;
  if RuntimeExistsUnder(ExpandConstant('{commonpf}\dotnet')) then
  begin
    Result := True;
    Exit;
  end;
  // 用户级安装（无需管理员的 .NET 安装器放在这里）。
  Result := RuntimeExistsUnder(ExpandConstant('{localappdata}\Microsoft\dotnet'));
end;

// CustomMessage() 不展开 %n；统一在这里换行。
function Msg(const Name: String): String;
begin
  Result := CustomMessage(Name);
  StringChangeEx(Result, '%n', #13#10, True);
end;

// ── .NET Desktop Runtime 下载 + 静默安装 ─────────────────────────────────

function DownloadRuntimeInstaller(): String;
// 成功返回 {tmp} 下的安装程序完整路径；失败返回空串（已向用户提示）。
var
  Error: String;
begin
  Result := '';
  RuntimeDownloadPage.Clear;
  RuntimeDownloadPage.Add(RuntimeDownloadUrl, RuntimeInstallerName, '');
  RuntimeDownloadPage.Show;
  try
    try
      RuntimeDownloadPage.Download; // 下载到 {tmp}，带进度与取消按钮
      Result := ExpandConstant('{tmp}\') + RuntimeInstallerName;
    except
      if RuntimeDownloadPage.AbortedByUser then
        Log('Runtime download aborted by user.')
      else begin
        Error := Format('%s: %s', [RuntimeDownloadPage.LastBaseNameOrUrl, GetExceptionMessage]);
        SuppressibleMsgBox(FmtMessage(Msg('RuntimeDownloadFailed'), [Error, RuntimeManualUrl]), mbCriticalError, MB_OK, IDOK);
      end;
      Result := '';
    end;
  finally
    RuntimeDownloadPage.Hide;
  end;
end;

function InstallRuntime(const InstallerPath: String): String;
// 成功返回空串；失败返回要在“准备安装”页显示的错误文本。
var
  ResultCode: Integer;
begin
  Result := '';
  WizardForm.StatusLabel.Caption := Msg('RuntimeInstalling');
  Log('Running runtime installer: ' + InstallerPath);
  // /quiet 静默、/norestart 不自动重启；退出码 0 成功，3010 需要重启，1618 已有另一个安装在进行，1602 用户取消。
  if not Exec(InstallerPath, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Result := FmtMessage(Msg('RuntimeInstallFailed'), [GetExceptionMessage, RuntimeManualUrl]);
    Exit;
  end;
  case ResultCode of
    0, 3010:
      begin
        RuntimeInstalledBySetup := True;
        if ResultCode = 3010 then
        begin
          SuppressibleMsgBox(Msg('RuntimeInstallReboot'), mbInformation, MB_OK, IDOK);
          Result := Msg('RuntimeInstallReboot');
        end;
      end;
    else
      Result := FmtMessage(Msg('RuntimeInstallFailed'), [IntToStr(ResultCode), RuntimeManualUrl]);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  InstallerPath: String;
begin
  Result := '';
  RuntimeInstalledBySetup := False;

  if IsRuntimeInstalled() then
  begin
    Log('.NET Desktop Runtime ' + IntToStr(RequiredRuntimeMajor) + ' detected; skipping download.');
    Exit;
  end;

  Log('.NET Desktop Runtime ' + IntToStr(RequiredRuntimeMajor) + ' not found.');
  // SuppressibleMsgBox：/SUPPRESSMSGBOXES 下自动回答 IDYES（静默安装直接下载安装运行时）。
  // MsgBox 不受静默参数抑制，会让静默安装永远停在这个框上。
  if SuppressibleMsgBox(Msg('RuntimeMissing'), mbConfirmation, MB_YESNO, IDYES) = IDNO then
  begin
    // 用户拒绝：不安装运行时。程序启动时 apphost 会弹出微软自带的"需要 .NET Desktop Runtime"提示。
    Exit;
  end;

  InstallerPath := DownloadRuntimeInstaller();
  if InstallerPath = '' then
  begin
    Result := Msg('RuntimeDownloadAborted'); // 阻止继续（下载失败的原因已在上面单独提示过）
    Exit;
  end;

  Result := InstallRuntime(InstallerPath);
  // 安装成功后复核（运行时安装器可能把文件放到用户级目录）。
  if (Result = '') and not IsRuntimeInstalled() then
  begin
    Log('Runtime installer finished but runtime still not detected.');
    Result := FmtMessage(Msg('RuntimeInstallIncomplete'), [RuntimeManualUrl]);
  end;
end;
#endif

procedure InitializeWizard;
begin
#ifdef FrameworkDependent
  RuntimeDownloadPage := CreateDownloadPage(Msg('RuntimeDownloadTitle'), Msg('RuntimeDownloadDesc'), nil);
  RuntimeDownloadPage.ShowBaseNameInsteadOfUrl := True;
#endif
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  RunKey, Value: String;
begin
  // 升级安装时用户取消了“开机自启”任务：[Registry] 项不会执行，上次安装写入的 Run 值却会留下。
  // 这里只删除指向本安装目录的值，不碰用户手动添加的其它自启项。
  if (CurStep = ssInstall) and not WizardIsTaskSelected('autostart') then
  begin
    RunKey := 'Software\Microsoft\Windows\CurrentVersion\Run';
    if RegQueryStringValue(HKCU, RunKey, '{#AppName}', Value) then
      if CompareText(Value, ExpandConstant('"{app}\{#AppExeName}"')) = 0 then
      begin
        RegDeleteValue(HKCU, RunKey, '{#AppName}');
        Log('Autostart task unchecked; removed previously written Run value.');
      end;
  end;
end;

// 在“准备安装”页上说明将要做什么（自包含版无额外步骤；依赖运行时的构建会提示下载）。
function UpdateReadyMemo(Space, NewLine, MemoFileInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  S: String;
begin
  S := '';
  if MemoDirInfo <> '' then S := S + MemoDirInfo + NewLine + NewLine;
  if MemoGroupInfo <> '' then S := S + MemoGroupInfo + NewLine + NewLine;
  if MemoTasksInfo <> '' then S := S + MemoTasksInfo + NewLine + NewLine;
#ifdef FrameworkDependent
  if not IsRuntimeInstalled() then
    S := S + Msg('RuntimeDownloadDesc') + NewLine;
#endif
  Result := S;
end;
