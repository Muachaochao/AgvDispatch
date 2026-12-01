using System.Text.Json;
using AgvDispatch.Application.Abstractions;
using AgvDispatch.Domain.Tasks;
using AgvDispatch.Infrastructure.Persistence.Entities;
using AgvDispatch.Infrastructure.Traffic;

namespace AgvDispatch.Infrastructure.Persistence;

public sealed partial class TrafficResourceManager
{
    private static readonly JsonSerializerOptions HolderJson = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<int> TransportStepTypes =
    [
        (int)DispatchTaskStepType.GoToPickup,
        (int)DispatchTaskStepType.DeliverFullBoxToDumper,
        (int)DispatchTaskStepType.EnterDumpingPosition,
        (int)DispatchTaskStepType.ReturnEmptyBox
    ];

    /// <summary>
    /// B07-R8: describes who holds the requested resources and what each holder may still
    /// use on its current transport step: every resource of the sent window and of all later
    /// windows of that step, plus a pending traffic request. Read only; no lease changes.
    /// </summary>
    public async Task<IReadOnlyList<TrafficBlockingHolder>?> GetBlockingHoldersAsync(string requestingTaskId,
        IReadOnlyCollection<string> resourceIds, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestingTaskId);
        if (resourceIds.Count == 0) return [];
        var wanted = resourceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var leases = (await database.Queryable<TrafficResourceLeaseEntity>()
                .Where(lease => lease.TaskId != requestingTaskId)
                .ToListAsync(cancellationToken))
            .Where(lease => wanted.Contains(lease.ResourceId))
            .ToList();
        var holders = new List<TrafficBlockingHolder>();
        foreach (var group in leases.GroupBy(lease => (lease.TaskId, lease.OwnerStepId, lease.VehicleId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blocked = group.Select(lease => lease.ResourceId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            TrafficBlockingHolder Unknown(string reason) =>
                new(group.Key.VehicleId ?? "", group.Key.TaskId, group.Key.OwnerStepId, false, blocked, [], null, reason);
            var step = await database.Queryable<DispatchTaskStepEntity>()
                .Where(item => item.StepId == group.Key.OwnerStepId).FirstAsync(cancellationToken);
            if (step is null || !TransportStepTypes.Contains(step.StepType) ||
                step.Status != (int)DispatchTaskStepStatus.Executing || string.IsNullOrWhiteSpace(step.VendorTaskId))
            {
                if (step is null &&
                    group.Key.TaskId.StartsWith("CHARGE-", StringComparison.Ordinal) &&
                    (group.Key.OwnerStepId.EndsWith("-LOCK", StringComparison.Ordinal) ||
                     group.Key.OwnerStepId.EndsWith("-EXIT", StringComparison.Ordinal) ||
                     group.Key.OwnerStepId.EndsWith("-RETURN", StringComparison.Ordinal) ||
                     group.Key.OwnerStepId.EndsWith("-WAIT", StringComparison.Ordinal) ||
                     group.Key.OwnerStepId.EndsWith("-PARK", StringComparison.Ordinal)))
                {
                    var chargeRequest = await database.Queryable<TrafficRequestEntity>()
                        .Where(item => item.StepId == group.Key.OwnerStepId).FirstAsync(cancellationToken);
                    if (chargeRequest is not null &&
                        !string.IsNullOrWhiteSpace(chargeRequest.Destination) &&
                        !string.IsNullOrWhiteSpace(chargeRequest.ResourceIds))
                    {
                        try
                        {
                            var chargeResources = new HashSet<string>(
                                JsonSerializer.Deserialize<string[]>(chargeRequest.ResourceIds) ?? [],
                                StringComparer.OrdinalIgnoreCase);
                            var sessionLeases = await database.Queryable<TrafficResourceLeaseEntity>()
                                .Where(lease => lease.TaskId == group.Key.TaskId)
                                .ToListAsync(cancellationToken);
                            foreach (var sessionLease in sessionLeases)
                                chargeResources.Add(sessionLease.ResourceId);
                            if (chargeResources.Count > 0)
                            {
                                holders.Add(new(group.Key.VehicleId ?? "", group.Key.TaskId, group.Key.OwnerStepId, true,
                                    blocked, chargeResources.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                                    chargeRequest.Destination,
                                    "占用方处于充电导航，已读取其当前充电路线及目标停靠点。"));
                                continue;
                            }
                        }
                        catch (JsonException) { }
                    }
                }
                if (step is not null && string.Equals(step.TaskId, group.Key.TaskId, StringComparison.Ordinal))
                {
                    var activeStep = await database.Queryable<DispatchTaskStepEntity>()
                        .Where(item => item.TaskId == group.Key.TaskId &&
                            item.Status == (int)DispatchTaskStepStatus.Executing)
                        .FirstAsync(cancellationToken);
                    if (activeStep is not null &&
                        TransportStepTypes.Contains(activeStep.StepType) &&
                        !string.IsNullOrWhiteSpace(activeStep.VendorTaskId))
                    {
                        var activeCommands = await database.Queryable<AgvCommandOutboxEntity>()
                            .Where(item => item.StepId == activeStep.StepId &&
                                item.CommandType == (int)AgvCommandType.Transport &&
                                item.VendorCommandId == activeStep.VendorTaskId)
                            .ToListAsync(cancellationToken);
                        if (activeCommands.Count == 1)
                        {
                            AgvTransportCommandPayload? activePayload;
                            try { activePayload = JsonSerializer.Deserialize<AgvTransportCommandPayload>(activeCommands[0].PayloadJson, HolderJson); }
                            catch (JsonException) { activePayload = null; }
                            if (activePayload is not null && activePayload.Windows.Count > 0 &&
                                activePayload.WindowIndex >= 0 && activePayload.WindowIndex < activePayload.Windows.Count)
                            {
                                var activeRemaining = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var window in activePayload.Windows.Skip(activePayload.WindowIndex))
                                    activeRemaining.UnionWith(window.ResourceIds);
                                var activeRequest = await database.Queryable<TrafficRequestEntity>()
                                    .Where(item => item.StepId == activeStep.StepId).FirstAsync(cancellationToken);
                                var activeRequestOk = true;
                                if (activeRequest is not null && !string.IsNullOrWhiteSpace(activeRequest.ResourceIds))
                                {
                                    try { activeRemaining.UnionWith(JsonSerializer.Deserialize<string[]>(activeRequest.ResourceIds) ?? []); }
                                    catch (JsonException) { activeRequestOk = false; }
                                }
                                if (activeRequestOk)
                                {
                                    var taskLeases = await database.Queryable<TrafficResourceLeaseEntity>()
                                        .Where(lease => lease.TaskId == group.Key.TaskId)
                                        .ToListAsync(cancellationToken);
                                    foreach (var taskLease in taskLeases) activeRemaining.Add(taskLease.ResourceId);
                                    holders.Add(new(group.Key.VehicleId ?? "", group.Key.TaskId, group.Key.OwnerStepId, true,
                                        blocked, activeRemaining.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                                        activePayload.Windows[^1].Destination,
                                        "占用方已切换至后续运输步骤，已读取其当前活动窗口、剩余窗口及活动租约。"));
                                    continue;
                                }
                            }
                        }
                    }
                    else if (activeStep is not null &&
                             activeStep.StepType == (int)DispatchTaskStepType.WaitForDumperReady)
                    {
                        var dumperRequest = await database.Queryable<TrafficRequestEntity>()
                            .Where(item => item.StepId == activeStep.StepId).FirstAsync(cancellationToken);
                        if (dumperRequest is not null && !string.IsNullOrWhiteSpace(dumperRequest.ResourceIds))
                        {
                            try
                            {
                                var waitingRemaining = new HashSet<string>(
                                    JsonSerializer.Deserialize<string[]>(dumperRequest.ResourceIds) ?? [],
                                    StringComparer.OrdinalIgnoreCase);
                                var taskLeases = await database.Queryable<TrafficResourceLeaseEntity>()
                                    .Where(lease => lease.TaskId == group.Key.TaskId)
                                    .ToListAsync(cancellationToken);
                                foreach (var taskLease in taskLeases) waitingRemaining.Add(taskLease.ResourceId);
                                var finalDest = step.StepType == (int)DispatchTaskStepType.DeliverFullBoxToDumper &&
                                                !string.IsNullOrWhiteSpace(step.DestinationSite)
                                    ? step.DestinationSite
                                    : activeStep.DestinationSite;
                                if (waitingRemaining.Count > 0 && !string.IsNullOrWhiteSpace(finalDest))
                                {
                                    holders.Add(new(group.Key.VehicleId ?? "", group.Key.TaskId, group.Key.OwnerStepId, true,
                                        blocked, waitingRemaining.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                                        finalDest,
                                        "占用方正在倒料候车或等待倒料交接，已读取其全部活动租约及进倒料路径。"));
                                    continue;
                                }
                            }
                            catch (JsonException) { }
                        }
                    }
                }
                holders.Add(Unknown("占用方不是执行中的运输步骤（充电、人工、停车或收尾占用）。"));
                continue;
            }
            var commands = await database.Queryable<AgvCommandOutboxEntity>()
                .Where(item => item.StepId == step.StepId && item.CommandType == (int)AgvCommandType.Transport &&
                    item.VendorCommandId == step.VendorTaskId)
                .ToListAsync(cancellationToken);
            if (commands.Count != 1)
            {
                holders.Add(Unknown("占用方当前运输命令缺失或不唯一。"));
                continue;
            }
            AgvTransportCommandPayload? payload;
            try { payload = JsonSerializer.Deserialize<AgvTransportCommandPayload>(commands[0].PayloadJson, HolderJson); }
            catch (JsonException) { payload = null; }
            if (payload is null || payload.Windows.Count == 0 || payload.WindowIndex < 0 ||
                payload.WindowIndex >= payload.Windows.Count)
            {
                holders.Add(Unknown("占用方运输载荷无法确定剩余路线。"));
                continue;
            }
            var remaining = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var window in payload.Windows.Skip(payload.WindowIndex)) remaining.UnionWith(window.ResourceIds);
            var request = await database.Queryable<TrafficRequestEntity>()
                .Where(item => item.StepId == step.StepId).FirstAsync(cancellationToken);
            if (request is not null && !string.IsNullOrWhiteSpace(request.ResourceIds))
            {
                try { remaining.UnionWith(JsonSerializer.Deserialize<string[]>(request.ResourceIds) ?? []); }
                catch (JsonException) { holders.Add(Unknown("占用方路权申请记录无法解析。")); continue; }
            }
            holders.Add(new(group.Key.VehicleId ?? "", group.Key.TaskId, group.Key.OwnerStepId, true, blocked,
                remaining.Order(StringComparer.OrdinalIgnoreCase).ToArray(), payload.Windows[^1].Destination,
                "占用方处于运输步骤，已读取其当前及后续窗口。"));
        }
        return holders;
    }

