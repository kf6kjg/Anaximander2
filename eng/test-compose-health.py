#!/usr/bin/env python3
"""Exercise the image's inherited probe and Compose service_healthy gate.

A controlled local HTTP endpoint stands in for readiness; real application
initialization/drain semantics are separately exercised by HTTP/process tests.
Only this fixture's uniquely named Compose project is started/removed.
"""
import argparse,json,subprocess,tempfile,threading,time,uuid
from http.server import BaseHTTPRequestHandler,ThreadingHTTPServer
from pathlib import Path

p=argparse.ArgumentParser();p.add_argument('--image',required=True);a=p.parse_args()
state={'ready':False}
class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200 if state['ready'] else 503);self.end_headers()
    def log_message(self,*args):pass
server=ThreadingHTTPServer(('127.0.0.1',0),Handler)
thread=threading.Thread(target=server.serve_forever,daemon=True);thread.start()
try:
    with tempfile.TemporaryDirectory(prefix='anax-compose-health-') as tmp:
        project='anax-health-'+uuid.uuid4().hex[:12];file=Path(tmp)/'compose.json'
        # No custom health command: inherit the Dockerfile's exec-form HEALTHCHECK.
        service={'image':a.image,'entrypoint':['sleep','infinity'],'network_mode':'host','read_only':True,
            'environment':{'ANAX_HEALTHCHECK_URL':f'http://127.0.0.1:{server.server_port}/health/ready'},
            'healthcheck':{'interval':'1s','timeout':'5s','start_period':'20s','retries':1}}
        file.write_text(json.dumps({'services':{'anax':service,'consumer':{
            'image':a.image,'entrypoint':['sleep','infinity'],'read_only':True,
            'healthcheck':{'disable':True},'depends_on':{'anax':{'condition':'service_healthy'}}}}}))
        command=['docker','compose','-p',project,'-f',str(file)]
        def run(*args):return subprocess.check_output([*command,*args],text=True,timeout=40).strip()
        def health():
            container=run('ps','-q','anax')
            return json.loads(subprocess.check_output(['docker','inspect','--format','{{json .State.Health}}',container],text=True,timeout=10))
        def until(predicate):
            deadline=time.monotonic()+25
            while not predicate():
                if time.monotonic()>deadline:raise RuntimeError('Health transition timeout: '+str(health()))
                time.sleep(.2)
        try:
            run('up','-d','anax')
            until(lambda: bool(health().get('Log')))
            initial=health();assert initial['Status']=='starting' and initial['Log'][-1]['ExitCode']==1,initial
            state['ready']=True
            run('up','-d','--wait')
            assert health()['Status']=='healthy'
            assert run('ps','-q','consumer'),'Compose did not start the healthy-dependent consumer'
            state['ready']=False;until(lambda: health()['Status']=='unhealthy')
            state['ready']=True;until(lambda: health()['Status']=='healthy')
            print('Compose: starting -> healthy, service_healthy dependent starts, unhealthy -> healthy recovery passed.')
        finally:run('down','--remove-orphans','--timeout','1')
finally:server.shutdown();server.server_close();thread.join()
