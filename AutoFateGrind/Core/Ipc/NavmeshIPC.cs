using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Ipc;
using ECommons.DalamudServices;
using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);

namespace AutoFateGrind.Core.Ipc;

// MappingTheRealm runs one route at a time for every plugin. A route is a Task that ends on arrival, on Stop or on failure,
// and Stop only ends the routes this plugin started.
internal sealed class NavmeshIPC
{
    private static NavmeshIPC? instance;

    private const float BuildIdle = -1f;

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
    public bool IsRunning() => IpcGate.Invoke(isMoving.HasFunction, isMovingCall, fallback: false, "IsMoving failed");

    // Our route is queued, pathfinding, moving or still winding down after Stop.
    public bool HasRoute => !route.IsCompleted;

    public bool IsPathfinding() => IpcGate.Invoke(isPathfinding.HasFunction, isPathfindingCall, fallback: false, "IsPathfinding failed");

    public bool IsBusy() => IsRunning() || HasRoute || IsPathfinding();

    // Pathfinds to the destination and follows the path. False when the route could not be requested.
    public bool MoveTo(Vector3 destination, bool fly) => StartRoute(moveTo.HasFunction, () => moveTo.InvokeFunc(destination, fly));

    // Follows the waypoints as given, without pathfinding.
    public bool MoveAlong(Vector3[] waypoints, bool fly) => StartRoute(moveAlongPath.HasFunction, () => moveAlongPath.InvokeFunc(waypoints, fly));

    // A ground path that needs no jumps. Null when the query could not be started.
    public Task<Vector3[]>? WalkingPath(Vector3 from, Vector3 to, CancellationToken cancel)
    {
        var pending = IpcGate.Invoke<Task<Vector3[]>?>(calculateWalkingPath.HasFunction, () => calculateWalkingPath.InvokeFunc(from, to, 0f, cancel), null, "CalculateWalkingPath failed");
        pending?.ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return pending;
    }

    public Vector3? NearestPoint(Vector3 position, float halfExtentXZ = 5f, float halfExtentY = 5f)
    {
        return IpcGate.Invoke(getNearestPointOnMesh.HasFunction, () => getNearestPointOnMesh.InvokeFunc(position, halfExtentXZ, halfExtentY), null, "GetNearestPointOnMesh failed");
    }

    public Vector3? PointOnFloor(Vector3 position, bool allowUnreachable, float halfExtentXZ) => IpcGate.Invoke(getFloor.HasFunction, () => getFloor.InvokeFunc(position, allowUnreachable, halfExtentXZ), null, "GetFloor failed");

    public void Stop()
    {
        Interlocked.Increment(ref routeSerial);
        IpcGate.Run(stop.HasAction, stopCall, "Stop failed");
    }

    private MeshStatus Status() => IpcGate.Invoke(getMeshStatus.HasFunction, meshStatusCall, default, "GetMeshStatus failed");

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
        if (!replacing && (IsRunning() || IpcGate.Invoke(isPathing.HasFunction, isPathingCall, fallback: false, "IsPathing failed")))
        {
            return false;
        }
        var serial = Interlocked.Increment(ref routeSerial);
        if (replacing)
        {
            IpcGate.Run(stop.HasAction, stopCall, "Stop failed");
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