    public async Task<IReadOnlySet<string>> GetOthersRemainingRouteResourceIdsAsync(string requestingTaskId,
        CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steps = (await database.Queryable<DispatchTaskStepEntity>()
                .Where(item => item.Status == (int)DispatchTaskStepStatus.Executing && item.TaskId != requestingTaskId)
                .ToListAsync(cancellationToken))
            .Where(item => TransportStepTypes.Contains(item.StepType) && !string.IsNullOrWhiteSpace(item.VendorTaskId));
        foreach (var step in steps)
        {
            var command = (await database.Queryable<AgvCommandOutboxEntity>()
                .Where(item => item.StepId == step.StepId && item.CommandType == (int)AgvCommandType.Transport &&
                    item.VendorCommandId == step.VendorTaskId).ToListAsync(cancellationToken)).FirstOrDefault();
            if (command is null) continue;
            try
            {
                var payload = JsonSerializer.Deserialize<AgvTransportCommandPayload>(command.PayloadJson, HolderJson);
                if (payload is not null && payload.WindowIndex >= 0)
                    foreach (var window in payload.Windows.Skip(payload.WindowIndex)) result.UnionWith(window.ResourceIds);
            }
            catch (JsonException) { }
        }
        // Unissued requests, including reference paths, are handled by the
        // traffic queue. Only a persisted executing route can rule out a bay here.
        return result;
    }

