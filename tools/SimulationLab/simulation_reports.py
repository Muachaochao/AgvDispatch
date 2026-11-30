"""Chinese recovery guidance and bounded, read-only historical replay."""
import json
import math
import re

from replay_events import ReplayEvidence, records, resource_ids

REPORT_ID = re.compile(r'^[a-f0-9]{32}$')
LAY_BY_PREFIX = 'SIM-ROAD-HOLD-'
WINDOW_NUMBER = re.compile(r'-W(\d+)(?:-|$)')
MAX_REPORT_BYTES = 2 * 1024 * 1024
MAX_TASK_DETAILS_BYTES = 48 * 1024 * 1024
# Long factory campaigns retain large raw observations. Keep file, line,
# frame-count and response-size limits independent.
MAX_REPLAY_BYTES = 2 * 1024 * 1024 * 1024
MAX_LINE_BYTES = 4 * 1024 * 1024
MAX_RESPONSE_BYTES = 7 * 1024 * 1024
MAX_REPLAY_FRAMES = 2000


def _lay_by_observations(sample, previous, evidence):
    cars = sample.get('device', {}).get('cars', {})
    pockets = {}
    for vehicle, car in cars.items():
        site, edge = car.get('station') or car.get('site') or '', car.get('motionEdge') or ''
        if edge.startswith(LAY_BY_PREFIX) and edge.endswith(('-IN', '-OUT')):
            pockets[vehicle] = (edge[:-4], 'exiting') if edge.endswith('-OUT') else (edge[:-3], 'entering')
        elif site.startswith(LAY_BY_PREFIX) and car.get('moving') is False:
            pockets[vehicle] = (site, 'stopped')
    if not pockets:
        return {}
    junctions = {'X-' + pocket[len(LAY_BY_PREFIX):] for pocket, _ in pockets.values()}
    holders = {junction: set() for junction in junctions}
    raw_leases = sample.get('leases')
    for lease in records(raw_leases):
        resource = lease.get('ResourceId') or lease.get('resourceId')
        owner = lease.get('VehicleId') or lease.get('vehicleId')
        if resource in holders and isinstance(owner, str):
            holders[resource].add(owner)
    waiting = {}
    for request in records(sample.get('trafficWaitRequests')):
        vehicle = request.get('VehicleId') or request.get('vehicleId')
        if vehicle in pockets:
            waiting.setdefault(vehicle, set()).update(resource_ids(request.get('ResourceIds', request.get('resourceIds'))))
    result = {}
    for vehicle, (pocket, motion) in pockets.items():
        junction = 'X-' + pocket[len(LAY_BY_PREFIX):]
        owners = sorted(holders[junction]) if isinstance(raw_leases, list) else None
        old = previous.get(vehicle, {})
        same_pocket = old.get('pocketId') == pocket
        waited = sorted(waiting.get(vehicle, ()))
        state = motion
        if motion == 'stopped' and waited:
            state = 'waiting'
        elif (motion == 'stopped' and same_pocket and owners is not None and vehicle in owners and
              (old['state'] == 'granted' or old['state'] in ('stopped', 'waiting') and
               old.get('junctionHolders') is not None and vehicle not in old['junctionHolders'])):
            state = 'granted'
        command = cars[vehicle].get('current_task') or ''
        number = WINDOW_NUMBER.search(command) if isinstance(command, str) else None
        result[vehicle] = dict(pocketId=pocket, state=state, junctionId=junction, junctionHolders=owners,
                               waitingResources=waited, windowNumber=int(number[1]) if number else
                               old.get('windowNumber') if same_pocket and state in ('stopped', 'waiting') else None)
        if (same_pocket and vehicle in (old.get('junctionHolders') or ()) and
                owners is not None and vehicle not in owners and motion == 'stopped'):
            evidence.add(sample['time'], 'layby-junction-released', 'traffic', '旁停位主路租约已释放（采样）',
                         '路权采样', vehicleId=vehicle, stationId=pocket, resourceIds=[junction])
    return result


