"""Fixed DEV host evidence. No writes, container exec, credentials or HTTP mutations (except transient IMDSv2 token acquisition)."""
import datetime as dt
import hashlib
import http.client
import json
import os
import re
import socket
import stat
import subprocess
import time

HOSTS = {
    'i-0a66085b7b2411393': ('ip-10-20-0-63.ec2.internal', '4k7a-r4-r3-696ed03d-20261130T015815480Z-230e5f9c35', 'ff746c2381314c01cbd937bad581e6241f3cec9998bd8972d16dec63df16f70e', '8dbf307e3b7d58cac7f0e5dfe3c0a58fbe151c5e2d64a05d3c10ed4c418d4248'),
    'i-00de11a3f3c1a8aa5': ('ip-10-20-1-99.ec2.internal', '4k7a-r4-r4-696ed03d-20261130T024422056Z-7c6d24db2f', '950205685141f294d9cbb09ea76a3302f254e2c1d86ca1372648f16698b9e82e', 'b98d68caa710708dae0ccb206e99ae67c779d420b36798e2c794164e5d6a447d'),
}
ROOT = '/opt/enver/runtime-config/'
REF = '/etc/enver/api-image.env'
RUNTIME = '/run/enver/appsettings.Runtime.json'
UNIT = 'enver-api.service'
REPO = '926925605666.dkr.ecr.us-east-1.amazonaws.com/enver-dev-api'
NEW = 'sha256:e1ce127a5651df1f2f34321a557967c8606b2ef9a2aa3cc6781395a6834288db'
OLD = 'sha256:ac7b477c501a96f36854a981a66a6532d94672e1a71fe1edcf44c29e7738e651'
CONFIG = {NEW: 'sha256:254a782e6c7a5c6cad6da43b2dd4be9dc788a1f51fae49cfec255508ce11ffc0', OLD: 'sha256:d5c0310a27d9953e203470ba357905f657daebd81db3998d922dbb7e853144d0'}
TREE = '541fc5237a287c562ef4ac9be3acde4dfdd54ba1c5b7f21726cc8bfa200cc579'
RUNTIME_HASH = 'fabb7f3513639c16631f0bea6b97b6950dcdd3fa63f92d2c296e479e58c949e3'
MEDIA = dict(BucketName='enver-dev-media-926925605666', Region='us-east-1', UploadSigningInstanceRole='enver-dev-api-runtime', MaxReservationsPerWindow=10, ReservationWindowMinutes=10)
OWNER = '926925605666'
ENROLLMENT = dict(Enabled=False, RulesVersion='academic-v1', PolicyVersion='academic-policy-v1', MaxAttempts=10, WindowMinutes=10)
LEGACY_RUNTIME = 'media-v1'
PREQUAL_RUNTIME = 'runtime-010-media-v2'
TRACE = r'(?!0{32}$)[0-9a-f]{32}'
HEX = r'[0-9a-f]{32}'
EVENT = 'event=media_ingress_challenge route=POST:/api/v1/media/presign status=401 trace_id='
ENV = dict(PATH='/usr/bin:/bin', HOME='/nonexistent', LC_ALL='C', DOCKER_HOST='unix:///var/run/docker.sock', SYSTEMD_PAGER='cat')


class Closed(Exception):
    pass


def need(ok, code):
    if not ok:
        raise Closed(code)


def canonical(val):
    return json.dumps(val, sort_keys=True, separators=(',', ':')).encode()


def decode(raw):
    def pairs(items):
        out = {}
        for k, v in items:
            need(k not in out, 'DUPLICATE_FIELDS')
            out[k] = v
        return out
    return json.loads(raw, object_pairs_hook=pairs)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def now_ms():
    return time.time_ns() // 1_000_000


def meta(s):
    return (s.st_dev, s.st_ino, s.st_uid, s.st_gid, s.st_mode, s.st_nlink, s.st_size, s.st_mtime_ns, s.st_ctime_ns)


