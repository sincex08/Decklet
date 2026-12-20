using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Decklet.Contracts.Wpf;

namespace Decklet.Plugins.RunCmd;

/// <summary>
/// The plugin's management UI: a list of "run command in directory" entries, each mapped
/// to one panel button. Built from the host theme (PluginViewTheme + DynamicResource) so
/// it follows the host's light/dark theme. Entries can be reordered — the list order is
/// the panel button order, and the first nine slots map to number keys 1-9.
/// </summary>
public sealed class RunCmdSettingsView : UserControl, IPluginSettingsDirtyState
{
    private static readonly string[] ShellOptions = ["cmd", "powershell"];

    private readonly List<CommandEntry> _entries;
    private readonly List<EntryEditor> _editors = [];
    private readonly StackPanel _listPanel;
    private readonly ScrollViewer _listScroll;
    private readonly TextBlock _status;
    private readonly Button _addButton;

    /// <inheritdoc />
    public bool IsDirty { get; private set; }

    /// <inheritdoc />
    public bool RequiresHostReload { get; private set; }

    public RunCmdSettingsView()
    {
        _entries = CommandStore.Load();

        var root = PluginViewTheme.Root();

        root.Children.Add(PluginViewTheme.Hint(
            "每个条目对应面板上的一个按钮：在配置好的目录里打开终端并执行命令。" +
            "条目顺序即面板按钮顺序，前 9 个按钮可按数字键 1–9 直接执行。保存并关闭本窗口后面板立即更新。"));

        _listPanel = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        var scroll = new ScrollViewer
        {
            Content = _listPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 420,
            Margin = new Thickness(0, 0, 0, 12),
        };
        _listScroll = scroll;
        root.Children.Add(scroll);

        // Footer: ＋添加命令 on the left, 保存 on the right (host footer convention).
        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _addButton = PluginViewTheme.GhostButton("＋ 添加命令");
        _addButton.HorizontalAlignment = HorizontalAlignment.Left;
        _addButton.Click += (_, _) => AddEntry();
        Grid.SetColumn(_addButton, 0);
        footer.Children.Add(_addButton);

        var saveButton = PluginViewTheme.PrimaryButton("保存");
        saveButton.HorizontalAlignment = HorizontalAlignment.Right;
        saveButton.Click += (_, _) => Save();
        Grid.SetColumn(saveButton, 1);
        footer.Children.Add(saveButton);

        root.Children.Add(footer);

        _status = PluginViewTheme.StatusHint();
        root.Children.Add(_status);

        Content = root;
        RebuildList();
    }

    // ── List management ───────────────────────────────────────────────────────

    private void AddEntry()
    {
        _entries.Add(new CommandEntry { Name = "新命令", Icon = "🚀" });
        MarkDirty();
        RebuildList(focusIndex: _entries.Count - 1);
    }

    private void RemoveEntry(CommandEntry entry)
    {
        var removedAt = _entries.IndexOf(entry);
        _entries.Remove(entry);
        MarkDirty();
        // Keep keyboard flow on the list: the next entry (or the last one) takes focus;
        // an emptied list falls back to the add button.
        RebuildList(focusIndex: _entries.Count == 0
            ? null
            : Math.Min(removedAt, _entries.Count - 1), fallbackFocus: _addButton);
    }

    private void MoveEntry(int from, int to)
    {
        if (from < 0 || from >= _entries.Count || to < 0 || to >= _entries.Count || from == to)
        {
            return;
        }

        var entry = _entries[from];
        _entries.RemoveAt(from);
        _entries.Insert(to, entry);
        MarkDirty();
        // The clicked ▲/▼ dies with the rebuild — land on the moved entry instead.
        RebuildList(focusIndex: to);
    }