def _linked(path):
    return path.is_symlink() or (hasattr(path, 'is_junction') and path.is_junction())


def _bounded_file(path, maximum):
    if _linked(path) or not path.is_file() or path.stat().st_size > maximum:
        raise ValueError('证据文件不存在或超出读取边界。')
    return path


def _finite_time(value):
    return value if type(value) in (int, float) and math.isfinite(value) else 0
SIGNALS = {'FullBoxRequested':'满箱呼叫', 'BoxPresent':'箱体检测', 'Faulted':'设备故障',
    'CommunicationOnline':'设备通讯', 'FullBoxRequestAcknowledged':'满箱呼叫响应',
    'FullBoxRemoved':'满箱已拉走', 'EmptyBoxTaskAcknowledged':'空箱任务响应',
    'EmptyBoxPlaced':'空箱已放到位', 'Ready':'倒料就绪', 'Done':'倒料完成',
    'DumperReady':'倒料就绪', 'DumpingCompleted':'倒料完成'}


def guidance(details, device):
    from scenarios import STEP_NAMES
    result = []
    for tid, detail in details.items():
        task = detail.get('task', {})
        if task.get('stage') in ('Completed', 'Cancelled'): continue
        steps = detail.get('steps', [])
        current = next((step for step in steps if step.get('isCurrent')), None)
        current = current or next((step for step in steps if step.get('status') in (
            'Ready','Executing','WaitingForTraffic','ManualIntervention','Failed')), {})
        vehicle = task.get('vehicleId')
        car = device.get('cars', {}).get(vehicle, {})
        unmet = [condition for condition in (current.get('progressConditions') or detail.get('plcConditions', []))
                 if condition.get('satisfied') is False]
        conditions = []
        for condition in unmet:
            label = SIGNALS.get(condition.get('variableName'), condition.get('name') or '设备条件')
            expected = '有效' if condition.get('expectedValue') else '复位'
            quality = condition.get('quality')
            conditions.append(f"{condition.get('stationId') or task.get('stationId') or '设备'}的{label}需{expected}" +
                              ('，当前通讯数据不可靠' if quality not in (None, 'Good') else ''))
        blocked = ('；'.join(conditions) or current.get('waitingExplanation') or
                   current.get('errorMessage') or detail.get('waitingExplanation') or
                   '等待正式调度与设备反馈')
        action = '按当前步骤核对车辆位置、载荷归属和设备周期；恢复后继续原任务。'
        feedback = '原任务编号保持不变，当前步骤完成后推进下一步；路权由正式后台按证据释放。'
        if car.get('offline'):
            blocked = f'{vehicle}通讯已断开'
            action = '在故障面板解除该车断连，核对停车位置和实际载荷；已有恢复条目需逐项核验。'
            feedback = '车辆恢复在线且观测新鲜，原运输编号仍一致，原任务继续。'
        elif car.get('paused'):
            blocked = f'{vehicle}处于暂停'
            action = '先确认路线可通行，再解除该车暂停。'
        elif car.get('obstacle') or car.get('blocked') or car.get('blockedByVehicle'):
            blocked = (f"前方车辆{car['blockedByVehicle']}占用通行空间"
                       if car.get('blockedByVehicle') else '车端仍报告障碍或任务已进入受阻冻结')
            action = ('先清除虚拟障碍并确认车辆停稳；如果任务已进入状态7，必须重新评估恢复候选，'
                      '不能直接恢复运动。')
            feedback = ('若存在可信站点和安全路线，由原车发送一次替代导航；否则先移动到安全点或转人工处置。')
        elif conditions:
            action = '核对并恢复：' + '；'.join(conditions) + '。先解除故障注入，按设备实际周期恢复条件。'
            feedback = '对应设备条件全部满足、数据新鲜，当前步骤自动推进；结束态信号保持复位，不额外置位。'
        elif not vehicle:
            action = '查看车辆排除原因：在线、空载、无原任务、无残留占用且能到达工位；忙车完成后由正式调度接单。'
            feedback = '此原任务获得唯一车辆；已执行任务不换车，同一车辆不同时承接两单。'
        result.append(dict(taskId=tid, vehicleId=vehicle, stationId=task.get('stationId'),
            stepNumber=current.get('sequence'), stepName=STEP_NAMES.get(current.get('stepType'), '等待派车'),
            blockedBy=blocked, waitReason=blocked, restoreAction=action, expectedFeedback=feedback,
            site=car.get('site'), x=car.get('x'), y=car.get('y')))
    return result