    public async Task<IReadOnlySet<string>> GetOthersNearRouteResourceIdsAsync(string requestingTaskId,
        CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steps = (await database.Queryable<DispatchTaskStepEntity>()
                .Where(item => item.Status == (int)DispatchTaskStepStatus.Executing && item.TaskId != requestingTaskId)
                .ToListAsync(cancellationToken))
            .Where(item => TransportStepTypes.Contains(item.StepType) && !string.IsNullOrWhiteSpace(item.VendorTaskId));
        foreach (var step in steps)
        {
            var command = (await database.Queryable<AgvCommandOutboxEntity>()
                .Where(item => item.StepId == step.StepId && item.CommandType == (int)AgvCommandType.Transport &&
                    item.VendorCommandId == step.VendorTaskId).ToListAsync(cancellationToken)).FirstOrDefault();
            if (command is null) continue;
            try
            {
                var payload = JsonSerializer.Deserialize<AgvTransportCommandPayload>(command.PayloadJson, HolderJson);
                if (payload is not null && payload.WindowIndex >= 0)
                    foreach (var window in payload.Windows.Skip(payload.WindowIndex).Take(2))
                        result.UnionWith(window.ResourceIds);
            }
            catch (JsonException) { }
        }
        var waitingRequests = await database.Queryable<TrafficRequestEntity>()
            .Where(item => item.State == "Waiting" && item.TaskId != requestingTaskId)
            .ToListAsync(cancellationToken);
        foreach (var request in waitingRequests)
        {
            if (string.Equals(request.WaitingCategory, "ReferenceRoute", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(request.ResourceIds))
                continue;
            try
            {
                foreach (var resourceId in JsonSerializer.Deserialize<string[]>(request.ResourceIds) ?? [])
                    result.Add(resourceId);
            }
            catch (JsonException) { }
        }
        return result;
    }
}
