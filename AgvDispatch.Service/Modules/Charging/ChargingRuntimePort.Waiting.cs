using AgvDispatch.Application.Abstractions;
using AgvDispatch.Domain.Maps;

namespace AgvDispatch.Service;

public sealed partial class ChargingRuntimePort
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,string> waitingPlanFailures=new(StringComparer.OrdinalIgnoreCase);
    public string? LastWaitingPlanFailure(string vehicleId)=>waitingPlanFailures.TryGetValue(vehicleId,out var reason)?reason:null;

    public bool IsBlockingPickupStation(string vehicleId)
    {
        if(dispatch is null || map.Current?.Definition is not {} definition ||
            !vehicles.TryGet(vehicleId,out var vehicle) || string.IsNullOrWhiteSpace(vehicle.CurrentStation))
            return false;
        return dispatch.StationPickupSites.Values.Any(site=>
            !string.IsNullOrWhiteSpace(site) &&
            MapRouteSiteMapper.IsSameNode(definition,site,vehicle.CurrentStation));
    }

    private bool IsPickupStationNode(MapDefinition definition,string siteId)=>
        dispatch is not null && dispatch.StationPickupSites.Values.Any(site=>
            !string.IsNullOrWhiteSpace(site) && MapRouteSiteMapper.IsSameNode(definition,site,siteId));

    private async Task<(MapNode Node, string ResourceId)?> WaitingPoint(string id,string vehicleId,CancellationToken ct,bool allowSharedBufferFallback=false)
    {
        if(map.Current is not {} current || Node(id) is not {} node || dispatch is null)return null;
        var dumperWaitingIds=dispatch.GetDumperWaitingSites()
            .Select(site=>Node(site)?.Id).Where(id=>id is not null).Select(id=>id!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chargerExitIds=options.Sites.Select(site=>Node(site.ExitSiteId)?.Id)
            .Where(id=>id is not null).Select(id=>id!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sharedRoleIds=dumperWaitingIds.Concat(chargerExitIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excludedIds=options.Sites.Select(site=>Node(site.ChargingSiteId)?.Id)
            .Concat(dispatch.StationPickupSites.Values.Select(site=>Node(site)?.Id))
            .Append(Node(dispatch.DumperDumpingSite??"")?.Id)
            .Append(options.ReturnToStandbyAfterCharging?Node(options.DefaultStandbySiteId)?.Id:null)
            .Where(id=>id is not null).Select(id=>id!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allowed=ChargingWaitingSitePolicy.Allows(node,sharedRoleIds,excludedIds) ||
            allowSharedBufferFallback && !excludedIds.Contains(node.Id) &&
            node is { Enabled:true, Type:MapNodeType.WaitingPoint, AllowTrafficStop:true, AllowTransitThrough:false } &&
            node.AllowChargingWaiting is not false;
        if(!allowed || node.ResourceIds.Count!=1)return null;
        var resource=current.Definition.Resources.SingleOrDefault(item=>item.Id==node.ResourceIds[0]);
        if(resource is not { Type:TrafficResourceType.Station, Capacity:1, Boundary.Count:>=3 } ||
            current.Definition.Nodes.Any(other=>other.Enabled && other.Id!=node.Id && other.ResourceIds.Contains(resource.Id)))return null;
        // The waiting bay must be large enough for the commissioned maximum-load body plus the
        // same release margin used by normal finished-route closure. An unregistered envelope
        // is not sufficient evidence to send a loaded vehicle to that bay.
        var body=envelopes is null?null:await envelopes.ReadAsync(vehicleId,ct);
        if(body is not { CalibrationVerified:true, IncludesMaximumPermittedLoad:true } ||
            !double.IsFinite(body.RadiusFromReportedReferenceMeters) || body.RadiusFromReportedReferenceMeters<=0)return null;
        var center=new MapPoint2D(node.X,node.Y);
        var fits=body is { LengthMeters:>0, WidthMeters:>0 } && double.IsFinite(body.LengthMeters.Value) &&
            double.IsFinite(body.WidthMeters.Value)
            ? ChargingWaitingGeometry.ContainsVehicle(center,body.LengthMeters.Value,body.WidthMeters.Value,.15,resource.Boundary)
            : ChargingWaitingGeometry.ContainsBody(center,body.RadiusFromReportedReferenceMeters+.15,resource.Boundary);
        if(!fits)return null;
        return (node,resource.Id);
    }

    private async Task<HashSet<string>?> SharedWaitingChoices(ChargingSession session,IReadOnlySet<string> unavailable,CancellationToken ct)
    {
        var chargers=options.Sites.Where(UsesSharedExit).ToArray();
        if(chargers.Length==0)return null;
        var shared=dispatch!.GetDumperWaitingSites().Select(id=>Node(id)?.Id).ToHashSet();
        var pending=await resources.GetOthersNearRouteResourceIdsAsync(session.SessionId,ct);
        var free=new Dictionary<string,MapNode>(StringComparer.OrdinalIgnoreCase);
        foreach(var id in options.WaitingSiteIds)
            if(await WaitingPoint(id,session.VehicleId,ct) is {} point && shared.Contains(point.Node.Id) &&
               point.Node.AllowChargingWaiting==true && !unavailable.Contains(point.ResourceId) &&
               !pending.Contains(point.ResourceId) && !OccupiedByOther(session.VehicleId,point.Node))
                free[point.ResourceId]=point.Node;
        var active=chargers.Where(site=>unavailable.Contains(site.ResourceId)).ToArray();
        bool CanDepart(string parking,string remaining)
        {
            if(active.Length==0)return true;
            foreach(var site in active)
            {
                var vehicle=vehicles.GetAll().FirstOrDefault(snapshot=>Node(snapshot.CurrentStation??"")?.Id==Node(site.ChargingSiteId)?.Id);
                if(vehicle is null)continue;
                var projected=unavailable.ToHashSet(StringComparer.OrdinalIgnoreCase);
                projected.Remove(site.ResourceId);
                projected.Add(parking);
                if(planner.PlanForVehicle(site.ChargingSiteId,free[remaining].AgvSiteId!,projected,vehicle.VehicleId)
                    is {Nodes.Count:>=2})return true;
            }
            return false;
        }
        return ChargingWaitingSitePolicy.RotatingChoices(free.Keys,CanDepart);
    }

    public async Task<ChargingWaitingRoute?> PlanWaitingAsync(ChargingSession session,CancellationToken ct)
    {
        ChargingWaitingRoute? Fail(string reason){waitingPlanFailures[session.VehicleId]=reason;return null;}
        if(map.Current is not {} current)return Fail("没有运行地图。");
        if(Health(session.VehicleId,true) is {} health)return Fail(health);
        if(!vehicles.TryGet(session.VehicleId,out var vehicle) || vehicle.BatteryPercent is not (>=0 and <=100))
            return Fail("车辆实时电量无效，无法评估清场或等桩续航。");
        if(Node(vehicle.CurrentStation??"") is not {} source)return Fail("车辆当前不在地图命名站点上。");
        if(energy is not {Valid:true} || !energy.Vehicles.TryGetValue(session.VehicleId,out var profile))
            return Fail("缺少已核定的车辆能耗参数，无法核验安全等桩续航。");
        var evacuatingPickup=IsBlockingPickupStation(session.VehicleId);
        var sites=new List<(MapNode Node,string ResourceId)>();
        foreach(var id in options.WaitingSiteIds)
            if(await WaitingPoint(id,session.VehicleId,ct) is {} point)sites.Add(point);
        var unavailable=await resources.GetUnavailableResourceIdsAsync(session.SessionId,ct);
        if(evacuatingPickup && sites.Count==0)
        {
            var dumperWaitingIds=dispatch?.GetDumperWaitingSites()
                .Select(site=>Node(site)?.Id).Where(id=>id is not null).Select(id=>id!).ToHashSet(StringComparer.OrdinalIgnoreCase)
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var chargerExitIds=options.Sites.Select(site=>Node(site.ExitSiteId)?.Id)
                .Where(id=>id is not null).Select(id=>id!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var freeDumperBays=dumperWaitingIds.Count(id=>Node(id) is {} n &&
                n.ResourceIds.All(res=>!unavailable.Contains(res)) && !OccupiedByOther(session.VehicleId,n));
            var fallbackNodes=current.Definition.Nodes
                .Where(n=>n is { Enabled:true, Type:MapNodeType.WaitingPoint, AllowTrafficStop:true, AllowTransitThrough:false } &&
                    n.AllowChargingWaiting is not false && !string.IsNullOrWhiteSpace(n.AgvSiteId))
                .OrderBy(n=>dumperWaitingIds.Contains(n.Id)?1:0)
                .ThenBy(n=>chargerExitIds.Contains(n.Id)?1:0)
                .ThenBy(n=>n.Id,StringComparer.OrdinalIgnoreCase);
            foreach(var candidate in fallbackNodes)
            {
                if(dumperWaitingIds.Contains(candidate.Id) && freeDumperBays<=2)continue;
                if(await WaitingPoint(candidate.Id,session.VehicleId,ct,allowSharedBufferFallback:true) is {} point)
                    sites.Add(point);
            }
        }
        if(sites.Count==0)return Fail("暂无已核定且满足净空要求的可用缓冲等待位。");
        if(sites.Any(site=>IsAt(session.VehicleId,site.Node.AgvSiteId!)))
        {
            waitingPlanFailures.TryRemove(session.VehicleId,out _);
            return null;
        }
        var permitted=await SharedWaitingChoices(session,unavailable,ct);
        if(permitted is not null)
        {
            sites.RemoveAll(site=>!permitted.Contains(site.ResourceId));
            if(sites.Count==0)return Fail("保留满箱候车和离桩通道，当前没有可证明能继续周转的空闲等桩位。");
        }
        var predictedWait=session.SiteEstimates.Where(site=>site.StartInSeconds.HasValue)
            .Select(site=>site.StartInSeconds!.Value).DefaultIfEmpty(0).Min();
        if(!evacuatingPickup && predictedWait==0 && vehicle.BatteryPercent<=options.CriticalBatteryPercent)
            return Fail("车辆处于严重低电量且未确认空桩等待时长，保持原地优先直赴充电位。");
        var candidates=new List<ChargingWaitingRoute>();
        var occupiedCount=0;
        var noRouteCount=0;
        var lowBatteryCount=0;
        foreach(var (target,parking) in sites)
        {
            if(unavailable.Contains(parking) || OccupiedByOther(session.VehicleId,target)){occupiedCount++;continue;}
            var route=planner.PlanForVehicle(source.AgvSiteId!,target.AgvSiteId!,unavailable,session.VehicleId);
            if(route is not {Nodes.Count:>=2} || route.Nodes.Any(id=>Node(id) is null)){noRouteCount++;continue;}
            var waitingLeg=Measure(current.Definition,route);
            if(waitingLeg is null){noRouteCount++;continue;}
            var safeCharger=options.Sites.Where(site=>SiteError(site) is null &&
                site.AllowedVehicleIds.Contains(session.VehicleId,StringComparer.OrdinalIgnoreCase)).Any(site=>
                planner.PlanChargingApproachForComparison(target.AgvSiteId!,site.ChargingSiteId) is {} onward &&
                Measure(current.Definition,onward) is {} next && DispatchEnergyForecast.Calculate(vehicle.BatteryPercent!.Value,
                    waitingLeg.Value.Meters,waitingLeg.Value.Seconds+predictedWait,next.Meters,next.Seconds,site.Id,profile,energy).Safe);
            if(!safeCharger){lowBatteryCount++;continue;}
            candidates.Add(new(current.MapId,current.VersionId,route.Nodes.Select(id=>Node(id)!.AgvSiteId!).ToArray(),parking,
                route.ResourceIds.Append(parking).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),route.Cost));
        }
        var best=candidates.OrderBy(route=>permitted is not null && options.Sites.Any(site=>
                Node(site.ExitSiteId)?.Id==Node(route.Path[^1])?.Id && unavailable.Contains(site.ResourceId)))
            .ThenBy(route=>permitted is not null && options.Sites.Any(site=>Node(site.ExitSiteId)?.Id==Node(route.Path[^1])?.Id))
            .ThenBy(route=>route.Cost).ThenBy(route=>route.Path[^1],StringComparer.Ordinal).FirstOrDefault();
        if(best is not null){waitingPlanFailures.TryRemove(session.VehicleId,out _);return best;}
        var parts=new List<string>();
        if(occupiedCount>0)parts.Add($"{occupiedCount}个等待位被占用");
        if(noRouteCount>0)parts.Add($"{noRouteCount}个等待位当前无可用路线");
        if(lowBatteryCount>0)parts.Add($"{lowBatteryCount}个等待位续航余量不足");
        return Fail("缓冲等待位暂不可用（"+(parts.Count>0?string.Join("，",parts):"无可达安全等待位")+"）。");
    }

    public async Task<string?> ValidateWaitingAsync(ChargingSession session,CancellationToken ct)
    {
        if(session.WaitingRoute is not {} route || map.Current is not {} current || current.MapId!=route.MapId ||
            current.VersionId!=route.MapVersionId ||
            await WaitingPoint(route.Path[^1],session.VehicleId,ct,
                allowSharedBufferFallback:route.Path.Length>=2 && IsPickupStationNode(current.Definition,route.Path[0])) is not {} target ||
            target.ResourceId!=route.ParkingResourceId || !IsAt(session.VehicleId,route.Path[0]) || OccupiedByOther(session.VehicleId,target.Node))
            return "等桩导航的地图、停稳起点或独占停车位核验未通过。";
        var unavailable=await resources.GetUnavailableResourceIdsAsync(session.SessionId,ct);
        if(await SharedWaitingChoices(session,unavailable,ct) is {} permitted && !permitted.Contains(route.ParkingResourceId))
            return "等桩位置已影响满箱候车或离桩周转，重新排队。";
        var live=planner.PlanForVehicle(route.Path[0],route.Path[^1],unavailable,session.VehicleId);
        if(live is null || !live.Nodes.Select(id=>Node(id)?.AgvSiteId).SequenceEqual(route.Path,StringComparer.OrdinalIgnoreCase) ||
            live.ResourceIds.Any(id=>!route.ResourceIds.Contains(id,StringComparer.OrdinalIgnoreCase)))
            return "等桩进路已变化，请以实时路权重新规划。";
        var check=await preflight.CheckCurrentMapAsync(session.VehicleId,route.MapId,route.MapVersionId,ct);
        if(!check.Accepted)return check.Message;
        check=await preflight.CheckRouteAsync(session.VehicleId,route.Path,ct);
        if(!check.Accepted)return check.Message;
        return ReferenceEquals(current,map.Current)?null:"等桩核验期间运行地图已变化。";
    }

    public async Task<bool> ReserveWaitingAsync(ChargingSession session,CancellationToken ct)
    {
        var route=session.WaitingRoute!;
        var step=session.SessionId+"-PARK";
        await resources.RecordRouteAsync(new(step,session.SessionId,session.VehicleId,route.Path[0],route.Path[^1],[],route.ResourceIds,false,
            "申请等桩进路及独占停车位。") {MapId=route.MapId,MapVersionId=route.MapVersionId},ct);
        return (await resources.TryAcquireAsync(step,session.SessionId,session.VehicleId,route.ResourceIds,ct)).Acquired;
    }

    public async Task<string?> ValidateWaitingRecoveryCloseAsync(ChargingSession session,CancellationToken ct)
    {
        if(session.WaitingRoute is not {} route || map.Current is not {} current || current.MapId!=route.MapId ||
            current.VersionId!=route.MapVersionId || !vehicles.TryGet(session.VehicleId,out var vehicle) ||
            Node(vehicle.CurrentStation??"") is not { AllowTrafficStop:true } actual || !IsAt(session.VehicleId,actual.Id) ||
            route.Path.Any(id=>Node(id)?.Id==actual.Id) || actual.ResourceIds.Any(id=>route.ResourceIds.Contains(id,StringComparer.OrdinalIgnoreCase)))
            return "须确认车辆在原等桩路线之外的可停站点停稳，才能释放等桩资源。";
        if(await BusyReasonAsync(session.VehicleId,session.SessionId,ct) is {} busy)return busy;
        var check=await preflight.CheckCurrentMapAsync(session.VehicleId,route.MapId,route.MapVersionId,ct);
        return check.Accepted && ReferenceEquals(current,map.Current)?null:"原等桩地图核验未通过。";
    }

    public Task TrimWaitingAsync(ChargingSession session,bool departed,CancellationToken ct) =>
        departed?resources.ReleaseStepAsync(session.SessionId+"-PARK",ct):
        resources.ReleaseStepExceptResourcesAsync(session.SessionId+"-PARK",[session.WaitingRoute!.ParkingResourceId],
            "已在经核定的等桩位停稳，保留独占停车资源。",ct);

    public Task ReleaseInboundAsync(ChargingSession session,CancellationToken ct) =>
        resources.ReleaseStepAsync(session.SessionId+"-LOCK",ct);

    public async Task<ChargingApproachEstimate?> EstimateApproachAsync(string vehicleId,ChargingSite site,string sessionId,CancellationToken ct)
    {
        if(map.Current is not {} current || SiteError(site) is not null || !vehicles.TryGet(vehicleId,out var vehicle) ||
            Node(vehicle.CurrentStation??"") is not {} source)return null;
        var unavailable=await resources.GetUnavailableResourceIdsAsync(sessionId,ct);
        var live=planner.PlanChargingApproach(source.AgvSiteId!,site.ChargingSiteId,unavailable,vehicleId);
        if(live is not null && Measure(current.Definition,live) is {} ready)return new(ready.Seconds,0);
        var comparison=planner.PlanChargingApproachForComparison(source.AgvSiteId!,site.ChargingSiteId);
        if(comparison is null || Measure(current.Definition,comparison) is not {} proposed)return null;
        var blocked=comparison.ResourceIds.Any(id=>!id.Equals(site.ResourceId,StringComparison.OrdinalIgnoreCase) && unavailable.Contains(id));
        // A lease expiration is a heartbeat, never evidence of a scheduled release.
        return new(proposed.Seconds,blocked && options.EstimatedApproachWaitSeconds>0?options.EstimatedApproachWaitSeconds:
            !blocked && unavailable.Contains(site.ResourceId)?0:null);
    }

    private static (double Meters,double Seconds)? Measure(MapDefinition map,RoutePlan route)
    {
        var ids=route.EdgeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var edges=map.Edges.Where(edge=>ids.Contains(edge.Id)).ToDictionary(edge=>edge.Id,StringComparer.OrdinalIgnoreCase);
        if(route.EdgeIds.Count==0 || edges.Count!=ids.Count || edges.Values.Any(edge=>edge.SpeedLimit<=0))return null;
        return (route.EdgeIds.Sum(id=>edges[id].Distance),route.EdgeIds.Sum(id=>edges[id].Distance/edges[id].SpeedLimit));
    }
}

public static class ChargingWaitingSitePolicy
{
    public static HashSet<string> RotatingChoices(IEnumerable<string> free,Func<string,string,bool> canDepart)
    {
        var slots=free.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return slots.Where(candidate=>slots.Any(other=>candidate!=other && canDepart(candidate,other)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static bool Allows(MapNode node,IEnumerable<string> sharedRoleSiteIds,IEnumerable<string> excludedSiteIds)
    {
        var excluded=excludedSiteIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(excluded.Contains(node.Id) || node is not
            { Enabled:true, Type:MapNodeType.WaitingPoint, AllowTrafficStop:true, AllowTransitThrough:false } ||
            node.AllowChargingWaiting is false)return false;
        return node.AllowChargingWaiting is true ||
            !sharedRoleSiteIds.Contains(node.Id,StringComparer.OrdinalIgnoreCase);
    }

    public static string[] ExitParkingResourceIds(MapNode? exit, string chargingResourceId, bool deferSharedBusinessExit = false) =>
        deferSharedBusinessExit && exit is { AllowChargingWaiting: true, AllowTransitThrough: false }
            ? []
            : exit?.ResourceIds.Where(id => !id.Equals(chargingResourceId, StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
}

public static class ChargingWaitingGeometry
{
    public static bool ContainsVehicle(MapPoint2D point,double length,double width,double margin,IReadOnlyList<MapPoint2D> polygon) =>
        double.IsFinite(length) && double.IsFinite(width) && double.IsFinite(margin) &&
        length>0 && width>0 && margin>=0 &&
        (ContainsAxisAlignedVehicle(point,length+margin*2,width+margin*2,polygon) ||
         ContainsAxisAlignedVehicle(point,width+margin*2,length+margin*2,polygon));

    public static bool ContainsBody(MapPoint2D point,double radius,IReadOnlyList<MapPoint2D> polygon)
    {
        var inside=false;
        for(int i=0,j=polygon.Count-1;i<polygon.Count;j=i++)
        {
            var a=polygon[j];var b=polygon[i];
            if(Distance(point,a,b)<=radius+1e-8)return false;
            if((a.Y>point.Y)!=(b.Y>point.Y) && point.X<(b.X-a.X)*(point.Y-a.Y)/(b.Y-a.Y)+a.X)inside=!inside;
        }
        return inside;
    }

    private static bool ContainsAxisAlignedVehicle(MapPoint2D point,double length,double width,IReadOnlyList<MapPoint2D> polygon)
    {
        var points=new[]
        {
            new MapPoint2D(point.X-length/2,point.Y-width/2),
            new MapPoint2D(point.X+length/2,point.Y-width/2),
            new MapPoint2D(point.X+length/2,point.Y+width/2),
            new MapPoint2D(point.X-length/2,point.Y+width/2),
            new MapPoint2D(point.X,point.Y)
        };
        return points.All(corner=>Inside(corner,polygon)) &&
            points.Zip(points.Skip(1).Append(points[0]),(a,b)=>new MapPoint2D((a.X+b.X)/2,(a.Y+b.Y)/2))
                .All(midpoint=>Inside(midpoint,polygon));
    }

    private static bool Inside(MapPoint2D point,IReadOnlyList<MapPoint2D> polygon)
    {
        var inside=false;
        for(int i=0,j=polygon.Count-1;i<polygon.Count;j=i++)
        {
            var a=polygon[j];var b=polygon[i];
            if(Distance(point,a,b)<=1e-8)return true;
            if((a.Y>point.Y)!=(b.Y>point.Y) && point.X<(b.X-a.X)*(point.Y-a.Y)/(b.Y-a.Y)+a.X)inside=!inside;
        }
        return inside;
    }

    private static double Distance(MapPoint2D p,MapPoint2D a,MapPoint2D b)
    {
        var x=b.X-a.X;var y=b.Y-a.Y;var length=x*x+y*y;
        if(length<=1e-16)return Math.Sqrt((p.X-a.X)*(p.X-a.X)+(p.Y-a.Y)*(p.Y-a.Y));
        var t=Math.Clamp(((p.X-a.X)*x+(p.Y-a.Y)*y)/length,0,1);
        var dx=p.X-a.X-t*x;var dy=p.Y-a.Y-t*y;return Math.Sqrt(dx*dx+dy*dy);
    }
}
