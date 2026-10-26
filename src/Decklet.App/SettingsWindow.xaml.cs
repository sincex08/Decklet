using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Decklet.Core.Data;
using Decklet.Core.Logging;
using Decklet.Core.Models;
using Decklet.Core.Parsing;

namespace Decklet.App;

/// <summary>
/// 可视化配置界面：通用 / 场景 / 动作 三个页签。
/// 编辑在内存副本上进行，"保存"时整体落盘并触发重载（含热键重注册）。
/// </summary>
public partial class SettingsWindow : Window
{
    private static readonly string[] TypeDisplayNames =
    [
        "openUrl — 打开网址",
        "openFile — 打开文件/文件夹",
        "launchApp — 启动程序",
        "runCommand — 执行命令",
        "sendKeys — 发送按键",
        "powerShell — 运行 PowerShell"
    ];

    private static readonly (string Label, string Key)[][] ParamFieldsPerType =
    [
        [("网址", "url")],
        [("路径", "path")],
        [("程序路径", "path"), ("启动参数", "args"), ("工作目录", "workingDir"), ("管理员运行 (true)", "elevated")],
        [("命令", "path"), ("参数", "args"), ("显示窗口 (true)", "visible"), ("等待完成 (true)", "waitForExit")],
        [("按键组合", "keys"), ("输入文本", "text")],
        [("内联脚本", "script"), ("脚本文件", "scriptFile"), ("显示窗口 (true)", "visible"), ("引擎 (默认 powershell.exe)", "executable")]
    ];

    private static readonly string?[] ParamHintsPerType =
    [
        "不带协议时自动补 https://",
        "支持 %环境变量%；相对路径相对动作文件夹",
        "管理员运行填 true 会弹 UAC",
        "默认隐藏窗口执行",
        "按键组合与输入文本二选一，如 Ctrl+Shift+T",
        "内联脚本与脚本文件二选一"
    ];

    private static readonly string[] ThemeDisplayNames = ["跟随系统", "深色", "浅色"];

    private readonly ConfigStore _store;
    private readonly Action _onSaved;

    private List<Scene> _scenes = new();
    private List<ActionDefinition> _actions = new();
    private readonly HashSet<string> _deletedActions = new(StringComparer.OrdinalIgnoreCase);

    private Scene? _currentScene;
    private ActionDefinition? _currentAction;
    private readonly List<(string Key, TextBox Box)> _paramRows = new();
    private bool _syncing;

    public SettingsWindow(ConfigStore store, Action onSaved)
    {
        _store = store;
        _onSaved = onSaved;
        InitializeComponent();

        TypeBox.ItemsSource = TypeDisplayNames;
        ThemeBox.ItemsSource = ThemeDisplayNames;
        DataRootText.Text = _store.Root;
        LoadFromStore();
    }

    public void RefreshFromStore() => LoadFromStore();

    // ───────────────────────── 数据装载 ─────────────────────────

    private void LoadFromStore()
    {
        var config = _store.LoadAll();
        _scenes = config.Scenes.Scenes.Select(s => new Scene
        {
            Id = s.Id,
            Name = s.Name,
            Match = new SceneMatch { ProcessNames = [.. s.Match.ProcessNames] },
            Actions = [.. s.Actions]
        }).ToList();
        _actions = config.Actions.Values
            .Select(a => new ActionDefinition
            {
                Id = a.Id, Name = a.Name, Icon = a.Icon, Description = a.Description,
                Type = a.Type, Params = new Dictionary<string, string>(a.Params)
            })
            .OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        HotkeyBox.Text = config.Settings.Hotkey;
        HotkeyBox.SetResourceReference(TextBox.BorderBrushProperty, "BorderValid");
        ThemeBox.SelectedIndex = (int)UiThemeParser.Parse(config.Settings.Theme);
        ColumnsSlider.Value = config.Settings.Panel.Columns;
        ButtonSizeSlider.Value = config.Settings.Panel.ButtonSize;
        OpacitySlider.Value = config.Settings.Panel.Opacity;
        AutostartBox.IsChecked = Decklet.Platform.Autostart.IsEnabled(CurrentExePath);

        RefreshSceneList(0);
        RefreshActionList(0);
        RefreshAddCombo();
    }

