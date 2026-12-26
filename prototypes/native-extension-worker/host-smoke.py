"""Run actual Yomifold development host through authenticated HTTP API, disposable data only."""
import argparse, contextlib, http.cookiejar, json, os, pathlib, socket, subprocess, tempfile, time, urllib.error, urllib.request
p=argparse.ArgumentParser();p.add_argument('--dotnet',type=pathlib.Path,required=True);p.add_argument('--server',type=pathlib.Path,required=True);p.add_argument('--fixture-root',type=pathlib.Path,required=True);p.add_argument('--out',type=pathlib.Path,required=True);a=p.parse_args();a.out.mkdir(parents=True,exist_ok=False)
path='/api/native-extension-probe/qualify';password='Synthetic native worker smoke only!'
class Client:
 def __init__(self,base):self.base=base;self.opener=urllib.request.build_opener(urllib.request.ProxyHandler({}),urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
 def request(self,path,status,method='GET',payload=None,csrf=None):
  headers={}
  if csrf:headers['X-CSRF-Token']=csrf
  if payload is not None:headers['Content-Type']='application/json'
  req=urllib.request.Request(self.base+path,data=json.dumps(payload).encode() if payload is not None else None,headers=headers,method=method)
  try:r=self.opener.open(req,timeout=120)
  except urllib.error.HTTPError as e:r=e
  with r:
   assert r.status==status,(path,r.status,status)
   return r.read()
 def csrf(self):return json.loads(self.request('/api/csrf',200))['token']
 def login(self):self.request('/api/session',204,'POST',{'password':password},self.csrf())
@contextlib.contextmanager
def host(name,mode,enabled,invalid_root=False):
 with socket.socket() as s:s.bind(('127.0.0.1',0));port=s.getsockname()[1]
 base=f'http://127.0.0.1:{port}'
 with tempfile.TemporaryDirectory(prefix='yomi-native-fixture-') as data,(a.out/(name+'.log')).open('wb') as log:
  env=dict(os.environ,ASPNETCORE_URLS=base,ASPNETCORE_ENVIRONMENT=mode,MANGA_ORGANIZER_DATA_DIR=data,MANGA_ORGANIZER_BOOTSTRAP_PASSWORD=password,YOMIFOLD_SYNTHETIC_NATIVE_PROBE_ENABLED=str(int(enabled)),YOMIFOLD_SYNTHETIC_NATIVE_PROBE_ROOT=str((a.fixture_root/'missing' if invalid_root else a.fixture_root).resolve()))
  proc=subprocess.Popen([str(a.dotnet.resolve()),str(a.server.resolve())],env=env,stdout=log,stderr=log)
  try:
   c=Client(base)
   for _ in range(120):
    if proc.poll() is not None:raise RuntimeError('host unexpectedly exited')
    try:c.request('/healthz',200);break
    except (OSError,urllib.error.URLError):time.sleep(.25)
   else:raise RuntimeError('host health timeout')
   yield c
  finally:
   proc.terminate()
   try:proc.wait(timeout=10)
   except subprocess.TimeoutExpired:proc.kill();proc.wait()
checks={}
for name,mode,enabled in [('default-disabled','Development',False),('production-disabled','Production',True)]:
 with host(name,mode,enabled) as c:
  c.login();c.request(path,404,'POST',csrf=c.csrf());checks[name]=True
with host('failure','Development',True,True) as c:
 c.login();c.request(path,503,'POST',csrf=c.csrf());c.request('/healthz',200);checks['failClosedMissingFixture']=True
with host('enabled','Development',True) as c:
 c.request(path,401,'POST');checks['unauthenticatedRejected']=True
 c.login();c.request(path,400,'POST');checks['missingCsrfRejected']=True
 localBefore=c.request('/api/library/roots',200)
 t=time.monotonic();result=json.loads(c.request(path,200,'POST',csrf=c.csrf()));checks['elapsedSeconds']=round(time.monotonic()-t,3)
 assert result['tests']['actualDexInstantiationAndBroker'] and result['isolation']['directSocketDenied']
 assert result['source']['sourceId']=='7200000000000000123' and result['chapters']['chapters'][0]['number']=='12.5'
 assert c.request('/api/library/roots',200)==localBefore;checks['localDirectoryListingUnchanged']=True
 checks['qualifiedThroughRealHost']=True;checks['workerResult']=result
(a.out/'host-result.json').write_text(json.dumps(checks,indent=2));print(json.dumps(checks,indent=2))
