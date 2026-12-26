"""Linux-only feasibility fixture. Fail closed; not a production APK installer."""
import argparse, base64, ctypes, errno, hashlib, http.server, json, os, pathlib, queue, re, resource, shutil, struct, subprocess, tempfile, threading, time, urllib.request, zipfile, zlib
from urllib.parse import urlsplit
p=argparse.ArgumentParser();p.add_argument('--upstream',type=pathlib.Path,required=True);p.add_argument('--worker',type=pathlib.Path,required=True);p.add_argument('--apks',type=pathlib.Path,required=True);p.add_argument('--tools',type=pathlib.Path,required=True);p.add_argument('--out',type=pathlib.Path,required=True);a=p.parse_args();out=a.out.resolve();out.mkdir(parents=True,exist_ok=False)
fixture_class='org.mangaorganizer.audit.fixture.SyntheticSource';owner_signer=(a.apks/'trusted-certificate.sha256').read_text().strip();result={'scope':'Synthetic fixture only; pinned upstream fat JAR as API/converter dependency, NOT launched application', 'tests':{}}
def digest(b):return hashlib.sha256(b).hexdigest()
def output(*cmd):return subprocess.check_output([str(x) for x in cmd],stderr=subprocess.STDOUT,text=True,timeout=30)
def verify_apk(apk):
 if apk.stat().st_size>5*1024*1024:raise ValueError('size')
 before=digest(apk.read_bytes())
 try:verified=output(a.tools/'apksigner','verify','--verbose','--print-certs',apk)
 except subprocess.CalledProcessError as e:raise ValueError('invalid APK signature') from e
 signers=re.findall(r'Signer #\d+ certificate SHA-256 digest: ([0-9a-f]{64})',verified)
 if signers!=[owner_signer] or 'Verified using v2 scheme (APK Signature Scheme v2): true' not in verified:raise ValueError('untrusted signer or unsupported signature')
 badging=output(a.tools/'aapt2','dump','badging',apk);manifest=output(a.tools/'aapt2','dump','xmltree',apk,'--file','AndroidManifest.xml')
 if not all(x in badging for x in ("package: name='org.mangaorganizer.audit.fixture' versionCode='1' versionName='1.4.1'", "uses-feature: name='tachiyomi.extension'")):raise ValueError('unexpected identity/version')
 if '="tachiyomi.extension.class"' not in manifest or '=".SyntheticSource"' not in manifest:raise ValueError('unexpected entry class')
 with zipfile.ZipFile(apk) as z:
  names=z.namelist(); assert len(names)==len(set(names));assert 'classes.dex' in names and z.getinfo('classes.dex').file_size<1024*1024
  if any(n not in ('AndroidManifest.xml','classes.dex','resources.arsc','META-INF/FIXTURE.SF','META-INF/FIXTURE.RSA','META-INF/MANIFEST.MF') for n in names):raise ValueError('unexpected fixture APK entries')
 if digest(apk.read_bytes())!=before:raise ValueError('artifact changed')
 return {'sha256':before,'signer':signers[0],'version':'1.4.1','class':fixture_class,'verifiedV2':True}
for name in ('other','tampered','unsigned'):
 try:verify_apk(a.apks/(name+'.apk'))
 except ValueError as e:result['tests'][name+'RejectedBeforeDex']=str(e)
 else:raise AssertionError(name+' accepted')