    private string SceneDisplay(Scene s) => string.IsNullOrWhiteSpace(s.Name) ? s.Id : $"{s.Name}（{s.Id}）";
    private string ActionDisplay(ActionDefinition a) => $"{a.Icon} {a.Name}（{a.Id}）";

    private void RefreshSceneList(int index)
    {
        _syncing = true;
        SceneList.ItemsSource = _scenes.Select(SceneDisplay).ToList();
        SceneList.SelectedIndex = index is >= 0 && index < _scenes.Count ? index : -1;
        _syncing = false;
        LoadSceneEditor();
    }

    private void RefreshActionList(int index)
    {
        _syncing = true;
        ActionList.ItemsSource = _actions.Select(ActionDisplay).ToList();
        ActionList.SelectedIndex = index is >= 0 && index < _actions.Count ? index : -1;
        _syncing = false;
        LoadActionEditor();
    }

    private void RefreshAddCombo()
    {
        _syncing = true;
        var selected = AddActionCombo.SelectedItem as string;
        AddActionCombo.ItemsSource = _actions.Select(a => a.Id).ToList();
        AddActionCombo.SelectedItem = selected is not null && _actions.Any(a => a.Id == selected) ? selected : null;
        _syncing = false;
    }

    // ───────────────────────── 场景页 ─────────────────────────

