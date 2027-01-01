using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Decklet.Contracts.Wpf;
using Microsoft.Win32;

namespace Decklet.Plugins.RunCmd;

/// <summary>
/// Settings view for directory commands. Built on the host's shared theme (TitleText, Card,
/// InputBox, PrimaryButton, GhostButton, Switch ...) so its surfaces, typography and
/// controls stay identical to the main settings window in both light and dark themes.
/// </summary>
public partial class RunCmdSettingsView : UserControl, IPluginSettingsDirtyState
{
    public ObservableCollection<RunCmdEntryModel> Entries { get; }

    public IReadOnlyList<string> ShellOptions { get; } = ["cmd", "powershell"];

    /// <inheritdoc />
    public bool IsDirty { get; private set; }

    /// <inheritdoc />
    public bool RequiresHostReload { get; private set; }

    public RunCmdSettingsView()
    {
        InitializeComponent();

        Entries = new ObservableCollection<RunCmdEntryModel>(
            CommandStore.Load().Select(entry => new RunCmdEntryModel(entry)));
        foreach (var entry in Entries)
            entry.PropertyChanged += OnEntryPropertyChanged;

        DataContext = this;
        UpdateOrderState();
    }

    // ── List operations ───────────────────────────────────────────────────────

    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        var model = new RunCmdEntryModel(new CommandEntry { Name = "新命令", Icon = "🚀" });
        model.PropertyChanged += OnEntryPropertyChanged;
        Entries.Add(model);
        UpdateOrderState();
        MarkDirty();
        FocusField(model, "NameBox", selectAll: true);
    }

    private void OnMoveUpClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RunCmdEntryModel model })
            MoveEntry(model, -1);
    }

    private void OnMoveDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RunCmdEntryModel model })
            MoveEntry(model, +1);
    }

    private void MoveEntry(RunCmdEntryModel model, int offset)
    {
        var from = Entries.IndexOf(model);
        var to = from + offset;
        if (from < 0 || to < 0 || to >= Entries.Count)
            return;

        Entries.Move(from, to);
        UpdateOrderState();
        MarkDirty();
        FocusField(model, "NameBox", selectAll: false);
    }

    /// <summary>
    /// Two-stage delete: the first click arms the button for three seconds; a second
    /// click inside that window removes the entry. Prevents an accidental single click
    /// from destroying a configured command.
    /// </summary>
    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not RunCmdEntryModel model)
            return;

        if (button.Tag as string == "armed")
        {
            button.Tag = null;
            RemoveEntry(model);
            return;
        }

        button.Content = "确认删除？";
        button.SetResourceReference(Control.ForegroundProperty, "DangerBrush");
        button.Tag = "armed";

        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(3),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (button.Tag as string != "armed")
                return;
            button.Tag = null;
            button.Content = "删除";
            button.ClearValue(Control.ForegroundProperty);
        };
        timer.Start();
    }

    private void RemoveEntry(RunCmdEntryModel model)
    {
        var removedAt = Entries.IndexOf(model);
        if (removedAt < 0)
            return;

        model.PropertyChanged -= OnEntryPropertyChanged;
        Entries.Remove(model);
        UpdateOrderState();
        MarkDirty();

        if (Entries.Count > 0)
            FocusField(Entries[Math.Min(removedAt, Entries.Count - 1)], "NameBox", selectAll: false);
        else
            AddButton.Focus();
    }

    /// <summary>Refreshes position labels and arrow states without flagging unsaved edits.</summary>
    private void UpdateOrderState()
    {
        for (var i = 0; i < Entries.Count; i++)
        {
            var entry = Entries[i];
            entry.DisplayIndex = i + 1;
            entry.CanMoveUp = i > 0;
            entry.CanMoveDown = i < Entries.Count - 1;
        }

        EmptyState.Visibility = Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // These are derived/presentation-only properties, not user edits.
        if (e.PropertyName is nameof(RunCmdEntryModel.CanMoveUp)
            or nameof(RunCmdEntryModel.CanMoveDown)
            or nameof(RunCmdEntryModel.DisplayIndex)
            or nameof(RunCmdEntryModel.Title)
            or nameof(RunCmdEntryModel.IconPreview))
        {
            return;
        }

        MarkDirty();
    }

    private void MarkDirty()
    {
        IsDirty = true;
        StatusText.Text = string.Empty;
    }

    // ── Field helpers ─────────────────────────────────────────────────────────

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RunCmdEntryModel model })
            return;

        var dialog = new OpenFolderDialog { Title = "选择命令的工作目录" };
        if (!string.IsNullOrWhiteSpace(model.Directory) && Directory.Exists(model.Directory))
            dialog.InitialDirectory = model.Directory;

        if (dialog.ShowDialog() == true)
            model.Directory = dialog.FolderName;
    }

    private void FocusField(RunCmdEntryModel model, string fieldName, bool selectAll)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!Entries.Contains(model))
                return;

            EntriesList.UpdateLayout();
            if (EntriesList.ItemContainerGenerator.ContainerFromItem(model) is not ContentPresenter container)
                return;
            container.ApplyTemplate();
            if (EntriesList.ItemTemplate.FindName(fieldName, container) is not TextBox box)
                return;

            box.Focus();
            if (selectAll)
                box.SelectAll();
            box.BringIntoView();
        }));
    }

    // ── Save ──────────────────────────────────────────────────────────────────

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        for (var i = 0; i < Entries.Count; i++)
        {
            var entry = Entries[i];
            var title = string.IsNullOrWhiteSpace(entry.Name) ? $"第 {i + 1} 个命令" : $"命令「{entry.Name.Trim()}」";

            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                ShowStatus($"第 {i + 1} 个命令缺少名称。", isError: true);
                FocusField(entry, "NameBox", selectAll: false);
                return;
            }

            if (string.IsNullOrWhiteSpace(entry.Directory))
            {
                ShowStatus($"{title}缺少目录。", isError: true);
                FocusField(entry, "DirectoryBox", selectAll: false);
                return;
            }

            if (string.IsNullOrWhiteSpace(entry.Command))
            {
                ShowStatus($"{title}缺少要执行的命令。", isError: true);
                FocusField(entry, "CommandBox", selectAll: false);
                return;
            }
        }

        try
        {
            CommandStore.Save(Entries.Select(entry => entry.ToEntry()).ToList());
            IsDirty = false;
            // Providers captured their CommandEntry at Initialize(), so any saved change
            // needs the host to rebuild them before the panel reflects it.
            RequiresHostReload = true;
            ShowStatus($"已保存 {Entries.Count} 个命令。关闭本窗口后面板按钮将更新。", isError: false);
        }
        catch (Exception ex)
        {
            ShowStatus($"保存失败：{ex.Message}", isError: true);
        }
    }

    private void ShowStatus(string message, bool isError)
    {
        StatusText.Text = message;
        StatusText.SetResourceReference(
            TextBlock.ForegroundProperty, isError ? "DangerBrush" : "SuccessBrush");
    }
}
