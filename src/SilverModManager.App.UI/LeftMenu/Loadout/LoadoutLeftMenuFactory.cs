using SilverModManager.App.UI.WorkspaceSystem;
using SilverModManager.UI.Sdk;

namespace SilverModManager.App.UI.LeftMenu.Loadout;

public class LoadoutLeftMenuFactory(IServiceProvider serviceProvider) : ILeftMenuFactory<LoadoutContext>
{
    public ILeftMenuViewModel CreateLeftMenuViewModel(LoadoutContext context, WorkspaceId workspaceId,
        IWorkspaceController workspaceController)
    {
        using var timing = UiTiming.Measure("construct", typeof(LoadoutLeftMenuViewModel));
        return new LoadoutLeftMenuViewModel(context, workspaceId, workspaceController, serviceProvider);
    }
}