def _roots(runtime):
    from controller import validate_root
    roots = []
    try:
        current, *_ = validate_root(runtime.root)
        roots.append(current)
    except (OSError, ValueError, KeyError): pass
    for candidate in runtime.root.parent.glob('web-single-vehicle-*'):
        try:
            current, *_ = validate_root(candidate)
            if current not in roots: roots.append(current)
        except (OSError, ValueError, KeyError): pass
    return roots


def _runs(runtime):
    checked = 0
    for root in _roots(runtime):
        for path in root.glob('simulation-run-*'):
            checked += 1
            if checked > 5000: return
            if _linked(path): continue
            if path.is_dir() and REPORT_ID.fullmatch(path.name.removeprefix('simulation-run-')):
                yield root, path


def history(runtime):
    from controller import read
    records = []
    for root, run in _runs(runtime):
        path = run / 'report.json'
        try:
            value = read(_bounded_file(path, MAX_REPORT_BYTES))
            if not isinstance(value, dict) or value.get('id') != run.name.removeprefix('simulation-run-'): continue
            records.append({key:value.get(key) for key in ('id','name','status','message','finishedAt','metrics','firstFailure')}
                           | dict(rootName=root.name))
        except (OSError, ValueError, TypeError): continue
    preferred = {}
    for record in records:
        identity = record.get('id')
        previous = preferred.get(identity)
        if previous is None or _finite_time(record.get('finishedAt')) > _finite_time(previous.get('finishedAt')):
            preferred[identity] = record
    return sorted(preferred.values(), key=lambda item:_finite_time(item.get('finishedAt')), reverse=True)[:100]


def find_run(runtime, identity):
    if not isinstance(identity, str) or not REPORT_ID.fullmatch(identity):
        raise ValueError('报告编号无效。')
    for _, run in _runs(runtime):
        if run.name == 'simulation-run-' + identity: return run
    raise ValueError('历史报告不存在或未保存在最近实例中。')


def saved_task_detail(runtime, report_id, task_id):
    from controller import read
    try:
        run = find_run(runtime, report_id)
        details = read(_bounded_file(run / 'all-task-details.json', MAX_TASK_DETAILS_BYTES))
    except (OSError, ValueError, TypeError):
        return None
    detail = details.get(task_id) if isinstance(details, dict) else None
    task = detail.get('task') if isinstance(detail, dict) else None
    if not isinstance(task, dict) or task.get('taskId') != task_id:
        return None
    return dict(detail, evidenceSource='saved-report-detail',
                evidenceMessage='显示本轮报告保存的最后一次任务观察。')


def _present_report(value):
    if not isinstance(value, dict) or not isinstance(value.get('taskSummary'), list):
        return value
    rows = []
    for original in value['taskSummary']:
        row = dict(original) if isinstance(original, dict) else original
        if isinstance(row, dict) and row.get('stage') in ('Completed', 'Cancelled'):
            row.update(currentStepNumber=None, currentStepType=None, currentStepStatus=None,
                       currentStepName='已完成' if row['stage'] == 'Completed' else '已取消')
        rows.append(row)
    return dict(value, taskSummary=rows)


def report(runtime, identity=None):
    from controller import read
    if identity is None: return _present_report(runtime.report)
    path = find_run(runtime, identity) / 'report.json'
    value = read(_bounded_file(path, MAX_REPORT_BYTES))
    if not isinstance(value, dict) or value.get('id') != identity:
        raise ValueError('报告编号与证据目录不一致。')
    return _present_report(value)