result['apk']=verify_apk(a.apks/'trusted.apk');result['tests']['signatureAndIdentity']=True
# Copy into staging readable by only the worker's private mount namespace; the
# trust/hash is checked again on the copied bytes before executing.
trusted=out/'trusted.apk';shutil.copyfile(a.apks/'trusted.apk',trusted);trusted.chmod(0o400);assert verify_apk(trusted)==result['apk']
# Export a restrictive seccomp BPF program. No network sockets/connect, no
# io_uring bypass, no namespace/mount/ptrace escape operations. bwrap applies
# this after setup. Fails closed if any requested rule cannot be installed.
lib=ctypes.CDLL('libseccomp.so.2');lib.seccomp_init.restype=ctypes.c_void_p;lib.seccomp_syscall_resolve_name.argtypes=[ctypes.c_char_p];lib.seccomp_syscall_resolve_name.restype=ctypes.c_int;lib.seccomp_rule_add.argtypes=[ctypes.c_void_p,ctypes.c_uint32,ctypes.c_int,ctypes.c_uint];lib.seccomp_export_bpf.argtypes=[ctypes.c_void_p,ctypes.c_int];lib.seccomp_release.argtypes=[ctypes.c_void_p]
ctx=lib.seccomp_init(0x7fff0000);assert ctx
for name in ['socket','connect','bind','listen','accept','accept4','io_uring_setup','unshare','setns','mount','umount2','pivot_root','ptrace','process_vm_readv','process_vm_writev']:
 num=lib.seccomp_syscall_resolve_name(name.encode());assert num>=0,name;assert lib.seccomp_rule_add(ctx,0x00050000|errno.EPERM,num,0)==0,name
with (out/'seccomp.bpf').open('wb') as fp:assert lib.seccomp_export_bpf(ctx,fp.fileno())==0
lib.seccomp_release(ctx)
# Actual synthetic HTTP loopback origin; supervisor brokers exact fixed GETs.
def chunk(k,d):return struct.pack('>I',len(d))+k+d+struct.pack('>I',zlib.crc32(k+d))
png=b'\x89PNG\r\n\x1a\n'+chunk(b'IHDR',struct.pack('>IIBBBBB',2,2,8,2,0,0,0))+chunk(b'IDAT',zlib.compress(b'\0\x20\x80\xf0\x20\x80\xf0'*2))+chunk(b'IEND',b'')
allowed={'/fixture.html':(b'fixture','text/plain'),'/chapter.html':(b'chapter','text/plain'),'/001.png':(png,'image/png')};hits=[]
class Fixture(http.server.BaseHTTPRequestHandler):
 def do_GET(self):
  if self.path not in allowed:self.send_error(404);return
  body,ctype=allowed[self.path];hits.append(self.path);self.send_response(200);self.send_header('Content-Type',ctype);self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)
 def log_message(self,*args):pass
class NoRedirect(urllib.request.HTTPRedirectHandler):
 def redirect_request(self,*args,**kwargs):raise ValueError('redirect disallowed')
opener=urllib.request.build_opener(urllib.request.ProxyHandler({}),NoRedirect())
def fetch(method,url):
 parsed=urlsplit(url)
 if method!='GET' or parsed.scheme!='http' or parsed.netloc!='127.0.0.1:14569' or parsed.path not in allowed or parsed.query or parsed.fragment:raise ValueError('broker destination denied')
 with opener.open(url,timeout=3) as response:
  data=response.read(131073);assert len(data)<=131072;assert response.status==200;return data,response.headers.get_content_type()
try:fetch('GET','http://127.0.0.1:14569/unapproved')
except ValueError:result['tests']['brokerUnknownPathRejected']=True
else:raise AssertionError('unknown path accepted')
try:fetch('GET','http://example.invalid:14569/fixture.html')
except ValueError:result['tests']['brokerOtherOriginRejected']=True
else:raise AssertionError('other origin accepted')
server=http.server.ThreadingHTTPServer(('127.0.0.1',14569),Fixture);threading.Thread(target=server.serve_forever,daemon=True).start()
# Outside marker, not mounted. The worker also invokes actual Socket.connect;
# its socket syscall is blocked; the broker performs the only allowed HTTP.
marker=a.upstream.resolve().parent/'host-secret-marker';marker.write_text('synthetic secret outside worker namespace')
for file,dig in ((a.upstream,'dd05d523cc785b7acf90c9feac0bc84c53d5fb3af5ab2a33653646e2076e5217'),):assert digest(file.read_bytes())==dig

def limits():
 resource.setrlimit(resource.RLIMIT_CPU,(30,30));resource.setrlimit(resource.RLIMIT_AS,(4*1024**3,4*1024**3));resource.setrlimit(resource.RLIMIT_NOFILE,(128,128));resource.setrlimit(resource.RLIMIT_FSIZE,(16*1024**2,16*1024**2))
