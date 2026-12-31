using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Ipc;
using ECommons.DalamudServices;
using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);

namespace AutoTripleTriadGrind.Core.Ipc;

// MappingTheRealm runs one route at a time for every plugin. A route is a Task that ends on arrival, on Stop or on failure,
// and Stop only ends the routes this plugin started.
internal sealed class NavmeshIPC
{
    private const float AboveEveryTerrainY = 1024f;

    private const float BuildIdle = -1f;

    private const string GetMeshStatusFailed = "[TTA] Navmesh GetMeshStatus failed";

    private const string IsMovingFailed = "[TTA] Navmesh IsMoving failed";

    private const string IsPathfindingFailed = "[TTA] Navmesh IsPathfinding failed";

    private const string IsPathingFailed = "[TTA] Navmesh IsPathing failed";

    private const string NearestPointFailed = "[TTA] Navmesh GetNearestPointOnMesh failed";

    private const string PointOnFloorFailed = "[TTA] Navmesh GetFloor failed";

    private const string WalkingPathFailed = "[TTA] Navmesh CalculateWalkingPath failed";

    private const string StopFailed = "[TTA] Navmesh Stop failed";

    private static NavmeshIPC? instance;

    private readonly ICallGateSubscriber<MeshStatus> getMeshStatus;

    private readonly ICallGateSubscriber<bool> isMoving;

    private readonly ICallGateSubscriber<bool> isPathfinding;

    private readonly ICallGateSubscriber<bool> isPathing;

    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> getNearestPointOnMesh;

    private readonly ICallGateSubscriber<Vector3, bool, float, Vector3?> getFloor;

    private readonly ICallGateSubscriber<Vector3, Vector3, float, CancellationToken, Task<Vector3[]>> calculateWalkingPath;

    private readonly ICallGateSubscriber<Vector3, bool, Task> moveTo;

    private readonly ICallGateSubscriber<Vector3[], bool, Task> moveAlongPath;

    private readonly ICallGateSubscriber<object> stop;

    private readonly Func<MeshStatus> meshStatusCall;

    private readonly Func<bool> isMovingCall;

    private readonly Func<bool> isPathfindingCall;

    private readonly Func<bool> isPathingCall;

    private readonly Action stopCall;

    private Task route = Task.CompletedTask;

    private int routeSerial;

    public static NavmeshIPC Instance => instance ?? (instance = new NavmeshIPC());

    private NavmeshIPC()
    {
        var pluginInterface = Svc.PluginInterface;
        getMeshStatus = pluginInterface.GetIpcSubscriber<MeshStatus>("MappingTheRealm.GetMeshStatus");
        isMoving = pluginInterface.GetIpcSubscriber<bool>("MappingTheRealm.IsMoving");
        isPathfinding = pluginInterface.GetIpcSubscriber<bool>("MappingTheRealm.IsPathfinding");
        isPathing = pluginInterface.GetIpcSubscriber<bool>("MappingTheRealm.IsPathing");
        getNearestPointOnMesh = pluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>("MappingTheRealm.GetNearestPointOnMesh");
        getFloor = pluginInterface.GetIpcSubscriber<Vector3, bool, float, Vector3?>("MappingTheRealm.GetFloor");
        calculateWalkingPath = pluginInterface.GetIpcSubscriber<Vector3, Vector3, float, CancellationToken, Task<Vector3[]>>("MappingTheRealm.CalculateWalkingPath");
        moveTo = pluginInterface.GetIpcSubscriber<Vector3, bool, Task>("MappingTheRealm.MoveTo");
        moveAlongPath = pluginInterface.GetIpcSubscriber<Vector3[], bool, Task>("MappingTheRealm.MoveAlongPath");
        stop = pluginInterface.GetIpcSubscriber<object>("MappingTheRealm.Stop");
        meshStatusCall = getMeshStatus.InvokeFunc;
        isMovingCall = isMoving.InvokeFunc;
        isPathfindingCall = isPathfinding.InvokeFunc;
        isPathingCall = isPathing.InvokeFunc;
        stopCall = stop.InvokeAction;
    }

    public bool IsReady()
    {
        if (!getMeshStatus.HasFunction)
        {
            return true;
        }
        return IsReady(Status());
    }

    // The ground mesh can still be building after the zone's flight map is ready; movement already works then.
    public float BuildProgress()
    {
        var status = Status();
        return status.IsBuilding && !IsReady(status) ? Math.Clamp(status.Progress, 0f, 1f) : BuildIdle;
    }

