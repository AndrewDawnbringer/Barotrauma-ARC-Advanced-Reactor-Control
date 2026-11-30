using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace ARC;

// Official plugin entry point (BaseBaroPlugin). The game interface is
// IBarotraumaPlugin, not IAssemblyPlugin.
public sealed class Plugin : IBarotraumaPlugin
{
    public void Init()
    {
        PluginServiceProvider.GetService<IItemComponentRegistrar>()
            .RegisterItemComponent<ArcTerminal>();

        PluginServiceProvider.GetService<IDebugConsole>()
            .NewMessage("ARC plugin loaded.", Color.Lime);
    }

    public void OnContentLoaded()
    {
    }

    public void Dispose()
    {
    }
}
