using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.ToolWindows;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;

namespace CmakeLibManager.VS;

[VisualStudioContribution]
internal sealed class ExtensionEntrypoint : Extension
{
    public override ExtensionConfiguration ExtensionConfiguration => new()
    {
        Metadata = new(
            // The id from before the rename to CmakeLibManager: kept, so a new version replaces the installed extension.
            id: "TemplateDeps.VS.7f3c2a91",
            version: ExtensionAssemblyVersion,
            publisherName: "CmakeLibManager",
            displayName: "CmakeLibManager",
            description: "Dependencies, releases, builds and GitHub issues of QT_cmake_library_template projects, for you and Claude Code."),
    };

    protected override void InitializeServices(IServiceCollection serviceCollection) => base.InitializeServices(serviceCollection);
}

/// <summary>View > Other Windows > CmakeLibManager.</summary>
[VisualStudioContribution]
internal sealed class ShowDependenciesCommand : Command
{
    public override CommandConfiguration CommandConfiguration => new("CmakeLibManager")
    {
        Placements = [CommandPlacement.KnownPlacements.ViewOtherWindowsMenu],
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken ct)
    {
        DependencyTreeWindow.OpenedByUser = true;   // keep it open even when no template project is found: it shows why
        await Extensibility.Shell().ShowToolWindowAsync<DependencyTreeWindow>(activate: true, ct);
    }
}

[VisualStudioContribution]
internal sealed class DependencyTreeWindow : ToolWindow
{
    // VS UI contexts: a folder is open (CMake projects are opened as folders).
    static readonly Guid FolderOpened = new("4646B819-1AE0-4E79-97F4-8A8176FDD664");
    static readonly Guid SolutionExplorer = new("3AE79031-E1BC-11D0-8F78-00A0C9110057");

    internal static bool OpenedByUser;
    readonly DependenciesViewModel viewModel;
    string? broughtToFront;

    public DependencyTreeWindow(VisualStudioExtensibility extensibility) : base(extensibility)
    {
        Title = "CmakeLibManager";
        viewModel = new DependenciesViewModel(extensibility);
    }

    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        // A new class name (was DependenciesToolWindow) so VS applies this placement instead of the remembered bottom one.
        Placement = ToolWindowPlacement.DockedTo(SolutionExplorer),   // a tab next to Solution Explorer
        VisibleWhen = ActivationConstraint.UIContext(FolderOpened),
    };

    public override Task<IRemoteUserControl> GetContentAsync(CancellationToken ct) =>
        Task.FromResult<IRemoteUserControl>(new DependenciesControl(viewModel));

    /// <summary>Shown automatically for every opened folder; closes itself again unless it is a template project.</summary>
    public override async Task OnShowAsync(CancellationToken ct)
    {
        var found = await viewModel.LoadAsync(fetch: false, ct);
        var openedByUser = OpenedByUser;
        OpenedByUser = false;
        if (!found && !openedByUser)
        {
            await HideAsync(ct);
            return;
        }
        // VisibleWhen opens the window as a background tab: bring it to the front once per opened project.
        if (found && viewModel.ProjectRoot != broughtToFront)
        {
            broughtToFront = viewModel.ProjectRoot;
            await ShowAsync(activate: true, ct);
        }
        // The network part, after the table is already visible. OnShow also runs on tab switches, hence FetchDue.
        if (found && viewModel.FetchDue) await viewModel.LoadAsync(fetch: true, ct);
    }
}
