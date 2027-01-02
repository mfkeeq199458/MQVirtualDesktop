"""Opt-in Windows smoke test. One new MQ child sign-in, shared preparation and normal release.

Never run unattended or in CI. Requires explicit user consent, saved work and a matched build pair.
No task is launched. Do not retry a failed or uncertain action, force-close a process or log off by ID.
"""
import argparse
import json
import os
import subprocess
import time
import uuid
from pathlib import Path


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    parser.add_argument('--allow-one-child-signin-and-signout', action='store_true', required=True)
    args = parser.parse_args()
    exe = args.directory.resolve() / 'MQVirtualDesktop.exe'
    require(os.name == 'nt' and exe.is_file() and exe.with_name('MQVirtualDesktop.Host.exe').is_file(), 'Missing build pair')
    data = Path(os.environ['LOCALAPPDATA']) / 'MQVirtualDesktop'
    apps = data / 'allowed-apps.json'
    if (data / 'apps.json').exists():
        lists = json.loads((data / 'apps.json').read_bytes())
        require(not lists['block'] and not any(item.get('auto') for item in lists['allow']), 'App rules configured')
    else:
        blocked = data / 'blocked-apps.txt'
        require(not blocked.exists() or not blocked.read_bytes().strip(), 'Blocked apps configured')
        if apps.exists():
            require(not any(item.get('Auto') for item in json.loads(apps.read_bytes())), 'Automatic apps configured')

    def doctor():
        report = json.loads(subprocess.check_output([exe, 'doctor'], timeout=15))
        flags = {row['Check']: row['Result'] for row in report['checks']}
        require(not report.get('warning'), 'Startup warning')
        return report, flags

    def clean(report, flags):
        return (report['state'] == 'Available' and flags['wts'] == 'free' and flags['recovery'] == 'clear'
                and all(flags[k] == 'absent' for k in ('agent', 'hostLock', 'seatLock', 'loginScript', 'agentRun', 'targetedAgent')))

    before, flags = doctor()
    require(clean(before, flags), 'Not safe to start a new session')
    parent = before['parentSession']
    require(parent > 0, 'Invalid parent')
    a, b = uuid.uuid4().hex, uuid.uuid4().hex
    count = 0
    client = subprocess.Popen([exe, 'mcp', '--shared'], stdin=subprocess.PIPE, stdout=subprocess.PIPE)

    def tool(owner, name, **arguments):
        nonlocal count
        count += 1
        request = dict(jsonrpc='2.0', id=count, method='tools/call', params={
            'name': name, 'arguments': arguments, '_meta': {'threadId': owner}})
        client.stdin.write((json.dumps(request) + '\n').encode())
        client.stdin.flush()
        reply = json.loads(client.stdout.readline())
        require(reply.get('id') == count and 'result' in reply, 'No matching response: ' + name)
        result = reply['result']
        try:
            value = json.loads(result['content'][0]['text'])
        except (KeyError, ValueError):
            raise RuntimeError('No verified receipt: ' + name) from None
        state = value.get('state', value.get('desktop'))
        info = value.get('lifetime') or value
        print(name, state, info.get('remainingUsers'), info.get('reason'), flush=True)
        require(not result.get('isError'), 'Stop: ' + name + ' not complete')
        return value

    def snapshot():
        return json.loads((data / 'host.json').read_bytes())

    try:
        require(tool(a, 'status')['state'] == 'Available', 'Blocked before launch')
        first = tool(a, 'ensure_ready')
        require(first['ready'] and first['usageId'], 'A not ready')
        original = snapshot()
        child = original['childSession']
        require(child > 0 and child != parent and original['parentSession'] == parent and not original['testing'], 'Unexpected child')

        def same_host(current):
            return all(current[k] == original[k] for k in ('launchId', 'pid', 'started', 'parentSession', 'agentPid', 'agentStarted', 'connection'))

        def verify(owner, expected):
            state = tool(owner, 'status')
            info = state['lifetime']
            require(state['ready'] and info['origin'] == 'Mcp' and info['remainingUsers'] == expected
                    and not info['managerOpen'] and info['reason'] == 'in_use', 'Unexpected ownership or protection')
            report, _ = doctor()
            require(report['state'] == 'Connected' and report['parentSession'] == parent and report['childSession'] == child,
                    'Child identity changed')
            require(same_host(snapshot()), 'Host generation changed')

        verify(a, 1)
        second = tool(b, 'ensure_ready')
        require(second['ready'] and second['usageId'] != first['usageId'], 'B did not get independent usage')
        verify(b, 2)
        ra = tool(a, 'finish_task', usageId=first['usageId'])
        require(ra['finished'] and ra['remainingUsers'] == 1 and ra['desktop'] == 'running', 'A affected B')
        verify(b, 1)
        rb = tool(b, 'finish_task', usageId=second['usageId'])
        require(rb['finished'] and rb['remainingUsers'] == 0, 'B not released')
        # Keep stdio open: EOF must not be necessary for normal completion.
        deadline = time.monotonic() + 40
        observed = None
        while time.monotonic() < deadline:
            current = snapshot()
            require(same_host(current), 'Host changed while waiting')
            phase = current['state']
            if phase != observed:
                print('Host:', phase, flush=True)
                observed = phase
            if phase == 'ended' and current['childSession'] == -1:
                report, flags = doctor()
                if report['parentSession'] == parent and clean(report, flags):
                    require(current.get('shutdownAttempt') == 1 and (current.get('usage') or {}).get('desktop') == 'ended',
                            'Final host snapshot is inconsistent')
                    require(tool(b, 'status')['state'] == 'Available', 'Shared service did not survive host exit')
                    print('PASS: same parent, child gone, host gone, no pending startup entries, shared service alive.')
                    return
            if (current.get('usage') or {}).get('desktop') == 'blocked':
                raise RuntimeError('Review required: ' + current['usage']['reason'])
            time.sleep(0.4)
        raise RuntimeError('End not verified; do not repeat')
    finally:
        client.stdin.close()
        client.wait(timeout=10)


if __name__ == '__main__':
    main()
