using System.Collections.Generic;
using GlassWidgets.Features.Upkeep;

namespace GlassWidgets.Windows.Features.Upkeep;

/// <summary>Starting, answering and tidying up after agents.</summary>
internal sealed class UpkeepGroup : IFeatureGroup
{
    // Tests and drawings keep the one that does nothing, so they never see or touch what's really running.
    public UpkeepGroup() { if (!AppPaths.IsTemporary) Pc.Now = new WindowsPc(); }

    public IEnumerable<Feature> Features { get; } =
    [
        Feature.Of("approvalInbox", s => new ApprovalInboxStore(s), s => new ApprovalInboxView(s), ApprovalInboxOptions.Build),
        Feature.Of("quickLaunch", s => new QuickLaunchStore(s), s => new QuickLaunchView(s), QuickLaunchView.Options),
        Feature.Of("promptQueue", s => new PromptQueueStore(s), s => new PromptQueueView(s), PromptQueueView.Options),
        Feature.Of("promptShelf", s => new PromptShelfStore(s), s => new PromptShelfView(s), PromptShelfOptions.Build),
        Feature.Of("sessionFinder", s => new SessionFinderStore(s), s => new SessionFinderView(s)),
        Feature.Of("agentKeepAwake", s => new KeepAwakeStore(s), s => new KeepAwakeView(s), KeepAwakeView.Options),
        Feature.Of("mcpHealth", s => new McpHealthStore(s), s => new McpHealthView(s), McpHealthView.Options),
        Feature.Of("agentJanitor", s => new JanitorStore(s), s => new JanitorView(s), JanitorView.Options),
        Feature.Of("processKiller", s => new ProcessKillerStore(s), s => new ProcessKillerView(s), ProcessKillerView.Options),
    ];
}