    // True while anything is being walked or flown along a path, whoever started it.
    public bool IsRunning()
    {
        return IpcGate.Invoke(isMoving.HasFunction, isMovingCall, fallback: false, IsMovingFailed);
    }

    public bool IsPathfinding()
    {
        return IpcGate.Invoke(isPathfinding.HasFunction, isPathfindingCall, fallback: false, IsPathfindingFailed);
    }

    // Our route is queued, pathfinding, moving or still winding down after Stop.
    public bool HasRoute => !route.IsCompleted;

    public bool IsBusy()
    {
        return IsRunning() || HasRoute || IsPathfinding();
    }

    public Vector3? NearestPoint(Vector3 position, float halfExtentXZ = 5f, float halfExtentY = 5f)
    {
        return IpcGate.Invoke(getNearestPointOnMesh.HasFunction, () => getNearestPointOnMesh.InvokeFunc(position, halfExtentXZ, halfExtentY), null, NearestPointFailed);
    }

    public Vector3? PointOnFloor(Vector3 point, bool allowUnreachable, float halfExtentXZ)
    {
        return IpcGate.Invoke(getFloor.HasFunction, () => getFloor.InvokeFunc(point, allowUnreachable, halfExtentXZ), null, PointOnFloorFailed);
    }

    public Vector3? HighestFloor(Vector3 point, bool allowUnreachable, float halfExtentXZ)
    {
        return PointOnFloor(point with { Y = AboveEveryTerrainY }, allowUnreachable, halfExtentXZ);
    }

    // A ground path that needs no jumps. Null when the query could not be started.
    public Task<Vector3[]>? WalkingPath(Vector3 from, Vector3 to, CancellationToken cancel)
    {
        var pending = IpcGate.Invoke<Task<Vector3[]>?>(calculateWalkingPath.HasFunction, () => calculateWalkingPath.InvokeFunc(from, to, 0f, cancel), null, WalkingPathFailed);
        pending?.ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return pending;
    }

    public void Stop()
    {
        Interlocked.Increment(ref routeSerial);
        IpcGate.Run(stop.HasAction, stopCall, StopFailed);
    }

    // Pathfinds to the destination and follows the path. False when the route could not be requested.
    public bool MoveTo(Vector3 destination, bool fly)
    {
        return StartRoute(moveTo.HasFunction, () => moveTo.InvokeFunc(destination, fly));
    }

    // Follows the waypoints as given, without pathfinding.
    public bool MoveAlong(Vector3[] waypoints, bool fly)
    {
        return StartRoute(moveAlongPath.HasFunction, () => moveAlongPath.InvokeFunc(waypoints, fly));
    }

    private MeshStatus Status()
    {
        return IpcGate.Invoke(getMeshStatus.HasFunction, meshStatusCall, default, GetMeshStatusFailed);
    }

    private static bool IsReady(MeshStatus status) => status.GroundReady || status.FlightReady;

    private bool StartRoute(bool hasFunction, Func<Task> request)
    {
        if (!hasFunction)
        {
            return false;
        }
        var previous = route;
        var replacing = !previous.IsCompleted;
        // MappingTheRealm refuses a route while another plugin's route or walk is active, and files a failure report for it.
        if (!replacing && (IsRunning() || IpcGate.Invoke(isPathing.HasFunction, isPathingCall, fallback: false, IsPathingFailed)))
        {
            return false;
        }
        var serial = Interlocked.Increment(ref routeSerial);
        if (replacing)
        {
            IpcGate.Run(stop.HasAction, stopCall, StopFailed);
        }
        route = RunRoute(previous, serial, request);
        return true;
    }

    // A stopped route still holds MappingTheRealm's queue until it has wound down, so the next one waits for it.
    private async Task RunRoute(Task previous, int serial, Func<Task> request)
    {
        await previous.ConfigureAwait(false);
        try
        {
            Task? started = null;
            await Svc.Framework.RunOnFrameworkThread(() =>
            {
                if (serial == Volatile.Read(ref routeSerial))
                {
                    started = request();
                }
            }).ConfigureAwait(false);
            if (started != null)
            {
                await started.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            RunLog.Info("MappingTheRealm ended the route early: " + exception.GetBaseException().Message);
        }
    }
}
