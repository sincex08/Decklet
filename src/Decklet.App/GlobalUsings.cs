// 同时启用 WPF 与 WinForms（托盘 NotifyIcon）时，下列类型在两个框架重名，
// 全局别名统一指向 WPF 侧；WinForms 类型在 TrayHost 中经 WinForms 别名使用。
global using Application = System.Windows.Application;
global using Brush = System.Windows.Media.Brush;
global using Color = System.Windows.Media.Color;
global using Button = System.Windows.Controls.Button;
global using CheckBox = System.Windows.Controls.CheckBox;
global using ComboBox = System.Windows.Controls.ComboBox;
global using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
global using Control = System.Windows.Controls.Control;
global using KeyEventArgs = System.Windows.Input.KeyEventArgs;
global using ListBox = System.Windows.Controls.ListBox;
global using ListBoxItem = System.Windows.Controls.ListBoxItem;
global using MessageBox = System.Windows.MessageBox;
global using NativeMethods = Decklet.Platform.Win32.NativeMethods;
global using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
global using Orientation = System.Windows.Controls.Orientation;
global using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
global using TabControl = System.Windows.Controls.TabControl;
global using TabItem = System.Windows.Controls.TabItem;
global using TextBox = System.Windows.Controls.TextBox;