def replay(runtime, identity):
    from controller import read
    run = find_run(runtime, identity)
    saved_report = read(_bounded_file(run / 'report.json', MAX_REPORT_BYTES))
    if not isinstance(saved_report, dict) or saved_report.get('id') != identity:
        raise ValueError('报告编号与证据目录不一致。')
    simulation_rate = saved_report.get('simulationRate')
    if not isinstance(simulation_rate, (int, float)) or simulation_rate <= 0:
        simulation_rate = (saved_report.get('metrics') or {}).get('effectiveRate')
    if not isinstance(simulation_rate, (int, float)) or simulation_rate <= 0:
        simulation_rate = 1
    clock_source = saved_report
    if not saved_report.get('simulationOriginUnixMs'):
        try:
            lab = read(_bounded_file(run.parent / 'lab.json', MAX_REPORT_BYTES))
            scenario = read(_bounded_file(run / 'scenario.json', MAX_REPORT_BYTES))
            origin = _finite_time(lab.get('simulationOriginUnixMs'))
            if (scenario.get('rootName') == run.parent.name and lab.get('simulationRate') == simulation_rate
                    and 0 < origin / 1000 <= _finite_time(saved_report.get('startedAt'))):
                clock_source = dict(saved_report, simulationOriginUnixMs=origin)
        except (AttributeError, OSError, ValueError, TypeError):
            pass
    evidence = ReplayEvidence(clock_source, simulation_rate)
    try:
        details = read(_bounded_file(run / 'all-task-details.json', MAX_TASK_DETAILS_BYTES))
        if isinstance(details, dict):
            evidence.task_details(details)
    except (OSError, ValueError, TypeError):
        evidence.warnings.append('本轮未保留可读取的任务执行日志。')
    if saved_report.get('replayReleaseAuditError'):
        evidence.warnings.append('本轮未能保存逐资源释放审计。')
    evidence.call_rows(saved_report.get('callRows'))
    try:
        evidence.release_audit(read(_bounded_file(run / 'replay-release-audit.json', MAX_LINE_BYTES)))
    except (OSError, ValueError, TypeError):
        pass
    try:
        evidence.recovery_audit(read(_bounded_file(run / 'replay-recovery-audit.json', MAX_LINE_BYTES)))
    except (OSError, ValueError, TypeError):
        if saved_report.get('replayRecoveryAuditError'):
            evidence.warnings.append('本轮未能保存改道续接审计。')
    try:
        evidence.traffic_lifecycle(read(_bounded_file(run / 'replay-traffic-lifecycle.json', MAX_LINE_BYTES)))
    except (OSError, ValueError, TypeError):
        if saved_report.get('replayTrafficAuditError'):
            evidence.warnings.append('本轮未能保存路权生命周期日志。')
    evidence.device_files(run.parent)
    if evidence.origin is not None and evidence.start is not None and evidence.end is not None:
        try:
            receipts = read(_bounded_file(run / 'accepted-3066.json', MAX_LINE_BYTES))
            if isinstance(receipts, list):
                for item in receipts:
                    if isinstance(item, dict):
                        evidence.device_event(item, item.get('vehicle'))
        except (OSError, ValueError, TypeError):
            pass
    evidence.prepare_positions()
    path = run / 'observations.jsonl'
    if path.exists() or _linked(path):
        _bounded_file(path, MAX_REPLAY_BYTES)
    def lines():
        if not path.exists():
            return
        with path.open('rb') as stream:
            while True:
                line = stream.readline(MAX_LINE_BYTES + 1)
                if not line: break
                if len(line) > MAX_LINE_BYTES:
                    raise ValueError('单次采样超出4MB，不能在界面回放，请查看原始证据。')
                yield line
    map_path = run / 'map.json'
    navigation = None
    map_message = None
    if map_path.exists():
        if _linked(map_path) or not map_path.is_file() or map_path.stat().st_size > MAX_LINE_BYTES:
            map_message = '地图文件超出界面回放边界；位置与时间轴仍可查看，请在实例中查看原始地图。'
        else:
            navigation = read(map_path)
    map_bytes = len(json.dumps(navigation, ensure_ascii=False, allow_nan=False).encode('utf-8'))
    if map_bytes > MAX_LINE_BYTES:
        navigation = None
        map_bytes = 4
        map_message = '地图超出界面响应边界；请在实例中查看原始地图。'
    event_budget = min(2 * 1024 * 1024, max(0, (MAX_RESPONSE_BYTES - map_bytes - 16384) // 3))
    timeline_budget = MAX_RESPONSE_BYTES - map_bytes - event_budget - 8192
    timeline = []
    timeline_bytes = 0
    stride = 1

    def append_sample(index, value, lay_bys, final=False):
        nonlocal stride, timeline, timeline_bytes
        vehicles = [dict(vehicleId=vehicle, x=car.get('x'), y=car.get('y'), angle=car.get('angle'),
            site=car.get('station') or car.get('site'), loaded=car.get('loaded'), moving=car.get('moving'),
            batteryPercent=car.get('batteryPercent'), charging=evidence.charging_at(vehicle, car, value['time']),
            blocked=car.get('blocked'), blockedByVehicle=car.get('blockedByVehicle'),
            paused=car.get('paused'), offline=car.get('offline'),
            waitReason=car.get('waitReason'), taskId=car.get('current_task'))
            for vehicle, car in value.get('device', {}).get('cars', {}).items()]
        for vehicle in vehicles:
            if vehicle['vehicleId'] in lay_bys:
                vehicle['layBy'] = lay_bys[vehicle['vehicleId']]
        tasks = []
        for tid, task in value.get('tasks', {}).items():
            if not isinstance(task, dict):
                continue
            stage = task.get('stage')
            row = dict(taskId=tid, stationId=task.get('stationId'), vehicleId=task.get('vehicleId'), stage=stage)
            if stage not in ('Completed', 'Faulted', 'Cancelled'):
                row.update(step=task.get('progress'), waitReason=task.get('waitingExplanation'))
            tasks.append(row)
        # Lease snapshots still feed replay events, where changes have timestamps.
        frame = dict(time=value['time'], vehicles=vehicles, tasks=tasks)
        frame_bytes = len(json.dumps(frame, ensure_ascii=False, allow_nan=False).encode('utf-8')) + 2
        if frame_bytes > timeline_budget:
            raise ValueError('单次回放数据过大，请查看实例中的原始采样证据。')
        timeline.append((index, frame, frame_bytes))
        timeline_bytes += frame_bytes
        limit = MAX_REPLAY_FRAMES if final else MAX_REPLAY_FRAMES - 1
        while len(timeline) > 1 and (timeline_bytes > timeline_budget or len(timeline) > limit):
            stride *= 2
            reduced = [row for row in timeline if row[0] % stride == 0 or (final and row[0] == index)]
            timeline = reduced if len(reduced) < len(timeline) else [timeline[-1]]
            timeline_bytes = sum(row[2] for row in timeline)

    count = 0
    lay_bys = {}
    for index, line in enumerate(lines()):
        count = index + 1
        value = json.loads(line)
        evidence.observe(value)
        lay_bys = _lay_by_observations(value, lay_bys, evidence)
        if index % stride == 0:
            append_sample(index, value, lay_bys)
    if count and timeline[-1][0] != count - 1:
        append_sample(count - 1, value, lay_bys, final=True)
    events, coverage = evidence.finish(event_budget)
    return dict(id=identity, timeline=sorted((row[1] for row in timeline), key=lambda frame: frame["time"]), map=navigation, mapMessage=map_message,
                events=events, evidence=coverage,
                simulationRate=simulation_rate, totalSamples=count, sampled=count > len(timeline))