    /// <summary>Full rebuild keeps the code simple; list sizes are small.</summary>
    private void RebuildList(int? focusIndex = null, Control? fallbackFocus = null)
    {
        // Editing a field of the 12th entry used to snap the list back to the top on
        // every keystroke-driven rebuild; carry the scroll position across instead.
        var offset = _listScroll.VerticalOffset;
        // A rebuild replaces every editor, so the focused TextBox dies with it. The
        // caller names where focus should land (new entry / neighbour / add button).

        _editors.Clear();
        _listPanel.Children.Clear();

        for (var i = 0; i < _entries.Count; i++)
        {
            var editor = BuildEditor(_entries[i], i, _entries.Count);
            _editors.Add(editor);
            _listPanel.Children.Add(editor.Card);
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _listScroll.ScrollToVerticalOffset(offset);
            if (focusIndex is int fi && fi < _editors.Count)
            {
                _editors[fi].NameBox.Focus();
            }
            else
            {
                fallbackFocus?.Focus();
            }
        }));
    }

    // ── One entry card ────────────────────────────────────────────────────────

    private EntryEditor BuildEditor(CommandEntry entry, int index, int count)
    {
        var body = new Grid { Margin = new Thickness(0) };
        // 0: icon (with live preview) / row label — 1: main field — 2: shell / browse —
        // 3: delete — 4: reorder arrows.
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Row 1: icon + preview · name · shell · delete · reorder
        var iconBox = PluginViewTheme.Input(entry.Icon, width: 44, margin: new Thickness(0, 0, 0, 10));
        iconBox.MaxLength = 4;
        var iconPreview = BuildIconPreview(entry.Icon);
        iconBox.TextChanged += (_, _) =>
        {
            iconPreview.Text = string.IsNullOrWhiteSpace(iconBox.Text) ? "🚀" : iconBox.Text;
            MarkDirty();
        };
        var iconCell = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        iconCell.Children.Add(iconBox);
        iconCell.Children.Add(iconPreview);
        Grid.SetColumn(iconCell, 0);
        body.Children.Add(iconCell);

        var nameBox = PluginViewTheme.Input(entry.Name, width: double.NaN, margin: new Thickness(0, 0, 8, 10));
        nameBox.MaxLength = 24;
        nameBox.TextChanged += (_, _) => MarkDirty();
        Grid.SetColumn(nameBox, 1);
        body.Children.Add(nameBox);

        var shellCombo = PluginViewTheme.ComboBox(ShellOptions, entry.Shell, width: 110);
        shellCombo.MinHeight = 30;
        shellCombo.Margin = new Thickness(0, 0, 8, 10);
        shellCombo.SelectionChanged += (_, _) => MarkDirty();
        Grid.SetColumn(shellCombo, 2);
        body.Children.Add(shellCombo);

        var deleteButton = PluginViewTheme.GhostButton("删除", margin: new Thickness(0, 0, 8, 10));
        Grid.SetColumn(deleteButton, 3);
        body.Children.Add(deleteButton);

        var reorder = BuildReorderButtons(index, count);
        Grid.SetColumn(reorder, 4);
        body.Children.Add(reorder);

        // Row 2: directory (flexes with the window) · browse
        var dirLabel = PluginViewTheme.Label("目录", margin: new Thickness(0, 0, 0, 0));
        dirLabel.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(dirLabel, 0);
        Grid.SetRow(dirLabel, 1);
        body.Children.Add(dirLabel);

        var dirBox = PluginViewTheme.Input(entry.Directory, width: double.NaN, margin: new Thickness(0, 0, 8, 10));
        dirBox.TextChanged += (_, _) => MarkDirty();
        Grid.SetColumn(dirBox, 1);
        Grid.SetRow(dirBox, 1);
        body.Children.Add(dirBox);

        var browseButton = PluginViewTheme.GhostButton("浏览…", margin: new Thickness(0, 0, 0, 10));
        browseButton.Click += (_, _) => BrowseDirectory(dirBox);
        Grid.SetColumn(browseButton, 2);
        Grid.SetColumnSpan(browseButton, 2);
        Grid.SetRow(browseButton, 1);
        body.Children.Add(browseButton);

        // Row 3: command (flexes with the window)
        var cmdLabel = PluginViewTheme.Label("命令", margin: new Thickness(0, 0, 0, 0));
        cmdLabel.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(cmdLabel, 0);
        Grid.SetRow(cmdLabel, 2);
        body.Children.Add(cmdLabel);

        var cmdBox = PluginViewTheme.Input(entry.Command, width: double.NaN, margin: new Thickness(0, 0, 0, 10));
        cmdBox.TextChanged += (_, _) => MarkDirty();
        Grid.SetColumn(cmdBox, 1);
        Grid.SetColumnSpan(cmdBox, 3);
        Grid.SetRow(cmdBox, 2);
        body.Children.Add(cmdBox);

        // Row 4: flags
        var flagsRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var keepCheck = PluginViewTheme.Check("保持窗口打开", entry.KeepOpen, margin: new Thickness(0, 0, 24, 0));
        var elevatedCheck = PluginViewTheme.Check("以管理员身份运行（UAC）", entry.Elevated, margin: new Thickness(0));
        keepCheck.Checked += (_, _) => MarkDirty();
        keepCheck.Unchecked += (_, _) => MarkDirty();
        elevatedCheck.Checked += (_, _) => MarkDirty();
        elevatedCheck.Unchecked += (_, _) => MarkDirty();
        flagsRow.Children.Add(keepCheck);
        flagsRow.Children.Add(elevatedCheck);
        Grid.SetColumn(flagsRow, 0);
        Grid.SetColumnSpan(flagsRow, 5);
        Grid.SetRow(flagsRow, 3);
        body.Children.Add(flagsRow);

        for (var row = 0; row < 4; row++)
        {
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        var card = new Border
        {
            Background = GetBrush("CardBackgroundBrush"),
            BorderBrush = GetBrush("CardStrokeBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Child = body,
        };

        // Wire delete + reorder after construction (they close over the editor context).
        var editor = new EntryEditor(entry, iconBox, nameBox, dirBox, cmdBox, shellCombo, keepCheck, elevatedCheck, card);
        AttachDeleteBehavior(deleteButton, entry);
        AttachHover(card);
        return editor;
    }

    private static TextBlock BuildIconPreview(string icon)
    {
        var preview = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(icon) ? "🚀" : icon,
            FontSize = 21,
            Margin = new Thickness(8, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "面板按钮上的图标效果",
        };
        preview.FontFamily = new FontFamily("Segoe UI Emoji, Segoe UI Symbol, Segoe UI");
        return preview;
    }

    private StackPanel BuildReorderButtons(int index, int count)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
        };

        var up = PluginViewTheme.GhostButton("▲");
        up.Height = 24;
        up.Padding = new Thickness(4, 0, 4, 0);
        up.IsEnabled = index > 0;
        up.ToolTip = "上移（面板中的位置提前）";
        up.Click += (_, _) => MoveEntry(index, index - 1);

        var down = PluginViewTheme.GhostButton("▼");
        down.Height = 24;
        down.Padding = new Thickness(4, 0, 4, 0);
        down.Margin = new Thickness(0, 2, 0, 0);
        down.IsEnabled = index < count - 1;
        down.ToolTip = "下移（面板中的位置推后）";
        down.Click += (_, _) => MoveEntry(index, index + 1);

        panel.Children.Add(up);
        panel.Children.Add(down);
        return panel;
    }

    /// <summary>
    /// Two-stage delete: first click arms the button ("确认删除", danger colors) for
    /// three seconds; a second click inside the window removes the entry. Prevents the
    /// classic one-misclick-destroys-a-row accident (P1-5).
    /// </summary>
    private void AttachDeleteBehavior(Button button, CommandEntry entry)
    {
        DispatcherTimer? armTimer = null;

        void Disarm()
        {
            armTimer?.Stop();
            armTimer = null;
            button.Content = "删除";
            button.ClearValue(Control.ForegroundProperty);
            button.ClearValue(Control.BorderBrushProperty);
            button.Tag = null;
        }

        button.Click += (_, _) =>
        {
            if (button.Tag is "armed")
            {
                Disarm();
                RemoveEntry(entry);
                return;
            }

            button.Content = "确认删除?";
            button.SetResourceReference(Control.ForegroundProperty, "DangerBrush");
            button.SetResourceReference(Control.BorderBrushProperty, "DangerBrush");
            button.Tag = "armed";

            armTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(3),
            };
            armTimer.Tick += (_, _) => Disarm();
            armTimer.Start();
        };
    }

    /// <summary>Subtle row hover highlight (P2).</summary>
    private static void AttachHover(Border card)
    {
        card.MouseEnter += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "RowHoverBrush");
        card.MouseLeave += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
    }

    private void BrowseDirectory(TextBox target)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择命令的工作目录",
        };
        if (dialog.ShowDialog() == true)
        {
            target.Text = dialog.FolderName;
        }
    }

    // ── Save / dirty ──────────────────────────────────────────────────────────

    private static Brush GetBrush(string key) =>
        (Brush)(Application.Current?.TryFindResource(key) ?? Brushes.Transparent);

    private void MarkDirty() => IsDirty = true;

    private void Save()
    {
        foreach (var editor in _editors)
        {
            editor.SyncBack();
        }

        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                PluginViewTheme.SetStatus(_status, $"第 {i + 1} 个命令缺少名称。", isError: true);
                return;
            }

            if (string.IsNullOrWhiteSpace(entry.Directory))
            {
                PluginViewTheme.SetStatus(_status, $"命令「{entry.Name}」缺少目录。", isError: true);
                return;
            }

            if (string.IsNullOrWhiteSpace(entry.Command))
            {
                PluginViewTheme.SetStatus(_status, $"命令「{entry.Name}」缺少要执行的命令。", isError: true);
                return;
            }
        }

        try
        {
            CommandStore.Save(_entries);
            IsDirty = false;
            // Every provider captured its own CommandEntry instance at Initialize()
            // (RunCmdPlugin.Initialize → new RunCmdProvider(entry)), so renaming or
            // re-pointing a command is invisible to the panel until the host rebuilds
            // the providers. Any saved change therefore needs a reload.
            RequiresHostReload = true;
            PluginViewTheme.SetStatus(_status, $"已保存 {_entries.Count} 个命令。关闭本窗口后面板按钮将更新。", isError: false);
        }
        catch (Exception ex)
        {
            PluginViewTheme.SetStatus(_status, $"保存失败：{ex.Message}", isError: true);
        }
    }
}

/// <summary>One row of editor state: the entry plus its live input controls.</summary>
internal sealed class EntryEditor(
    CommandEntry entry,
    TextBox iconBox,
    TextBox nameBox,
    TextBox dirBox,
    TextBox cmdBox,
    System.Windows.Controls.ComboBox shellCombo,
    CheckBox keepCheck,
    CheckBox elevatedCheck,
    Border card)
{
    public Border Card { get; } = card;

    /// <summary>Name field — the natural landing spot after add / remove / reorder.</summary>
    public TextBox NameBox => nameBox;

    public void SyncBack()
    {
        entry.Icon = iconBox.Text.Trim();
        entry.Name = nameBox.Text.Trim();
        entry.Directory = dirBox.Text.Trim();
        entry.Command = cmdBox.Text;
        entry.Shell = shellCombo.SelectedItem as string ?? "cmd";
        entry.KeepOpen = keepCheck.IsChecked == true;
        entry.Elevated = elevatedCheck.IsChecked == true;
    }
}
