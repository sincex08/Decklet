using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Decklet.Core.Data;
using Decklet.Core.Logging;
using Decklet.Core.Models;
using Decklet.Core.Parsing;
using Decklet.Platform;

namespace Decklet.App;

/// <summary>
/// 可视化配置界面（Avalonia）：通用 / 场景 / 动作 三个导航页。
/// 编辑在内存副本上进行，"保存"整体落盘 + 重载（热键自动重注册）；"应用"同保存但不关窗；"取消"丢弃。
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
        "powerShell — 运行 PowerShell",
        "openTerminal — 在目录开终端并运行指令"
    ];

    /// <summary>字段种类：Text=文本；Bool=三态下拉（未选=不写入该键，用默认行为）。</summary>
    private enum FieldKind { Text, Bool }

    private sealed record ParamField(string Label, string Key, FieldKind Kind = FieldKind.Text);

    private static readonly ParamField[][] ParamFieldsPerType =
    [
        [new("网址", "url")],
        [new("路径", "path")],
        [new("程序路径", "path"), new("启动参数", "args"), new("工作目录", "workingDir"), new("管理员运行", "elevated", FieldKind.Bool)],
        [new("命令", "path"), new("参数", "args"), new("显示窗口", "visible", FieldKind.Bool), new("等待完成", "waitForExit", FieldKind.Bool)],
        [new("按键组合", "keys"), new("输入文本", "text")],
        [new("内联脚本", "script"), new("脚本文件", "scriptFile"), new("显示窗口", "visible", FieldKind.Bool),
         new("引擎", "executable")],
    ];

    private static readonly string?[] ParamHintsPerType =
    [
        "不带协议时自动补 https://",
        "支持 %环境变量%；相对路径相对动作文件夹",
        "管理员运行=启动时弹 UAC；未选 = 普通权限启动",
        "显示窗口默认否（隐藏执行）；等待完成默认否（发完即走）",
        "按键组合与输入文本二选一，如 Ctrl+Shift+T",
        "内联脚本与脚本文件二选一；显示窗口默认否"
    ];

    private static readonly string[] ThemeDisplayNames = ["跟随系统", "深色", "浅色"];
    private static readonly string[] BoolChoices = ["默认", "true", "false"];
    private static readonly string[] TriChoices = ["未选", "true", "false"];

    private readonly ConfigStore _store;
    private readonly Action _onSaved;
    private readonly Action _onClosed;

    private List<Scene> _scenes = new();
    private List<ActionDefinition> _actions = new();
    private readonly HashSet<string> _deletedActions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sceneIsNew = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _actionIsNew = new(StringComparer.OrdinalIgnoreCase);

    private Scene? _currentScene;
    private ActionDefinition? _currentAction;
    private readonly List<(string Key, Control Control)> _paramRows = new();
    private bool _syncing;

    public SettingsWindow(ConfigStore store, Action onSaved, Action onClosed)
    {
        _store = store;
        _onSaved = onSaved;
        _onClosed = onClosed;
        InitializeComponent();

        TypeBox.ItemsSource = TypeDisplayNames;
        ThemeBox.ItemsSource = ThemeDisplayNames;
        DataRootText.Text = _store.Root;
        NavList.SelectedIndex = 0;

        HotkeyBox.AddHandler(KeyDownEvent, OnHotkeyKeyDown, RoutingStrategies.Tunnel);
        Closed += (_, _) => _onClosed();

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
        ThemeBox.SelectedIndex = (int)UiThemeParser.Parse(config.Settings.Theme);
        ColumnsSlider.Value = config.Settings.Panel.Columns;
        ButtonSizeSlider.Value = config.Settings.Panel.ButtonSize;
        OpacitySlider.Value = config.Settings.Panel.Opacity;
        AutostartBox.IsChecked = Autostart.IsEnabled(CurrentExePath);
        WatchdogBox.IsChecked = Watchdog.IsEnabled();

        RefreshSceneList(0);
        RefreshActionList(0);
        RefreshAddCombo();
    }

    private static string CurrentExePath => Environment.ProcessPath ?? "";

    private static string SceneDisplay(Scene s) => string.IsNullOrWhiteSpace(s.Name) ? s.Id : $"{s.Name}（{s.Id}）";
    private static string ActionDisplay(ActionDefinition a) => $"{a.Icon} {a.Name}（{a.Id}）";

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

    // ───────────────────────── 导航页切换 ─────────────────────────

    private void NavList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        var tag = (NavList.SelectedItem as ListBoxItem)?.Tag as string;
        GeneralPage.IsVisible = tag == "general";
        ScenesPage.IsVisible = tag == "scenes";
        ActionsPage.IsVisible = tag == "actions";
        FlushSceneEditor();
        FlushActionEditor();
        RefreshAddCombo();
    }

    // ───────────────────────── 场景页 ─────────────────────────

    private void OnSceneSelected(object? sender, SelectionChangedEventArgs e)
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
        DeckList.ItemsSource = _currentScene?.Actions.Select(ToDeckRow).ToList() ?? new List<DeckRow>();
        _syncing = false;
    }

    /// <summary>卡组列表展示行：英文 id + 中文名，便于辨认。</summary>
    private sealed class DeckRow(string id, string display)
    {
        public string Id { get; } = id;
        public override string ToString() => display;
    }

    private DeckRow ToDeckRow(string id) =>
        new(id, _actions.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) is { } a
            ? $"{id}（{a.Name}）"
            : $"{id}（动作不存在）");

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
        if (DeckList.ItemsSource is IEnumerable<DeckRow> deck)
            s.Actions = deck.Select(r => r.Id).ToList();
    }

    private void OnNewScene(object? sender, RoutedEventArgs e)
    {
        FlushSceneEditor();
        var id = UniqueId("scene", _scenes.Select(s => s.Id));
        _scenes.Add(new Scene { Id = id, Name = "新场景", Match = new SceneMatch(), Actions = [] });
        _sceneIsNew.Add(id);
        RefreshSceneList(_scenes.Count - 1);
    }

    private async void OnDeleteScene(object? sender, RoutedEventArgs e)
    {
        if (_currentScene is null) return;
        var confirm = await Dialogs.Show(this, $"删除场景「{_currentScene.Name}（{_currentScene.Id}）」？", "删除", "取消");
        if (confirm != 0) return;
        if (_currentScene.Match.ProcessNames.Count == 0 && _scenes.Count > 1)
            await Dialogs.Show(this, "提示：已删除默认场景，未匹配任何规则的程序将没有可用面板。", "知道了");

        _sceneIsNew.Remove(_currentScene.Id);
        _scenes.Remove(_currentScene);
        _currentScene = null;
        RefreshSceneList(0);
    }

    private void OnDeckAdd(object? sender, RoutedEventArgs e)
    {
        if (_currentScene is null || AddActionCombo.SelectedItem is not string id) return;
        if (_currentScene.Actions.Contains(id))
        {
            SaveStatusText.Text = "该动作已在卡组中。";
            return;
        }
        _currentScene.Actions.Add(id);
        DeckList.ItemsSource = _currentScene.Actions.Select(ToDeckRow).ToList();
        DeckList.SelectedIndex = _currentScene.Actions.Count - 1;
    }

    private void OnDeckUp(object? sender, RoutedEventArgs e) => MoveDeck(-1);
    private void OnDeckDown(object? sender, RoutedEventArgs e) => MoveDeck(1);

    private void MoveDeck(int delta)
    {
        if (_currentScene is null) return;
        var i = DeckList.SelectedIndex;
        var j = i + delta;
        if (i < 0 || j < 0 || j >= _currentScene.Actions.Count) return;
        (_currentScene.Actions[i], _currentScene.Actions[j]) = (_currentScene.Actions[j], _currentScene.Actions[i]);
        DeckList.ItemsSource = _currentScene.Actions.Select(ToDeckRow).ToList();
        DeckList.SelectedIndex = j;
    }

    private void OnDeckRemove(object? sender, RoutedEventArgs e)
    {
        if (_currentScene is null) return;
        var i = DeckList.SelectedIndex;
        if (i < 0) return;
        _currentScene.Actions.RemoveAt(i);
        DeckList.ItemsSource = _currentScene.Actions.Select(ToDeckRow).ToList();
        DeckList.SelectedIndex = Math.Min(i, _currentScene.Actions.Count - 1);
    }

    // ───────────────────────── 动作页 ─────────────────────────

    private void OnActionSelected(object? sender, SelectionChangedEventArgs e)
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
        if (TypeBox.SelectedIndex is >= 0 and < 7)
            a.Type = (ActionType)TypeBox.SelectedIndex;

        CollectParamValues(a);
    }

    private void OnTypeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _currentAction is null || TypeBox.SelectedIndex < 0) return;
        CollectParamValues(_currentAction);   // 保留同键值
        RebuildParamFields();
    }

    private void RebuildParamFields()
    {
        var type = _currentAction?.Type ?? ActionType.OpenUrl;

        _syncing = true;
        ParamPanel.Children.Clear();
        _paramRows.Clear();
        _ruleRows.Clear();   // 规则行随面板重建，残留旧行会在切动作时无限累积

        if (type == ActionType.OpenTerminal)
        {
            BuildOpenTerminalPanel();
            ParamHint.Text = "目录来源=资源管理器当前活动标签；规则按顺序检测文件，同一文件可配多行；" +
                             "多条命中弹面板选择、无命中面板内提示；规则里未选的选项沿用下方动作级默认";
        }
        else
        {
            var fields = ParamFieldsPerType[(int)Math.Min((int)type, ParamFieldsPerType.Length - 1)];
            foreach (var field in fields)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                row.Children.Add(MakeLabel(field.Label));
                Control control = field.Kind == FieldKind.Bool
                    ? MakeBoolCombo(field.Key)
                    : new TextBox { Width = 320 };
                if (_currentAction is not null && _currentAction.Params.TryGetValue(field.Key, out var v) &&
                    control is TextBox box)
                    box.Text = v;
                row.Children.Add(control);
                ParamPanel.Children.Add(row);
                _paramRows.Add((field.Key, control));
            }
            ParamHint.Text = ParamHintsPerType[(int)Math.Min((int)type, ParamHintsPerType.Length - 1)];
        }
        _syncing = false;
    }

    private static TextBlock MakeLabel(string text) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center, MinWidth = 92, Margin = new Thickness(0, 0, 14, 0) };

    private ComboBox MakeBoolCombo(string key)
    {
        var combo = new ComboBox { Width = 120, VerticalAlignment = VerticalAlignment.Center, ItemsSource = BoolChoices };
        var current = _currentAction?.Params.TryGetValue(key, out var v) == true ? v : "";
        combo.SelectedIndex = (current ?? "").Trim().ToLowerInvariant() switch
        {
            "true" or "1" => 1,
            "false" or "0" => 2,
            _ => 0,
        };
        return combo;
    }

    private void CollectParamValues(ActionDefinition a)
    {
        if (_paramRows.Count == 0) return;
        if (a.Type == ActionType.OpenTerminal)
        {
            CollectOpenTerminalParams(a);
            return;
        }
        a.Params = _paramRows
            .Select(r => (r.Key, Value: r.Control switch
            {
                TextBox t => t.Text,
                ComboBox c => c.SelectedIndex switch { 1 => "true", 2 => "false", _ => "" },
                _ => ""
            }))
            .Where(r => !string.IsNullOrWhiteSpace(r.Value))
            .ToDictionary(r => r.Key, r => r.Value.Trim(), StringComparer.Ordinal);
    }

    // ───────────────────────── openTerminal 专用面板 ─────────────────────────

    private readonly List<(TextBox Detect, TextBox Command, ComboBox Admin, ComboBox Keep, Button Delete)> _ruleRows = new();
    private ComboBox? _otShell;
    private ComboBox? _otDirSource;
    private TextBox? _otFixedPath;

    private static readonly string[] OtShellChoices = ["cmd（默认）", "powershell"];
    private static readonly string[] OtDirChoices = ["explorer（资源管理器当前目录，默认）", "fixed（固定目录）", "none（默认工作目录）"];

    private void BuildOpenTerminalPanel()
    {
        var p = _currentAction?.Params;

        var shellRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        shellRow.Children.Add(MakeLabel("终端"));
        _otShell = new ComboBox { Width = 200, ItemsSource = OtShellChoices };
        _otShell.SelectedIndex = string.Equals(p?.GetValueOrDefault("shell"), "powershell", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        shellRow.Children.Add(_otShell);
        ParamPanel.Children.Add(shellRow);

        var dirRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        dirRow.Children.Add(MakeLabel("目录来源"));
        _otDirSource = new ComboBox { Width = 300, ItemsSource = OtDirChoices };
        _otDirSource.SelectedIndex = (p?.GetValueOrDefault("dirSource") ?? "explorer").Trim().ToLowerInvariant() switch
        {
            "fixed" => 1,
            "none" => 2,
            _ => 0,
        };
        dirRow.Children.Add(_otDirSource);
        ParamPanel.Children.Add(dirRow);

        var pathRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        pathRow.Children.Add(MakeLabel("固定目录"));
        _otFixedPath = new TextBox { Width = 320 };
        _otFixedPath.Text = p?.GetValueOrDefault("path") ?? "";
        pathRow.Children.Add(_otFixedPath);
        ParamPanel.Children.Add(pathRow);

        var header = new TextBlock
        {
            Text = "规则（按顺序匹配目录中的检测文件）",
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            Margin = new Thickness(0, 10, 0, 0),
        };
        ParamPanel.Children.Add(header);

        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("160,*,80,96,34") };
        foreach (var (h, col) in new[] { ("检测文件", 0), ("指令", 1), ("管理员", 2), ("保持窗口", 3) })
            headerRow.Children.Add(new TextBlock
            {
                Text = h, FontSize = 11, Opacity = 0.6, [Grid.ColumnProperty] = col,
                VerticalAlignment = VerticalAlignment.Center,
            });
        ParamPanel.Children.Add(headerRow);

        foreach (var rule in TerminalRules.Parse(p?.GetValueOrDefault("rules")))
            AddRuleRow(rule);

        var addBtn = new Button { Content = "＋ 添加规则", Margin = new Thickness(0, 6, 0, 0) };
        addBtn.Click += (_, _) => AddRuleRow();
        ParamPanel.Children.Add(addBtn);

        var defaultsHeader = new TextBlock
        {
            Text = "动作级默认（规则里未选时生效）",
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            Margin = new Thickness(0, 12, 0, 0),
        };
        ParamPanel.Children.Add(defaultsHeader);

        var adminRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        adminRow.Children.Add(MakeLabel("管理员运行"));
        var adminCombo = new ComboBox { Width = 120, ItemsSource = TriChoices, SelectedIndex = BoolComboIndex(p?.GetValueOrDefault("elevated")) };
        adminRow.Children.Add(adminCombo);
        ParamPanel.Children.Add(adminRow);
        _paramRows.Add(("elevated", adminCombo));

        var keepRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        keepRow.Children.Add(MakeLabel("保持窗口"));
        var keepCombo = new ComboBox { Width = 120, ItemsSource = TriChoices, SelectedIndex = BoolComboIndex(p?.GetValueOrDefault("keepOpen")) };
        keepRow.Children.Add(keepCombo);
        ParamPanel.Children.Add(keepRow);
        _paramRows.Add(("keepOpen", keepCombo));
    }

    private static int BoolComboIndex(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "true" or "1" => 1,
        "false" or "0" => 2,
        _ => 0,
    };

    private void AddRuleRow(TerminalRule? rule = null)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("160,*,80,96,34"), ColumnSpacing = 6 };

        var detect = new TextBox { [Grid.ColumnProperty] = 0 };
        detect.Text = rule?.DetectFile ?? "";
        row.Children.Add(detect);

        var command = new TextBox { [Grid.ColumnProperty] = 1 };
        command.Text = rule?.Command ?? "";
        row.Children.Add(command);

        var admin = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = TriChoices, SelectedIndex = rule?.Admin == true ? 1 : 0, [Grid.ColumnProperty] = 2 };
        row.Children.Add(admin);

        var keep = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = TriChoices, SelectedIndex = rule?.Keep == true ? 1 : 0, [Grid.ColumnProperty] = 3 };
        row.Children.Add(keep);

        var delete = new Button { Content = "✕", Width = 30, [Grid.ColumnProperty] = 4 };
        ToolTip.SetTip(delete, "删除此规则");
        row.Children.Add(delete);

        var entry = (detect, command, admin, keep, delete);
        delete.Click += (_, _) =>
        {
            ParamPanel.Children.Remove(row);
            _ruleRows.Remove(entry);
        };
        _ruleRows.Add(entry);
        ParamPanel.Children.Add(row);
    }

    private void CollectOpenTerminalParams(ActionDefinition a)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);

        if (_otShell?.SelectedIndex == 1) dict["shell"] = "powershell";
        switch (_otDirSource?.SelectedIndex ?? 0)
        {
            case 1: dict["dirSource"] = "fixed"; break;
            case 2: dict["dirSource"] = "none"; break;
        }
        if (!string.IsNullOrWhiteSpace(_otFixedPath?.Text)) dict["path"] = _otFixedPath.Text.Trim();

        foreach (var r in _ruleRows.Where(r => !string.IsNullOrWhiteSpace(r.Detect.Text)))
        {
            var line = TerminalRules.ToLine(new TerminalRule(
                r.Detect.Text.Trim(), r.Command.Text.Trim(),
                r.Admin.SelectedIndex == 1 ? true : null,
                r.Keep.SelectedIndex == 1 ? true : null));
            dict["rules"] = dict.TryGetValue("rules", out var existing) ? existing + "\n" + line : line;
        }

        foreach (var (key, control) in _paramRows)
        {
            if (control is ComboBox c && c.SelectedIndex is 1 or 2)
                dict[key] = c.SelectedIndex == 1 ? "true" : "false";
        }

        a.Params = dict;
    }

    // ───────────────────────── 动作增删 / 导入导出 ─────────────────────────

    private void OnNewAction(object? sender, RoutedEventArgs e)
    {
        FlushActionEditor();
        var id = UniqueId("action", _actions.Select(a => a.Id));
        _actions.Add(new ActionDefinition { Id = id, Name = "新动作", Icon = "⚡", Type = ActionType.OpenUrl });
        _actionIsNew.Add(id);
        RefreshAddCombo();
        RefreshActionList(_actions.Count - 1);
    }

    private async void OnDeleteAction(object? sender, RoutedEventArgs e)
    {
        if (_currentAction is null) return;
        var a = _currentAction;
        var usedBy = _scenes.Where(s => s.Actions.Contains(a.Id)).Select(s => s.Name).ToList();
        var msg = $"删除动作「{a.Name}（{a.Id}）」？" +
                  (usedBy.Count > 0 ? $"\n\n注意：场景 {string.Join("、", usedBy)} 正在引用它，保存时会自动移除引用。" : "");
        if (await Dialogs.Show(this, msg, "删除", "取消") != 0) return;

        _actionIsNew.Remove(a.Id);
        _deletedActions.Add(a.Id);
        _actions.Remove(a);
        _currentAction = null;
        RefreshAddCombo();
        RefreshActionList(0);
    }

    private async void OnExportPack(object? sender, RoutedEventArgs e)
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

        var type = new FilePickerFileType("Decklet 动作包") { Patterns = ["*.decklet.zip"] };
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = "我的动作包" + ActionPack.Extension,
            FileTypeChoices = [type],
        });
        if (file is null) return;
        var path = file.Path.LocalPath;

        try
        {
            var fileName = Path.GetFileName(path);
            var manifest = new ActionPackManifest
            {
                Name = fileName.EndsWith(ActionPack.Extension, StringComparison.OrdinalIgnoreCase)
                    ? fileName[..^ActionPack.Extension.Length]
                    : Path.GetFileNameWithoutExtension(fileName),
                Version = "1.0"
            };
            var exported = ActionPack.Export(_store, selected.Select(a => a.Id), path, manifest);

            var msg = $"已导出 {exported.Count} 个动作：\n{string.Join("、", exported)}\n\n{path}";
            if (exported.Count < selected.Count)
                msg += "\n\n注意：尚未保存的新动作没有磁盘文件，未被导出（请先保存再导出）。";
            await Dialogs.Show(this, msg, "确定");
        }
        catch (Exception ex)
        {
            Log.Error("动作包导出失败", ex);
            await Dialogs.Show(this, $"导出失败：{ex.Message}", "确定");
        }
    }

    private async void OnImportPack(object? sender, RoutedEventArgs e)
    {
        FlushActionEditor();
        var type = new FilePickerFileType("Decklet 动作包") { Patterns = ["*.decklet.zip"] };
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            FileTypeFilter = [type],
            AllowMultiple = false,
        });
        if (files.Count == 0) return;
        var path = files[0].Path.LocalPath;

        PackPreview preview;
        try
        {
            preview = ActionPack.Preview(_store, path);
        }
        catch (Exception ex)
        {
            Log.Error("动作包预览失败", ex);
            await Dialogs.Show(this, $"导入失败：{ex.Message}", "确定");
            return;
        }
        if (!preview.Ok)
        {
            await Dialogs.Show(this, $"导入失败：{preview.Error}", "确定");
            return;
        }

        var strategy = PackConflictStrategy.Skip;
        if (preview.Conflicts.Count > 0)
        {
            var msg = $"包「{preview.Manifest?.Name ?? Path.GetFileName(path)}」含 {preview.ActionIds.Count} 个动作，" +
                      $"其中 {preview.Conflicts.Count} 个与现有动作 ID 冲突：\n{string.Join("、", preview.Conflicts)}\n\n选择处理方式：";
            var choice = await Dialogs.Show(this, msg, "覆盖", "跳过冲突", "取消");
            if (choice == 2) return;
            strategy = choice == 0 ? PackConflictStrategy.Overwrite : PackConflictStrategy.Skip;
        }

        PackImportResult result;
        try
        {
            result = ActionPack.Import(_store, path, strategy);
        }
        catch (Exception ex)
        {
            Log.Error("动作包导入失败", ex);
            await Dialogs.Show(this, $"导入失败：{ex.Message}", "确定");
            return;
        }
        if (!result.Ok)
        {
            await Dialogs.Show(this, $"导入失败：{result.Error}", "确定");
            return;
        }

        // 导入立即写入数据目录；把新动作并入内存列表（保留未保存的编辑）
        foreach (var id in result.Imported.Concat(result.Overwritten))
        {
            var def = ConfigStore.Load<ActionDefinition>(Path.Combine(_store.GetActionDir(id), "action.json"));
            if (def is null) continue;
            _actions.RemoveAll(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            _actions.Add(def);
        }
        _actions = _actions.OrderBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToList();
        RefreshAddCombo();
        RefreshActionList(0);

        var parts = new List<string>();
        if (result.Imported.Count > 0) parts.Add($"新导入 {result.Imported.Count} 个：{string.Join("、", result.Imported)}");
        if (result.Overwritten.Count > 0) parts.Add($"覆盖 {result.Overwritten.Count} 个：{string.Join("、", result.Overwritten)}");
        if (result.Skipped.Count > 0) parts.Add($"跳过冲突 {result.Skipped.Count} 个：{string.Join("、", result.Skipped)}");
        if (result.Rejected.Count > 0) parts.Add($"被拒 {result.Rejected.Count} 项：\n{string.Join("\n", result.Rejected)}");
        await Dialogs.Show(this,
            string.Join("\n", parts) + "\n\n导入立即生效（不随保存/取消回滚），加入场景后即可使用。", "确定");
    }

    // ───────────────────────── 通用页 ─────────────────────────

    private void OnHotkeyKeyDown(object? sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (AvaloniaKeyNames.IsModifier(e.Key)) return;

        var name = AvaloniaKeyNames.ToName(e.Key);
        if (name is null) return;

        var mods = e.KeyModifiers;
        var parts = new List<string>(4);
        if (mods.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (mods.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (mods.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        parts.Add(name);

        HotkeyBox.Text = string.Join("+", parts);
    }

    // XAML 初始化即会触发 ValueChanged，此时命名控件字段尚未赋值，必须判空
    private void OnColumnsChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (ColumnsVal is not null)
            ColumnsVal.Text = ((int)Math.Round(e.NewValue)).ToString();
    }

    private void OnButtonSizeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (ButtonSizeVal is not null)
            ButtonSizeVal.Text = ((int)Math.Round(e.NewValue)).ToString();
    }

    private void OnOpacityChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (OpacityVal is not null)
            OpacityVal.Text = $"{e.NewValue:P0}";
    }

    private void OnOpenDataFolder(object? sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = _store.Root, UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("设置窗口：打开数据文件夹失败", ex); }
    }

    // ───────────────────────── 保存 / 应用 / 取消 ─────────────────────────

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        if (SaveAll()) Close();
    }

    /// <summary>应用 = 整体落盘但不关闭窗口，可继续编辑；之后再点"取消"不会回滚已应用的内容。</summary>
    private void OnApply(object? sender, RoutedEventArgs e)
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
            Autostart.SetEnabled(AutostartBox.IsChecked == true, CurrentExePath);
            Watchdog.SetEnabled(WatchdogBox.IsChecked == true, CurrentExePath);
        }
        catch (Exception ex)
        {
            Log.Error("设置保存失败", ex);
            Dialogs.Show(this, $"保存失败：{ex.Message}", "确定");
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
