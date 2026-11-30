# Decklet v2 redesign — single source of truth (2026-11-28)

User request (verbatim intent): remove ALL existing actions/plugins/scenes. Keep only two
settings pages: 通用设置 and 插件管理. Cards show only short info (name, description,
version, author). Clicking a card opens that plugin's OWN management window — no fixed form
template (like DSH's plugin manager). New plugins are installed from a local file. Market
search is NOT implemented now. The only feature shipped is one imported plugin named
"查看本机IP". Also fix the uninstall error `Access to the path 'Demo.Plugin.dll' is denied`.

User confirmation (m03638): preinstall a few plugins on first launch; a couple are ENABLED by
default, the rest are DISABLED by default and the user chooses which to enable. Enable/disable
is a host-level toggle on the plugin card, independent of install/uninstall.

## Contracts (`src/Decklet.Contracts`, already rewritten — do not change)
- `ActionDescriptor { TypeId, DisplayName, Icon?, Description? }` — one provider = one panel button.
- `ActionContext { Foreground, Services, CancellationToken }` — no Definition/Params/ActionDir.
- `IActionProvider { ActionDescriptor Descriptor; Task<ExecutionResult> ExecuteAsync(ActionContext) }`.
- `ExecutionResult(bool Success, string? Message)` with `Ok`/`Fail`.
- `IPluginContext { RegisterAction(IActionProvider), Logger, Host }`.
- `Settings { Hotkey, Theme, Panel }`. 开机自启以注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 为唯一真相源（设置页暂存改动，仅点应用/保存时写入；Run 值必须指向当前 exe 才算已启用）；看门狗功能已移除。
- DELETED: ActionDefinition, AppConfig, ParamSchema, ParamType, Scene, SceneConfigFile, SceneMatch.
- `src/Decklet.Contracts.Wpf` (new): `IPluginSettingsViewProvider.CreateSettingsView(IHostServices host) -> System.Windows.UIElement`. Plugin implements it on the same class as `IDeckletPlugin`; host shows the returned element in a standalone window. The plugin owns its UI and its own settings persistence.

## Core
- `ConfigStore` loads/saves ONLY `settings.json` (use `LoadOrSeedSettings` + `SaveAtomic`; keep corrupt-file fallback to in-memory default without overwriting). Remove ScenesFile/ActionsDir/LoadAll/AppConfig record/SaveScenes/SaveAction/DeleteAction/GetActionDir.
- Delete `SeedData.cs`, `SceneMatcher.cs`, `CompositeEngine.cs`. Keep Log/Json/DataPaths/HotkeyParser/KeyMap/AutostartEntry. (`SendKeysParser`/`TerminalRules` may stay as harmless helpers.)
- Tests: delete ConfigStoreTests/CompositeEngineTests/SceneMatcherTests; rewrite a small `SettingsStoreTests` covering save/load round-trip and corrupt-file fallback. Keep only tests that compile against the new model.

## Enable / disable & preinstalled plugins
- Enable state is HOST metadata, not plugin state: `plugins/enabled.json` = `{ "enabled": [ <pluginId>, ... ] }`. A plugin with no entry is disabled. This keeps third-party plugins untouched and lets the host decide which providers reach the panel.
- `PluginHost` loads ALL installed plugins into memory (so their cards can show metadata), but only registers action providers of ENABLED plugins into `ActionProviders`. `SetPluginEnabled(pluginId, bool)` writes `enabled.json` and re-applies provider registration without a full reload; the card toggle calls this.
- Preinstalled plugins are seeded from `plugins/seed/` next to the exe on first launch (only folders not yet in `plugins/`). Three small plugins ship:
  - `decklet.viewip` — 查看本机 IP — **enabled by default** (the one requested feature).
  - `decklet.clock` — 时间助手 (copy current time/date) — disabled by default.
  - `decklet.clipboard` — 剪贴板工具 (view/clear clipboard, text transform) — disabled by default.
  Each has its own `plugin.json`, one `IActionProvider`, and its own `IPluginSettingsViewProvider` view — demonstrating the per-plugin management window.
- On first run the seed step copies plugin folders to `plugins/` and writes `enabled.json` with only `decklet.viewip`. Later launches never overwrite user choices or re-add deleted plugins. A `plugins/.seeded` marker (or the existence of `enabled.json`) prevents re-seeding.
- Seeding plugins are also packed as individual zips in `plugins-dist/` so they can be uninstalled and re-imported.

## Platform
- `PluginHost`: remove built-in registration entirely (`RegisterBuiltIn`, `InitializeBuiltIn`, `_builtIns`, `BuiltInAssemblyPath`). Every plugin is a folder under `pluginsRootDir` with `plugin.json`, loaded in a collectible `PluginLoadContext`.
- Add `public bool TryGetPluginInstance(string pluginId, out IDeckletPlugin instance)` backed by a `Dictionary<string, IDeckletPlugin>` filled during `LoadPlugin`, so the App can query `IPluginSettingsViewProvider`. Clear it on reload/uninstall.
- `PluginLoadContext.Load`: share (return null for) `Decklet.Contracts`, `Decklet.Contracts.Wpf`, `Decklet.Core` with default context so a plugin's `IPluginSettingsViewProvider` implementation is castable by the host. Add `Decklet.Contracts.Wpf` and `Decklet.Plugins.*` to `HostAssemblyNames`.
- Fix uninstall file lock: `AssemblyLoadContext.Unload()` is async. Keep a `WeakReference` per context; on uninstall call Unload, then poll `GC.Collect()` + `WaitForPendingFinalizers()` up to ~40× with 25 ms sleeps until the WeakReference is dead, and only then delete. Do NOT keep strong references to plugin instances/action providers after clearing. If the ALC still refuses to die, move the directory to `%TEMP%/decklet-pending-delete-<guid>` (rename works even with mapped dlls) and record it in a `pending-delete.json` under the plugins root; retry deleting pending folders on every `DiscoverAndLoad()`. Report success only when the folder is gone or safely moved.
- Keep `InstallFromFolder`, `InstallFromArchive` (.zip only), all manifest validation, duplicate-id protection, and `PluginOperationResult` messages in Chinese.
- Platform tests: keep install/uninstall tests, adapt `InstallFromFolder_WithRealPluginAssembly_AppearsInLoadedPlugins` to the new ViewIp plugin assembly or delete that one test; remove `<ProjectReference>` to the old Decklet.Plugins.Core.

## New plugins (`src/Plugins/`), each = one button + its own WPF settings view
All three reference Contracts + Contracts.Wpf. Each implements `IDeckletPlugin, IPluginSettingsViewProvider` and persists its own small settings.json under its plugin folder. Each ships as `plugins-dist/<name>.zip` (top-level folder = plugin id, containing plugin.json + its dll + Decklet.Contracts.Wpf.dll).
- `Decklet.Plugins.ViewIp` → id `decklet.viewip` (ENABLED default). One `ViewIpAction`, TypeId `decklet.viewip.show`, DisplayName "查看本机IP", Icon "🌐", Execute runs `cmd /k ipconfig /all` (visible terminal). Settings view: command TextBox (default `ipconfig /all`) + "保留终端窗口" CheckBox + Save; action reads its settings.json at execute time.
- `Decklet.Plugins.Clock` → id `decklet.clock` (DISABLED default). One `ClockAction` "复制当前时间" that writes `yyyy-MM-dd HH:mm:ss` to clipboard. Settings view: format TextBox + Save.
- `Decklet.Plugins.Clipboard` → id `decklet.clipboard` (DISABLED default). One `ClipboardAction` "读取剪贴板" that shows the current clipboard text as a notification. Settings view: max-length NumberBox + Save.
- A shared `build-plugins.ps1` packs all three into `plugins-dist/` and stages them into `publish-framework-dependent/plugins/seed/`.

## App
- `App.xaml.cs`: no built-ins. `new PluginHost(pluginsDir)` → `SeedPreinstalledPlugins()` (copy `plugins/seed/*` folders + initial `enabled.json` on first run) → `DiscoverAndLoad()` → `PanelService` → `Initialize()` → `ThemeManager.Apply` → `AppShell`.
- `PanelService`: remove scene/action-instance model. `Toggle()` builds the panel directly from `_pluginHost.ActionProviders.Values.OrderBy(TypeId)`. Expose `public IHostServices HostServices` (make `AppHostServices` internal, instantiate once) and `public PluginHost PluginHost`. `ExecuteActionAsync(string typeId, ForegroundInfo fg)` resolves the provider and calls it with `new ActionContext{...}`. Keep hotkey/theme/settings save APIs and `InstallPluginFromFolder/Archive/UninstallPlugin` wrappers.
- `PanelWindow`: constructor `(PanelService, ForegroundInfo, IReadOnlyList<IActionProvider>, Settings)`; `SlotButton.Tag` is `IActionProvider`; caption shows "Decklet · <foreground process>". Keep the existing positioning (`SetWindowPos` physical pixels), `ForceForeground`, key handling and `_closing` guard.
- `SettingsWindow`: exactly two nav pages — 通用设置 (reuse existing cards: hotkey, theme, startup (autostart via registry), panel columns/size/opacity) and 插件管理. Plugins page: import card ("从文件安装..." button → OpenFileDialog *.zip, call `InstallPluginFromArchive`, show result), error summary card if `PluginLoadErrors` non-empty, installed plugin cards showing ONLY name/description/version/author (+ action count badge), an enable/disable ToggleSwitch per card (calls `SetPluginEnabled`), clicking the card body opens `PluginSettingsWindow` for that plugin, and an 卸载 button (with confirmation). Show a disabled "插件市场（即将推出）" tile — no search implementation. No scene/action pages at all.
- `PluginSettingsWindow` (new): standalone WPF window titled "<plugin name> · 设置", sized ~720x520, hosts `UIElement` returned by `IPluginSettingsViewProvider.CreateSettingsView(hostServices)`. If the plugin doesn't implement the interface, show a friendly "该插件没有可配置项。" placeholder. Must work for third-party plugins loaded from collectible ALCs (cast via interface).
- `src/Decklet.App/Decklet.App.csproj`: add ProjectReference to Contracts.Wpf and the new ViewIp plugin only for seed-copy purposes (or copy its build output via MSBuild target); remove references to the 3 deleted plugins. Keep UseWPF/UseWindowsForms, ApplicationIcon, DWM manifest settings.
- Delete obsolete ViewModels (ActionItemVm/ParamFieldVm/SceneItemVm/ActionPickVm) and update PluginItemVm for the slim card.

## Solution / build / docs
- `Decklet.slnx`: replace 3 old plugin projects with ViewIp + Clock + Clipboard + Decklet.Contracts.Wpf.
- `build-exe.ps1`: publish as before; after publish call `build-plugins.ps1` to stage `publish-framework-dependent/plugins/seed/<id>/` for all three plugins and produce `plugins-dist/*.zip`. Do NOT delete the plugins/ subfolder.
- `docs/plugin-authoring.md` + `templates/Decklet.Plugin.Template/`: update to the v2 contract (one provider = one button, no ParamsSchema, plugin.json, optional WPF settings view); regenerate sdk zip with `build-sdk.ps1` if needed.

## Verification
- `dotnet build Decklet.slnx -c Debug` 0 warnings/errors; `dotnet test` all green.
- publish exe; run; verify: tray icon → hotkey → panel shows the single "查看本机IP" button; click it → terminal with ipconfig output; settings → only two pages; plugin card → own settings window; uninstall the IP plugin → folder deleted with no "Access denied"; re-import from zip → works again.
