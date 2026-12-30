using Microsoft.AspNetCore.SignalR;

namespace Mod03.Orchestrator.Hubs;

/// <summary>
/// Real-time telemetry &amp; operations SignalR Hub (/hubs/digitization-ops) for MOD-08 Dashboard.
/// Broadcasts StageMetricsUpdated (5-10s throttle), JobResultUpdated, and WorkerControlEvent.
/// </summary>
public sealed class DigitizationOpsHub : Hub
{
    public Task JoinOpsGroup() => Groups.AddToGroupAsync(Context.ConnectionId, "ops-dashboard");

    public Task LeaveOpsGroup() => Groups.RemoveFromGroupAsync(Context.ConnectionId, "ops-dashboard");
}

