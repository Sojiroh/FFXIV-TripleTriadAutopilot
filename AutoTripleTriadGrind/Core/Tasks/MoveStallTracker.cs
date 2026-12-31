using System;
using System.Numerics;
using AutoTripleTriadGrind.Core.Ipc;
using ECommons.DalamudServices;

namespace AutoTripleTriadGrind.Core.Tasks;

internal sealed class MoveStallTracker
{
    private Vector3? anchor;

    private bool followedOnce;

    private long navWedgeSinceMs = Environment.TickCount64;

    private long idleSinceMs = Environment.TickCount64;

    public StallKind Check()
    {
        var localPlayer = Svc.Objects.LocalPlayer;
        if (localPlayer == null)
        {
            return StallKind.None;
        }
        var tickCount = Environment.TickCount64;
        var position = localPlayer.Position;
        var navmesh = NavmeshIPC.Instance;
        var following = navmesh.IsRunning();
        var navBusy = following || navmesh.IsPathfinding();
        var frozenLegit = StuckDetector.IsPositionFrozenLegit();
        if (frozenLegit | navBusy)
        {
            idleSinceMs = tickCount;
        }
        else if (tickCount - idleSinceMs >= StuckDetector.IdleStallTimeoutMs)
        {
            return StallKind.Idle;
        }
        if (frozenLegit)
        {
            navWedgeSinceMs = tickCount;
            anchor = position;
            return StallKind.None;
        }
        if (!following)
        {
            if (!followedOnce || !navBusy)
            {
                navWedgeSinceMs = tickCount;
            }
            return StallKind.None;
        }
        followedOnce = true;
        if (DisplacedFromAnchor(position))
        {
            navWedgeSinceMs = tickCount;
            return StallKind.None;
        }
        if (tickCount - navWedgeSinceMs < StuckDetector.NavWedgeTimeoutMs)
        {
            return StallKind.None;
        }
        return StallKind.NavWedge;
    }

    private bool DisplacedFromAnchor(Vector3 position)
    {
        var lastAnchor = anchor;
        if (lastAnchor.HasValue && Vector3.Distance(anchor!.Value, position) <= StuckDetector.StuckMoveThresholdMeters)
        {
            return false;
        }
        anchor = position;
        return true;
    }
}
