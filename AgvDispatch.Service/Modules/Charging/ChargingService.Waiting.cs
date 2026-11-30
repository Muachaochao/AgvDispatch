using AgvDispatch.Application.Abstractions;
using AgvDispatch.Domain.Agvs;

namespace AgvDispatch.Service;

public sealed partial class ChargingService
{
    private ChargingSession? BayOwner(ChargingSite site) => sessions.FirstOrDefault(other => other.HasBayReservation && other.Site!.ResourceId.Equals(site.ResourceId,StringComparison.OrdinalIgnoreCase));

    private double? EstimateBayWait(ChargingSession? owner)
    {
        if(owner is null)return 0;
        var gain=options.EstimatedGainPercentPerMinuteByVehicle.GetValueOrDefault(owner.VehicleId,options.EstimatedGainPercentPerMinute);
        if(owner.Phase is not (ChargingPhase.Charging or ChargingPhase.SessionRunning) || owner.StopRequested ||
            owner.RequiredPositiveSeconds is not null || gain<=0 ||
            owner.Battery is not { BatteryPercent: {} percent } battery || !Fresh(battery.ObservedAt))return null;
        var remaining=Math.Max(0,(double)((owner.TargetBatteryPercent??options.TargetBatteryPercent)-percent));
        return remaining*60/gain+options.EstimatedDockExitSeconds;
    }

    private void UpdateWaitingReason(ChargingSession row,string message)
    {
        if(row.Message!=message)Save(row with {Message=message,UpdatedAt=Now});
    }

    private async Task<bool> TrySendWaitingAsync(ChargingSession row,CancellationToken ct,bool evacuatingPickup=false)
    {
        if(await port.PlanWaitingAsync(row,ct) is not {} route)
        {
            var detail=port.LastWaitingPlanFailure(row.VehicleId)??"等待可用等桩位和足够续航。";
            var prefix=evacuatingPickup?"工位清场暂不可行：":"等空桩：保持原位置，";
            UpdateWaitingReason(row,prefix+detail);
            return false;
        }
        row=Move(row with {WaitingRoute=route,CommandId=row.SessionId+"-WAIT",VendorTaskId=null},
            ChargingPhase.SendingToWaitingSite,evacuatingPickup?"工位清场：保存前往缓冲位导航意图并申请停车位和进路。":"等空桩：保存等桩导航意图并申请停车位和进路。");
        if(await port.ValidateWaitingAsync(row,ct) is not null || !await port.ReserveWaitingAsync(row,ct))
        {
            await port.TrimWaitingAsync(row,true,ct);
            Move(row with {WaitingRoute=null,CommandId=null},ChargingPhase.Queued,evacuatingPickup?"工位清场：缓冲位进路或停车资源暂不可用，保持原地等待。":"等空桩：安全等桩位进路或停车资源暂不可用。");
            return false;
        }
        if(port.NewWorkBlockReason is not null || await port.BusyReasonAsync(row.VehicleId,row.SessionId,ct) is not null ||
            await port.ValidateWaitingAsync(row,ct) is {} )
        {
            await port.TrimWaitingAsync(row,true,ct);
            Move(row with {WaitingRoute=null,CommandId=null},ChargingPhase.Queued,"等桩导航发送前复核未通过，已退回队列。");
            return false;
        }
        var vendor=await port.NavigateAsync(row.CommandId!,row.VehicleId,route.Path,ct);
        if(vendor!=row.CommandId)throw new InvalidDataException("等桩导航回执与原命令编号不符。");
        Move(row with {VendorTaskId=vendor},ChargingPhase.GoingToWaitingSite,
            evacuatingPickup?$"工位清场：离开取箱工位前往缓冲位 {route.Path[^1]}。":$"等空桩：前往安全等待位 {route.Path[^1]}。");
        return true;
    }

    private async Task ObserveWaitingAsync(ChargingSession row,CancellationToken ct)
    {
        var route=row.WaitingRoute!;
        var command=row.VendorTaskId??row.CommandId!;
        var status=await port.ObserveNavigationAsync(command,row.VehicleId,route.Path,ct);
        if(status is not null && Fresh(status.UpdatedAt))
        {
            if(status.VendorTaskId!=command || !string.Equals(status.VehicleId,row.VehicleId,StringComparison.OrdinalIgnoreCase) ||
                status.State is AgvTransportTaskState.Cancelled or AgvTransportTaskState.Failed or AgvTransportTaskState.Suspended)
            {Hold(row,"原等桩导航回执异常，保留停车归属与进路。");return;}
            if(status.State==AgvTransportTaskState.Completed && port.IsAt(row.VehicleId,route.Path[^1]))
            {
                await port.TrimWaitingAsync(row,false,ct);
                dispatchWakeup?.Publish();
                Move(row,ChargingPhase.Queued,$"等空桩：已在 {route.Path[^1]} 停稳。");
                return;
            }
        }
        if(TimedOut(row,options.NavigationTimeoutSeconds))Hold(row,"等桩导航超时，保留停车归属与进路。");
    }
}