with (out/'seccomp.bpf').open('rb') as filter_fd,(out/'worker.stderr.log').open('wb') as stderr:
 cmd=['bwrap','--unshare-user','--unshare-pid','--unshare-ipc','--unshare-uts','--die-with-parent','--new-session','--clearenv','--cap-drop','ALL','--ro-bind','/usr','/usr','--ro-bind','/lib','/lib','--ro-bind','/lib64','/lib64','--ro-bind','/etc/java-21-openjdk','/etc/java-21-openjdk','--proc','/proc','--dev','/dev','--tmpfs','/tmp','--tmpfs','/work','--dir','/input','--ro-bind',str(a.upstream.resolve()),'/input/upstream.jar','--ro-bind',str(a.worker.resolve()),'/input/worker.jar','--ro-bind',str(trusted),'/input/fixture.apk','--setenv','HOME','/work','--setenv','TMPDIR','/tmp','--setenv','LANG','C.UTF-8','--chdir','/work','--seccomp',str(filter_fd.fileno()),'/usr/lib/jvm/java-21-openjdk-amd64/bin/java','-Xmx128m','-Xss256k','-XX:MaxMetaspaceSize=128m','-XX:ReservedCodeCacheSize=64m','-XX:CompressedClassSpaceSize=64m','-XX:ActiveProcessorCount=2','-Djava.io.tmpdir=/tmp','-cp','/input/worker.jar:/input/upstream.jar','org.yomifold.probe.WorkerKt','/input/fixture.apk',fixture_class,str(marker)]
 worker=subprocess.Popen(cmd,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=stderr,pass_fds=(filter_fd.fileno(),),preexec_fn=limits);q=queue.Queue()
 def read():
  while True:
   line=worker.stdout.readline(262145);q.put(line)
   if not line or len(line)>262144:return
 threading.Thread(target=read,daemon=True).start()
 def send(x):worker.stdin.write(json.dumps(x).encode()+b'\n');worker.stdin.flush()
 def recv():
  deadline=time.monotonic()+20
  while True:
   line=q.get(timeout=max(.001,deadline-time.monotonic()));assert line and len(line)<=262144,'closed/oversized worker response';obj=json.loads(line)
   if obj.get('type')=='http':
    body,ctype=fetch(obj['method'],obj['url']);send({'type':'http-result','status':200,'contentType':ctype,'body':base64.b64encode(body).decode()})
   else:return obj
 try:
  ready=recv();assert ready=={'type':'ready','sourceId':'7200000000000000123','name':'Yomifold Synthetic APK','language':'en'};result['source']=ready
  def op(name,**kwargs):send({'op':name,**kwargs});r=recv();assert r.get('type')=='result';return r
  isolation=op('probe-isolation');assert isolation['secretUnreadable'] and isolation['hostPathUnreadable'] and isolation['directSocketDenied'];result['isolation']=isolation
  search=op('search',query='Synthetic');assert search['manga']==[{'id':'/fixture.html','title':'Synthetic Audit Work'}];result['search']=search
  details=op('details',mangaId='/fixture.html');assert details['author']=='Fixture Author' and details['artist']=='Fixture Artist' and details['description']=='Synthetic fixture only';result['details']=details
  chapters=op('chapters',mangaId='/fixture.html');assert chapters['chapters']==[{'id':'/chapter.html','name':'Chapter 12.5','number':'12.5','scanlator':'Synthetic fixture'}];result['chapters']=chapters
  pages=op('pages',chapterId='/chapter.html');assert pages['pages']==[{'index':0,'imageUrl':'http://127.0.0.1:14569/001.png'}];result['pages']=pages
  received,_=fetch('GET',pages['pages'][0]['imageUrl']);assert received==png;result['pageHash']=digest(received);assert op('stop')['stopped'];assert worker.wait(timeout=5)==0
  result['tests']['actualDexInstantiationAndBroker']=True;assert hits==['/fixture.html','/fixture.html','/fixture.html','/chapter.html','/001.png'],hits;result['fixtureRequests']=hits
 finally:
  if worker.poll() is None:worker.kill();worker.wait()
  server.shutdown();server.server_close();marker.unlink(missing_ok=True);(out/'result.json').write_text(json.dumps(result,indent=2));print(json.dumps(result,indent=2))
