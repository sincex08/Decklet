using System.Text;
using System.Windows.Forms;
using Decklet.Contracts;
using Decklet.Core;

namespace Decklet.Platform;

/// <summary>
/// Framework-level implementation of <see cref="IHostServices"/> available
/// to plugins. Clipboard and dialogs use WinForms (already referenced by the
/// csproj); path resolution uses <see cref="DataPaths"/> from Core.
/// </summary>
internal sealed class HostServices : IHostServices, IPluginHostEnvironment
{
    private readonly IDeckletLogger _logger;

    internal HostServices(IDeckletLogger logger)
    {
        _logger = logger;
    }

    public IDeckletLogger Logger => _logger;

    public string DataDirectory => DataPaths.Resolve();

    public Version HostVersion => PluginHost.HostVersion;

    // ── Clipboard ───────────────────────────────────────────────────────────

    public void SetClipboard(string text)
    {
        try
        {
            // STA thread is required for clipboard access
            var thread = new Thread(() =>
            {
                try { Clipboard.SetText(text); }
                catch (Exception ex) { _logger.Error("SetClipboard failed.", ex); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
        }
        catch (Exception ex)
        {
            _logger.Error("SetClipboard thread failed.", ex);
        }
    }

    public string? GetClipboard()
    {
        string? result = null;
        try
        {
            var thread = new Thread(() =>
            {
                try { result = Clipboard.ContainsText() ? Clipboard.GetText() : null; }
                catch (Exception ex) { _logger.Error("GetClipboard failed.", ex); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
        }
        catch (Exception ex)
        {
            _logger.Error("GetClipboard thread failed.", ex);
        }
        return result;
    }

    // ── Path resolution ─────────────────────────────────────────────────────

    public string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        // Expand environment variables
        var expanded = Environment.ExpandEnvironmentVariables(path);

        // A bare file name such as "notepad.exe" is a PATH lookup, not a path relative to
        // the actions folder. Resolving it here would make Process.Start look for
        // <data>\actions\notepad.exe and fail.
        if (!expanded.Contains(Path.DirectorySeparatorChar)
            && !expanded.Contains(Path.AltDirectorySeparatorChar))
        {
            return expanded;
        }

        // If already absolute, return as-is
        if (Path.IsPathRooted(expanded))
            return Path.GetFullPath(expanded);

        // Resolve relative paths against the per-user actions folder
        var actionsRoot = Path.Combine(DataPaths.Resolve(), "actions");
        Directory.CreateDirectory(actionsRoot);
        var resolved    = Path.GetFullPath(Path.Combine(actionsRoot, expanded));
        return resolved;
    }

    // ── Notifications ───────────────────────────────────────────────────────

    public Task ShowNotificationAsync(string title, string message)
    {
        // Simple balloon-tip via tray icon; falls back to a MessageBox if the
        // shell is not yet initialised.
        try
        {
            // TODO: wire to NativeShell balloon tip when available
            // For now use a simple message box on a background thread
            return Task.Run(() =>
            {
                MessageBox.Show(
                    text:        message,
                    caption:     title,
                    buttons:     MessageBoxButtons.OK,
                    icon:        MessageBoxIcon.Information,
                    defaultButton: MessageBoxDefaultButton.Button1,
                    options:     MessageBoxOptions.DefaultDesktopOnly);
            });
        }
        catch (Exception ex)
        {
            _logger.Error("ShowNotificationAsync failed.", ex);
            return Task.CompletedTask;
        }
    }

    // ── Input dialog ────────────────────────────────────────────────────────

    public Task<string?> ShowInputDialogAsync(string title, string? defaultValue = null)
    {
        return Task.Run(() =>
        {
            try
            {
                // Build a minimal WinForms prompt
                using var form = new Form
                {
                    Text              = title,
                    Width             = 420,
                    Height            = 180,
                    StartPosition     = FormStartPosition.CenterScreen,
                    FormBorderStyle   = FormBorderStyle.FixedDialog,
                    MaximizeBox       = false,
                    MinimizeBox       = false,
                    ShowInTaskbar     = false
                };

                var textBox = new TextBox
                {
                    Left     = 12,
                    Top      = 12,
                    Width    = 380,
                    Text     = defaultValue ?? string.Empty
                };

                var okButton = new Button
                {
                    Text     = "OK",
                    DialogResult = DialogResult.OK,
                    Left     = 220,
                    Top      = 55,
                    Width    = 80
                };

                var cancelButton = new Button
                {
                    Text     = "Cancel",
                    DialogResult = DialogResult.Cancel,
                    Left     = 312,
                    Top      = 55,
                    Width    = 80
                };

                form.Controls.Add(textBox);
                form.Controls.Add(okButton);
                form.Controls.Add(cancelButton);
                form.AcceptButton = okButton;
                form.CancelButton = cancelButton;

                var result = form.ShowDialog();
                return result == DialogResult.OK ? textBox.Text : null;
            }
            catch (Exception ex)
            {
                _logger.Error("ShowInputDialogAsync failed.", ex);
                return null;
            }
        });
    }
}