    private void OnSceneSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        FlushSceneEditor();
        LoadSceneEditor();
    }

    private void LoadSceneEditor()
    {
        _syncing = true;
        var idx = SceneList.SelectedIndex;
        _currentScene = idx >= 0 && idx < _scenes.Count ? _scenes[idx] : null;

        var isNew = false;
        SceneIdBox.Text = _currentScene?.Id ?? "";
        SceneNameBox.Text = _currentScene?.Name ?? "";
        SceneProcsBox.Text = _currentScene is null ? "" : string.Join(", ", _currentScene.Match.ProcessNames);
        if (_currentScene is not null)
            isNew = _sceneIsNew.Contains(_currentScene.Id);
        SceneIdBox.IsReadOnly = !isNew;
        DeckList.ItemsSource = _currentScene?.Actions.ToList() ?? new List<string>();
        _syncing = false;
    }

    private readonly HashSet<string> _sceneIsNew = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _actionIsNew = new(StringComparer.OrdinalIgnoreCase);

    private void FlushSceneEditor()
    {
        var s = _currentScene;
        if (s is null) return;

        if (!SceneIdBox.IsReadOnly)
        {
            var id = SceneIdBox.Text.Trim();
            if (id.Length > 0) s.Id = id;
        }
        s.Name = SceneNameBox.Text.Trim();
        s.Match.ProcessNames = SceneProcsBox.Text
            .Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        // 卡组以 DeckList 当前顺序为准（上移/下移直接改 s.Actions，这里再对齐一次展示）
        if (DeckList.ItemsSource is IEnumerable<string> deck)
            s.Actions = deck.ToList();
    }

    private void OnNewScene(object sender, RoutedEventArgs e)
    {
        FlushSceneEditor();
        var id = UniqueId("scene", _scenes.Select(s => s.Id));
        _scenes.Add(new Scene { Id = id, Name = "新场景", Match = new SceneMatch(), Actions = [] });
        _sceneIsNew.Add(id);
        RefreshSceneList(_scenes.Count - 1);
    }

    private void OnDeleteScene(object sender, RoutedEventArgs e)
    {
        if (_currentScene is null) return;
        var isDefault = _currentScene.Match.ProcessNames.Count == 0;
        var confirm = MessageBox.Show(this, $"删除场景「{_currentScene.Name}（{_currentScene.Id}）」？",
            "Decklet", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        if (isDefault && _scenes.Count > 1)
            MessageBox.Show(this, "提示：已删除默认场景，未匹配任何规则的程序将没有可用面板。",
                "Decklet", MessageBoxButton.OK, MessageBoxImage.Information);

        _sceneIsNew.Remove(_currentScene.Id);
        _scenes.Remove(_currentScene);
        _currentScene = null;
        RefreshSceneList(0);
    }

    private void OnDeckAdd(object sender, RoutedEventArgs e)
    {
        if (_currentScene is null || AddActionCombo.SelectedItem is not string id) return;
        if (_currentScene.Actions.Contains(id))
        {
            SaveStatusText.Text = "该动作已在卡组中。";
            return;
        }
        _currentScene.Actions.Add(id);
        DeckList.ItemsSource = _currentScene.Actions.ToList();
        DeckList.SelectedIndex = _currentScene.Actions.Count - 1;
    }

    private void OnDeckUp(object sender, RoutedEventArgs e) => MoveDeck(-1);
    private void OnDeckDown(object sender, RoutedEventArgs e) => MoveDeck(1);

    private void MoveDeck(int delta)
    {
        if (_currentScene is null) return;
        var i = DeckList.SelectedIndex;
        var j = i + delta;
        if (i < 0 || j < 0 || j >= _currentScene.Actions.Count) return;
        (_currentScene.Actions[i], _currentScene.Actions[j]) = (_currentScene.Actions[j], _currentScene.Actions[i]);
        DeckList.ItemsSource = _currentScene.Actions.ToList();
        DeckList.SelectedIndex = j;
    }

    private void OnDeckRemove(object sender, RoutedEventArgs e)
    {
        if (_currentScene is null) return;
        var i = DeckList.SelectedIndex;
        if (i < 0) return;
        _currentScene.Actions.RemoveAt(i);
        DeckList.ItemsSource = _currentScene.Actions.ToList();
        DeckList.SelectedIndex = Math.Min(i, _currentScene.Actions.Count - 1);
    }

    // ───────────────────────── 动作页 ─────────────────────────

    private void OnActionSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        FlushActionEditor();
        LoadActionEditor();
    }

    private void LoadActionEditor()
    {
        _syncing = true;
        var idx = ActionList.SelectedIndex;
        _currentAction = idx >= 0 && idx < _actions.Count ? _actions[idx] : null;

        ActionIdBox.Text = _currentAction?.Id ?? "";
        ActionIdBox.IsReadOnly = _currentAction is null || !_actionIsNew.Contains(_currentAction.Id);
        ActionNameBox.Text = _currentAction?.Name ?? "";
        ActionIconBox.Text = _currentAction?.Icon ?? "";
        ActionDescBox.Text = _currentAction?.Description ?? "";
        if (_currentAction is not null)
            TypeBox.SelectedIndex = (int)_currentAction.Type;
        RebuildParamFields();
        _syncing = false;
    }

    private void FlushActionEditor()
    {
        var a = _currentAction;
        if (a is null) return;

        if (!ActionIdBox.IsReadOnly)
        {
            var id = ActionIdBox.Text.Trim();
            if (id.Length > 0) a.Id = id;
        }
        a.Name = ActionNameBox.Text.Trim();
        a.Icon = ActionIconBox.Text.Trim();
        a.Description = string.IsNullOrWhiteSpace(ActionDescBox.Text) ? null : ActionDescBox.Text.Trim();
        if (TypeBox.SelectedIndex is >= 0 and < 6)
            a.Type = (ActionType)TypeBox.SelectedIndex;

        CollectParamValues(a);
    }

    private void OnTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _currentAction is null || TypeBox.SelectedIndex < 0) return;
        CollectParamValues(_currentAction);   // 保留同键值
        RebuildParamFields();
    }

    private void RebuildParamFields()
    {
        var type = _currentAction?.Type ?? ActionType.OpenUrl;
        var fields = ParamFieldsPerType[(int)Math.Min((int)type, ParamFieldsPerType.Length - 1)];

        _syncing = true;
        ParamPanel.Children.Clear();
        _paramRows.Clear();
        foreach (var (label, key) in fields)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
            row.Children.Add(new TextBlock { Text = label, Style = (Style)Resources["FieldLabel"] });
            var box = new TextBox { Width = 320 };
            if (_currentAction is not null && _currentAction.Params.TryGetValue(key, out var v))
                box.Text = v;
            row.Children.Add(box);
            ParamPanel.Children.Add(row);
            _paramRows.Add((key, box));
        }
        ParamHint.Text = ParamHintsPerType[(int)Math.Min((int)type, ParamHintsPerType.Length - 1)];
        _syncing = false;
    }

    private void CollectParamValues(ActionDefinition a)
    {
        if (_paramRows.Count == 0) return;
        a.Params = _paramRows
            .Where(r => !string.IsNullOrWhiteSpace(r.Box.Text))
            .ToDictionary(r => r.Key, r => r.Box.Text.Trim(), StringComparer.Ordinal);
    }

    private void OnNewAction(object sender, RoutedEventArgs e)
    {
        FlushActionEditor();
        var id = UniqueId("action", _actions.Select(a => a.Id));
        _actions.Add(new ActionDefinition { Id = id, Name = "新动作", Icon = "⚡", Type = ActionType.OpenUrl });
        _actionIsNew.Add(id);
        RefreshAddCombo();
        RefreshActionList(_actions.Count - 1);
    }

    private void OnDeleteAction(object sender, RoutedEventArgs e)
    {
        if (_currentAction is null) return;
        var a = _currentAction;
        var usedBy = _scenes.Where(s => s.Actions.Contains(a.Id)).Select(s => s.Name).ToList();
        var msg = $"删除动作「{a.Name}（{a.Id}）」？" +
                  (usedBy.Count > 0 ? $"\n\n注意：场景 {string.Join("、", usedBy)} 正在引用它，保存时会自动移除引用。" : "");
        var confirm = MessageBox.Show(this, msg, "Decklet", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        _actionIsNew.Remove(a.Id);
        _deletedActions.Add(a.Id);
        _actions.Remove(a);
        _currentAction = null;
        RefreshAddCombo();
        RefreshActionList(0);
    }

    private void OnExportPack(object sender, RoutedEventArgs e)
    {
        FlushActionEditor();
        var selected = ActionList.SelectedItems.Cast<string>()
            .Select(d => _actions.FirstOrDefault(a => ActionDisplay(a) == d))
            .Where(a => a is not null).Cast<ActionDefinition>()
            .ToList();
        if (selected.Count == 0)
        {
            SaveStatusText.Text = "请先在左侧列表选中要导出的动作（可多选）。";
            return;
        }

        var dlg = new SaveFileDialog
        {
            Filter = ActionPack.FileFilter,
            FileName = "我的动作包" + ActionPack.Extension,
            OverwritePrompt = true
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var fileName = Path.GetFileName(dlg.FileName);
            var manifest = new ActionPackManifest
            {
                Name = fileName.EndsWith(ActionPack.Extension, StringComparison.OrdinalIgnoreCase)
                    ? fileName[..^ActionPack.Extension.Length]
                    : Path.GetFileNameWithoutExtension(fileName),
                Version = "1.0"
            };
            var exported = ActionPack.Export(_store, selected.Select(a => a.Id), dlg.FileName, manifest);

            var msg = $"已导出 {exported.Count} 个动作：\n{string.Join("、", exported)}\n\n{dlg.FileName}";
            if (exported.Count < selected.Count)
                msg += "\n\n注意：尚未保存的新动作没有磁盘文件，未被导出（请先保存再导出）。";
            MessageBox.Show(this, msg, "Decklet", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Log.Error("动作包导出失败", ex);
            MessageBox.Show(this, $"导出失败：{ex.Message}", "Decklet", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnImportPack(object sender, RoutedEventArgs e)
    {
        FlushActionEditor();
        var dlg = new OpenFileDialog { Filter = ActionPack.FileFilter, CheckFileExists = true };
        if (dlg.ShowDialog(this) != true) return;

        PackPreview preview;
        try
        {
            preview = ActionPack.Preview(_store, dlg.FileName);
        }
        catch (Exception ex)
        {
            Log.Error("动作包预览失败", ex);
            MessageBox.Show(this, $"导入失败：{ex.Message}", "Decklet", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (!preview.Ok)
        {
            MessageBox.Show(this, $"导入失败：{preview.Error}", "Decklet", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var strategy = PackConflictStrategy.Skip;
        if (preview.Conflicts.Count > 0)
        {
            var msg = $"包「{preview.Manifest?.Name ?? Path.GetFileName(dlg.FileName)}」含 {preview.ActionIds.Count} 个动作，" +
                      $"其中 {preview.Conflicts.Count} 个与现有动作 ID 冲突：\n{string.Join("、", preview.Conflicts)}\n\n" +
                      "是 = 用包内版本覆盖现有动作\n否 = 跳过冲突动作，只导入其余\n取消 = 中止导入";
            var choice = MessageBox.Show(this, msg, "Decklet", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (choice == MessageBoxResult.Cancel) return;
            strategy = choice == MessageBoxResult.Yes ? PackConflictStrategy.Overwrite : PackConflictStrategy.Skip;
        }

        PackImportResult result;
        try
        {
            result = ActionPack.Import(_store, dlg.FileName, strategy);
        }
        catch (Exception ex)
        {
            Log.Error("动作包导入失败", ex);
            MessageBox.Show(this, $"导入失败：{ex.Message}", "Decklet", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (!result.Ok)
        {
            MessageBox.Show(this, $"导入失败：{result.Error}", "Decklet", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // 导入立即写入数据目录；把新动作并入内存列表（保留未保存的编辑）
        foreach (var id in result.Imported.Concat(result.Overwritten))
        {
            var def = ConfigStore.Load<ActionDefinition>(Path.Combine(_store.GetActionDir(id), "action.json"));
            if (def is null) continue;
            _actions.RemoveAll(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
            _actions.Add(def);
        }
        _actions = _actions.OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToList();
        RefreshAddCombo();
        RefreshActionList(0);

        var parts = new List<string>();
        if (result.Imported.Count > 0) parts.Add($"新导入 {result.Imported.Count} 个：{string.Join("、", result.Imported)}");
        if (result.Overwritten.Count > 0) parts.Add($"覆盖 {result.Overwritten.Count} 个：{string.Join("、", result.Overwritten)}");
        if (result.Skipped.Count > 0) parts.Add($"跳过冲突 {result.Skipped.Count} 个：{string.Join("、", result.Skipped)}");
        if (result.Rejected.Count > 0) parts.Add($"被拒 {result.Rejected.Count} 项：\n{string.Join("\n", result.Rejected)}");
        MessageBox.Show(this, string.Join("\n", parts) + "\n\n导入立即生效（不随保存/取消回滚），加入场景后即可使用。",
            "Decklet", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ───────────────────────── 通用页 ─────────────────────────

    private void OnHotkeyFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        HotkeyBox.SetResourceReference(TextBox.BorderBrushProperty, "BorderInvalid");   // 捕获中高亮提示"正在录制"

    private void OnHotkeyBlur(object sender, KeyboardFocusChangedEventArgs e) =>
        HotkeyBox.SetResourceReference(TextBox.BorderBrushProperty,
            HotkeyParser.TryParse(HotkeyBox.Text, out _) ? "BorderValid" : "BorderInvalid");

    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.Escape or Key.Tab)
            return;

        var name = WpfKeyNames.ToName(key);
        if (name is null) return;

        var mods = Keyboard.Modifiers;
        var parts = new List<string>(4);
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(name);

        HotkeyBox.Text = string.Join("+", parts);
        HotkeyBox.SetResourceReference(TextBox.BorderBrushProperty, "BorderValid");
    }

    // XAML 初始化即会触发 ValueChanged，此时标签尚未创建，必须空值保护
    private void OnColumnsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ColumnsVal is not null)
            ColumnsVal.Text = ((int)Math.Round(e.NewValue)).ToString();
    }

    private void OnButtonSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ButtonSizeVal is not null)
            ButtonSizeVal.Text = ((int)Math.Round(e.NewValue)).ToString();
    }

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OpacityVal is not null)
            OpacityVal.Text = $"{e.NewValue:P0}";
    }

    private void OnOpenDataFolder(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = _store.Root, UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("设置窗口：打开数据文件夹失败", ex); }
    }

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        FlushSceneEditor();
        FlushActionEditor();
        RefreshAddCombo();
    }

    // ───────────────────────── 保存 / 取消 ─────────────────────────

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private static string CurrentExePath => Environment.ProcessPath ?? "";

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (SaveAll()) Close();
    }

    /// <summary>应用 = 整体落盘但不关闭窗口，可继续编辑；之后再点"取消"不会回滚已应用的内容。</summary>
    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (SaveAll()) SaveStatusText.Text = "已应用，可继续编辑；取消不再回滚已应用的内容。";
    }

    /// <summary>整体落盘 + 重载（保存/应用共用）。校验或写入失败返回 false，并已在状态行给出原因。</summary>
    private bool SaveAll()
    {
        FlushSceneEditor();
        FlushActionEditor();

        // 校验
        if (!HotkeyParser.TryParse(HotkeyBox.Text, out _))
        {
            SaveStatusText.Text = "快捷键格式无效，请重新捕获。";
            HotkeyBox.SetResourceReference(TextBox.BorderBrushProperty, "BorderInvalid");
            return false;
        }
        var sceneIds = _scenes.Select(s => s.Id).ToList();
        if (sceneIds.Any(id => id.Length == 0))
        {
            SaveStatusText.Text = "存在未填写 ID 的场景。"; return false;
        }
        if (sceneIds.GroupBy(i => i, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
        {
            SaveStatusText.Text = "场景 ID 重复。"; return false;
        }
        var actionIds = _actions.Select(a => a.Id).ToList();
        if (actionIds.Any(id => id.Length == 0 || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            SaveStatusText.Text = "动作 ID 为空或包含文件名非法字符。"; return false;
        }
        var dup = actionIds.GroupBy(i => i, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null)
        {
            SaveStatusText.Text = $"动作 ID 重复：{dup.Key}"; return false;
        }

        // 已删除动作的引用从场景中摘除
        var removedRefs = new List<string>();
        foreach (var s in _scenes)
            foreach (var dead in _deletedActions)
                if (s.Actions.RemoveAll(x => string.Equals(x, dead, StringComparison.OrdinalIgnoreCase)) > 0)
                    removedRefs.Add($"{s.Id}:{dead}");

        try
        {
            var settings = new Settings
            {
                Hotkey = HotkeyBox.Text.Trim(),
                Theme = UiThemeParser.ToText((UiTheme)Math.Clamp(ThemeBox.SelectedIndex, 0, 2)),
                Panel = new PanelSettings
                {
                    Columns = Math.Clamp((int)Math.Round(ColumnsSlider.Value), 3, 10),
                    ButtonSize = Math.Clamp((int)Math.Round(ButtonSizeSlider.Value), 56, 120),
                    Opacity = Math.Clamp(OpacitySlider.Value, 0.5, 1.0)
                }
            };
            ConfigStore.Save(_store.SettingsFile, settings);
            ConfigStore.Save(_store.ScenesFile, new SceneConfigFile
            {
                Version = 1,
                SeedVersion = SeedData.Version,   // 经设置界面保存 = 用户自有配置，之后种子升级不再合并
                Scenes = _scenes
            });

            foreach (var a in _actions)
            {
                var dir = Path.Combine(_store.ActionsDir, a.Id);
                Directory.CreateDirectory(dir);
                ConfigStore.Save(Path.Combine(dir, "action.json"), a);
            }
            foreach (var dead in _deletedActions)
            {
                var dir = Path.Combine(_store.ActionsDir, dead);
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            Decklet.Platform.Autostart.SetEnabled(AutostartBox.IsChecked == true, CurrentExePath);
        }
        catch (Exception ex)
        {
            Log.Error("设置保存失败", ex);
            MessageBox.Show(this, $"保存失败：{ex.Message}", "Decklet", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }

        _deletedActions.Clear();
        _sceneIsNew.Clear();
        _actionIsNew.Clear();
        Log.Info($"设置界面保存完成（移除引用 {removedRefs.Count} 处）");
        _onSaved();
        return true;
    }

    private static string UniqueId(string prefix, IEnumerable<string> existing)
    {
        var set = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        var i = 1;
        while (set.Contains($"{prefix}-{i}")) i++;
        return $"{prefix}-{i}";
    }
}