def secure_read(path, limit, owner=None, mode=None):
    with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), 'rb') as f:
        s = os.fstat(f.fileno())
        need(stat.S_ISREG(s.st_mode) and s.st_nlink == 1 and 0 <= s.st_size <= limit and
             (owner is None or (s.st_uid, s.st_gid) == (owner, owner)) and
             (mode is None or stat.S_IMODE(s.st_mode) == mode), 'READ_METADATA')
        data = f.read(limit + 1)
        need(len(data) == s.st_size and meta(os.fstat(f.fileno())) == meta(s), 'READ_DRIFT')
        return data, s


def run(*args, limit=524288):
    # Fixed argv only. All process output is kept private; finite reads and process timeout.
    with subprocess.Popen(args, env=ENV, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as p:
        # The outer SSM shell runs Python with a hard timeout, including pipe reads.
        data = p.stdout.read(limit + 1)
        if len(data) > limit:
            p.kill()
            raise Closed('READ_LIMIT')
        need(p.wait(timeout=5) == 0, 'SYSTEM_READ_FAILED')
        return data


def http(host, port, method, path, limit, headers=None):
    # http.client cannot inherit proxy settings, follow redirects, or use a cookie jar.
    conn = http.client.HTTPConnection(host, port, timeout=3)
    try:
        conn.request(method, path, headers=headers or {})
        ans = conn.getresponse()
        body = ans.read(limit + 1)
        need(ans.status == 200 and len(body) <= limit, 'INTERNAL_HTTP_FAILED')
        return body
    finally:
        conn.close()


def own_instance():
    host = '169.254.169.254'
    token = http(host, 80, 'PUT', '/latest/api/token', 2048, {'X-aws-ec2-metadata-token-ttl-seconds': '30'}).decode('ascii')
    need(bool(token) and not any(c in token for c in '\r\n'), 'IMDS_TOKEN')
    return http(host, 80, 'GET', '/latest/meta-data/instance-id', 64, {'X-aws-ec2-metadata-token': token}).decode('ascii').strip()


def boot_id():
    with open('/proc/sys/kernel/random/boot_id', 'rb') as f:
        text = f.read(50).decode('ascii').strip().replace('-', '')
    need(re.fullmatch(HEX, text), 'BOOT_ID')
    return text


def unit_properties():
    props = ['ActiveState','SubState','NeedDaemonReload','InvocationID','MainPID','NRestarts','Restart','StandardOutput','StandardError','ExecStartPre']
    d = dict(line.split('=', 1) for line in run('/usr/bin/systemctl', 'show', UNIT, *['--property='+p for p in props]).decode().splitlines())
    need(set(d) == set(props) and [d[k] for k in props[0:3]] == ['active','running','no'] and
         [d[k] for k in ('NRestarts','Restart','StandardOutput','StandardError')] == ['0','no','journal','journal'] and
         re.fullmatch(HEX, d['InvocationID']) and re.fullmatch(r'[1-9][0-9]{0,8}', d['MainPID']), 'SERVICE_NOT_STABLE')
    return d


def image_view(digest):
    ref = REPO + '@' + digest
    need(secure_read(REF, 512, 0)[0].rstrip(b'\r\n') == ('ENVER_API_IMAGE=' + ref).encode(), 'IMAGE_REFERENCE')
    # Docker format passes only selected fields to the collector, never Config.Env.
    cid, config, running, pid, since, requested, restarts, mounts, log = decode(run('/usr/bin/docker','container','inspect','--format',
        '[{{json .Id}},{{json .Image}},{{json .State.Running}},{{json .State.Pid}},{{json .State.StartedAt}},{{json .Config.Image}},{{json .RestartCount}},{{json .Mounts}},{{json .HostConfig.LogConfig}}]', 'enver-api'))
    digests, image_id, arch, system = decode(run('/usr/bin/docker','image','inspect','--format',
        '[{{json .RepoDigests}},{{json .Id}},{{json .Architecture}},{{json .Os}}]', ref))
    need(re.fullmatch(r'[0-9a-f]{64}', cid) and config == image_id == CONFIG[digest] and ref in digests and requested == ref and
         running is True and type(pid) is int and 1 < pid < 2**31 and restarts == 0 and log == {'Type':'journald','Config':{}} and arch == 'amd64' and system == 'linux', 'IMAGE_BINDING')
    matches = [m for m in mounts if m['Destination'] == RUNTIME]
    need(len(matches) == 1 and matches[0]['RW'] is False and matches[0]['Source'] == RUNTIME and matches[0]['Type'] == 'bind', 'MOUNT_READ_ONLY')
    since = re.sub(r'(\.\d{6})\d+Z$', r'\1Z', since)
    parsed = dt.datetime.fromisoformat(since.replace('Z', '+00:00'))
    started = int(parsed.timestamp() * 1000)
    need(0 < started <= now_ms(), 'CONTAINER_START_TIME')
    return cid, pid, started


def materializer(unit, host):
    _, leaf, wrapper_hash, unit_hash = HOSTS[host]
    root = ROOT + leaf
    need(sha(run('/usr/bin/systemctl', 'cat', UNIT)) == unit_hash, 'UNIT_PIN')
    paths = re.findall(r'\bpath=([^ ;}]+)', unit['ExecStartPre'])
    need(len(paths) == 1 and re.fullmatch(r'/opt/enver/runtime-config/[A-Za-z0-9_./-]+', paths[0]) and
         os.path.realpath(paths[0]) == paths[0], 'WRAPPER_PATH')
    wrapper, st = secure_read(paths[0], 16384, 0)
    need(not st.st_mode & 0o7022 and sha(wrapper) == wrapper_hash and (root + '/Enver.RuntimeConfig.Materializer --materialize').encode() in wrapper,
         'MATERIALIZER_SELECTION')
    need(os.path.realpath(root) == root, 'MATERIALIZER_ROOT')
    files = {}
    for name, dirs, members in os.walk(root, followlinks=False, onerror=lambda _: need(False,'TREE_WALK')):
        for d in [name] + [os.path.join(name, x) for x in dirs]:
            s = os.lstat(d)
            need(stat.S_ISDIR(s.st_mode) and (s.st_uid, s.st_gid, stat.S_IMODE(s.st_mode)) == (0,0,0o700), 'TREE_DIRECTORY')
        for item in members:
            p = os.path.join(name, item)
            rel = os.path.relpath(p, root)
            need(len(files) < 366 and re.fullmatch(r'[A-Za-z0-9_./-]+', rel), 'TREE_INVENTORY')
            data, s = secure_read(p, 128 * 1024**2, 0)
            need(not s.st_mode & 0o7022, 'TREE_MEMBER')
            files[rel] = [sha(data), s.st_size, format(stat.S_IMODE(s.st_mode),'04o')]
    need(len(files) == 366 and sha(canonical(files)) == TREE, 'TREE_PIN')
    return root


def runtime_contract(data, expected):
    config = decode(data)
    settings = config['Media']
    need(type(settings) is dict, 'MEDIA_SETTINGS')
    flags=[type(settings.get(k)) is type(v) and settings[k]==v for k,v in MEDIA.items()]
    need(all(flags), 'MEDIA_SETTINGS')
    if expected == LEGACY_RUNTIME:
        need(set(settings)==set(MEDIA) and 'RescuerEnrollment' not in config, 'LEGACY_RUNTIME_CONTRACT')
        return dict(runtimeContract=LEGACY_RUNTIME, **dict(zip(MEDIA_KEYS, flags)))
    need(expected == PREQUAL_RUNTIME and set(settings)==set(MEDIA)|{'ExpectedBucketOwner'} and
         type(settings['ExpectedBucketOwner']) is str and settings['ExpectedBucketOwner']==OWNER, 'MEDIA_SETTINGS')
    enrollment = config.get('RescuerEnrollment')
    need(type(enrollment) is dict and set(enrollment)==set(ENROLLMENT) and all(
        type(enrollment[k]) is type(v) and enrollment[k]==v for k,v in ENROLLMENT.items()), 'ENROLLMENT_SETTINGS')
    return dict(runtimeContract=PREQUAL_RUNTIME, **dict(zip(MEDIA_KEYS, flags)), mediaExpectedBucketOwnerPresent=True,
                rescuerEnrollmentPresent=True, rescuerEnrollmentEnabled=enrollment['Enabled'], rescuerRulesVersionPresent=True,
                rescuerPolicyVersionPresent=True, rescuerMaxAttemptsPresent=True, rescuerWindowMinutesPresent=True)


def runtime_view(pid, expected_hash=RUNTIME_HASH, expected_contract=LEGACY_RUNTIME):
    data, st = secure_read(RUNTIME, 1048576, 1654, 0o600)
    need(sha(data) == expected_hash and run('/usr/bin/findmnt','-n','-o','FSTYPE','-T',RUNTIME).strip() == b'tmpfs', 'RUNTIME_PIN')
    # Match Docker's declared bind to the actual mount namespace without starting a process in the container.
    with open(f'/proc/{pid}/mountinfo','rb') as f:
        raw = f.read(524289)
    rows = [r for r in (l.split() for l in raw.splitlines()) if len(r) > 6 and r[4] == RUNTIME.encode()]
    need(len(raw) <= 524288 and len(rows) == 1 and b'ro' in rows[0][5].split(b',') and rows[0][rows[0].index(b'-')+1] == b'tmpfs', 'KERNEL_MOUNT_READ_ONLY')
    seen, mounted = secure_read(f'/proc/{pid}/root'+RUNTIME, 1048576, 1654, 0o600)
    need(meta(st) == meta(mounted) and data == seen, 'MOUNT_BYTES')
    return dict(uid=1654,gid=1654,mode='0600',size=st.st_size,fstype='tmpfs'), runtime_contract(data, expected_contract)


def classify(rows):
    seen_started = 0
    for row in rows:
        msg = row['MESSAGE']
        need(type(msg) is str, 'LOG_FORMAT')
        need(not re.search(r'event=startup status=failed|unhandled exception|fatal startup|core dumped', msg, re.I), 'STARTUP_FATAL')
        need(not re.search(r'media.{0,55}(?:missing|invalid)|(?:missing|invalid).{0,55}media', msg, re.I), 'MEDIA_INITIALIZATION')
        need(not re.search(r'category=aws severity=(?:error|critical)|unable to (?:find|locate|load) (?:aws )?credentials|credential.{0,30}(?:failed|failure)', msg, re.I), 'AWS_CREDENTIALS')
        need(not re.search(r'category=(?:authentication|mongodb-initialization) severity=(?:error|critical)|category=mongodb-initialization .+outcome=(?:incompatible|unavailable)',msg,re.I), 'AUTH_INITIALIZATION')
        need(not re.search(r'scheduled restart|start request repeated|category=hosting-lifecycle .+outcome=stopping', msg,re.I), 'RESTART_LOOP')
        seen_started += (msg == 'event=diagnostic category=hosting-lifecycle severity=info outcome=started')
    need(seen_started == 1, 'STARTUP_LOG_COVERAGE')


# Embedded after the pinned R10 file/runtime/image helpers by build-host-evidence.cjs.
START_UTC = r'[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}Z'
MEDIA_KEYS = ('MediaBucketNameExact','MediaRegionExact','MediaUploadSigningRoleExact','MediaMaxReservationsExact','MediaReservationWindowExact')
FAILURE = {'STARTUP_FATAL':'FATAL_STARTUP','AWS_CREDENTIALS':'AWS_CREDENTIAL_FAILURE',
           'MEDIA_INITIALIZATION':'MEDIA_CONFIG_FAILURE','AUTH_INITIALIZATION':'AUTH_INIT_FAILURE','RESTART_LOOP':'RESTART_LOOP'}


def parameters(instance, image, trace, since):
    need(instance in HOSTS, 'INPUT_INSTANCE')
    need(image in CONFIG, 'INPUT_DIGEST')
    if trace == 'NONE' and since == 'NONE':
        need(image == OLD, 'CANDIDATE_TRACE_REQUIRED')
        return None
    need(image == NEW and isinstance(trace, str) and re.fullmatch(TRACE, trace) and isinstance(since, str) and re.fullmatch(START_UTC, since), 'INPUT_TRACE')
    request = int(dt.datetime.strptime(since,'%Y-%m-%dT%H:%M:%S.%fZ').replace(tzinfo=dt.timezone.utc).timestamp()*1000)
    need(0 <= now_ms()-request <= 120000, 'TRACE_TIME_WINDOW')
    return request


def daemon_pid():
    raw = run('/usr/bin/systemctl','show','docker.service','--property=MainPID','--value').decode('ascii').strip()
    need(re.fullmatch(r'[1-9][0-9]{0,8}',raw) and os.readlink('/proc/'+raw+'/exe') == '/usr/bin/dockerd', 'JOURNAL_DAEMON_SCOPE')
    return raw


def observed_trace(boot,cid,daemon,started,trace,request):
    # Native Docker logging, not the attached CLI PID. Match trusted sender fields and full container ID.
    filt = dict(_BOOT_ID=boot,_SYSTEMD_UNIT='docker.service',_TRANSPORT='journal',_PID=daemon,_EXE='/usr/bin/dockerd',CONTAINER_ID_FULL=cid)
    raw = run('/usr/bin/journalctl','--quiet','--no-pager','--output=json','--lines=1025',
              '--since=@'+str(started//1000), '--output-fields=MESSAGE,_BOOT_ID,_SYSTEMD_UNIT,_TRANSPORT,_PID,_EXE,CONTAINER_ID_FULL',
              *[k+'='+v for k,v in filt.items()], limit=1048576)
    rows=[decode(row) for row in raw.splitlines()]
    need(0<len(rows)<=1024 and all(all(r.get(k)==v for k,v in filt.items()) for r in rows),'JOURNAL_SCOPE')
    times=[int(r['__REALTIME_TIMESTAMP'])//1000 for r in rows]
    need(times==sorted(times) and started<=times[0]<=times[-1]<=now_ms(),'JOURNAL_TIME')
    classify(rows)
    if request is None:
        return False
    need(request>=started,'REQUEST_PRECEDES_CONTAINER')
    hit=[i for i,r in enumerate(rows) if re.search(r'(?:^| )trace_id='+trace+r'(?:$| )',r['MESSAGE'])]
    need(len(hit)==1 and rows[hit[0]]['MESSAGE']==EVENT+trace and times[hit[0]]>=request,'TRACE_NOT_PROVEN')
    return True


def collect(instance,image,trace,since):
    request=parameters(instance,image,trace,since)
    need(own_instance()==instance and socket.gethostname()==HOSTS[instance][0], 'WRONG_INSTANCE')
    boot,unit,daemon=boot_id(),unit_properties(),daemon_pid()
    cid,pid,started=image_view(image)
    materializer(unit,instance)
    meta0,contract=runtime_view(pid)
    need(http('127.0.0.1',8080,'GET','/health',32)==b'Healthy','LOCAL_HEALTH')
    found=observed_trace(boot,cid,daemon,started,trace,request)
    need(boot_id()==boot and unit_properties()==unit and daemon_pid()==daemon and image_view(image)==(cid,pid,started) and
         runtime_view(pid)==(meta0,contract),'OBSERVATION_DRIFT')
    stamp=dt.datetime.now(dt.timezone.utc).isoformat(timespec='milliseconds').replace('+00:00','Z')
    return dict(instanceId=instance,hostname=HOSTS[instance][0],timestampUtc=stamp,serviceActive=True,containerId=cid,
        runningImageDigest=image,runtimeFileSha256=RUNTIME_HASH,runtimeMountReadOnly=True,materializerSha256=TREE,
        localHealthStatus=200,startupClassification='PASS',traceFound=found,traceStatusCode=401 if found else None,
        traceRouteMatch=found,**{key: contract[key] for key in MEDIA_KEYS})


def safe_result(argv):
    try:
        return 0,canonical(collect(*argv))
    except Closed as e:
        code=e.args[0]
        # All other errors collapse to fixed FAIL; no exception detail, request, trace or process output.
        return 1,canonical({'startupClassification':FAILURE.get(code,'FAIL')})
    except Exception:
        return 1,b'{"startupClassification":"FAIL"}'


if __name__=='__main__':
    code, result=safe_result([os.environ.get('SSM_'+x) for x in ('ExpectedInstanceId','ExpectedImageDigest','ExpectedTraceId','RequestStartUtc')])
    print(result.decode('ascii'))
    raise SystemExit(code)
