using Decklet.Contracts;

namespace Decklet.Plugins.RunCmd;

/// <summary>
/// One panel button per configured command entry. The descriptor stays live against the
/// entry instance, so edits made in the plugin's settings view flow into the panel as
/// soon as the host reloads the plugin (which happens when its settings window closes).
/// </summary>
public sealed class RunCmdProvider : IActionProvider
{
    private readonly CommandEntry _entry;

    public RunCmdProvider(CommandEntry entry) => _entry = entry;

    public ActionDescriptor Descriptor
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(_entry.Name) ? "未命名命令" : _entry.Name;
            var icon = string.IsNullOrWhiteSpace(_entry.Icon) ? "🚀" : _entry.Icon;
            return new ActionDescriptor
            {
                // The entry's GUID keeps the TypeId stable across settings edits and
                // unique across entries, satisfying the host's per-TypeId dedup.
                TypeId = $"decklet.runcmd.{_entry.Id}",
                DisplayName = name,
                Icon = icon,
                Description = string.IsNullOrWhiteSpace(_entry.Directory)
                    ? "未配置目录"
                    : $"在 {_entry.Directory} 中执行：{_entry.Command}",
            };
        }
    }

    public Task<ExecutionResult> ExecuteAsync(ActionContext context)
        => Task.Run(() => RunCmdLauncher.Launch(_entry));
}
