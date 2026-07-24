using ModManager.Plugins.Abstractions;

namespace ModManager.Plugin.Nexus;

/// <summary>
/// The plugin entry type the host instantiates and calls <see cref="Register"/> on. It contributes a
/// single <see cref="NexusModSource"/> to the host registry, handing it the whole
/// <see cref="IPluginHostServices"/> reference so it can feature-detect <see cref="IAuthorizedSend"/>
/// and send every request through the host's authorized transport — the plugin never touches a
/// credential itself. (Pre-OAuth hosts that don't implement <see cref="IAuthorizedSend"/> still work:
/// <c>NexusModSource</c> falls back to the legacy per-call <c>host.GetCredential("nexus")</c> lookup.)
///
/// <para>References ONLY <c>ModManager.Plugins.Abstractions</c> + the BCL — never
/// <c>ModManager.Core</c>.</para>
/// </summary>
public sealed class NexusPlugin : IModManagerPlugin
{
    public string Id => "nexus";
    public string DisplayName => "Nexus Mods";

    public void Register(IPluginHostServices host)
        => host.AddModSource(new NexusModSource(host));
}
