using Microsoft.AspNetCore.SignalR;

namespace Mod04.IndexingApi.Hubs;

/// <summary>
/// Real-time QC feedback hub (SRS 5.5): broadcasts `QcRejected` (to assigned indexer)
/// and `QcApproved` (to downstream MOD-06 signing queue).
/// </summary>
public sealed class QcEventsHub : Hub
{
    public override Task OnConnectedAsync() => base.OnConnectedAsync();
}

