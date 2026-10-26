namespace Decklet.Core.Models;

/// <summary>一次完整加载后的内存配置快照。</summary>
public sealed record AppConfig(
    Settings Settings,
    SceneConfigFile Scenes,
    IReadOnlyDictionary<string, ActionDefinition> Actions);
