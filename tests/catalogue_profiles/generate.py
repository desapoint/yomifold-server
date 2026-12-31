"""Build only the reviewed fixture sources. Do not accept external APKs or signing keys."""
import hashlib
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import tempfile
import zipfile

tools, android, cache, out = [Path(x).resolve() for x in sys.argv[1:]]
here = Path(__file__).resolve().parent
out.mkdir(exist_ok=True)
records = []

def run(*args):
    subprocess.run(args, check=True, timeout=90)

sys.path.insert(0, str(here.parents[1]/'prototypes/native-extension-worker'))
import source_api

cache.mkdir(exist_ok=True)
deps = source_api.http_inputs(cache, {**source_api.HTTP, **source_api.WORKER})
api = cache/'profile-api'
api.mkdir(exist_ok=True)
names = ['Source', 'CatalogueSource', 'SourceFactory', 'Filter', 'FilterList', 'SManga', 'MangasPage', 'UpdateStrategy']
run('javac', '--release', '8', '-proc:none', '-g:none', '-cp', os.pathsep.join(map(str, deps)), '-d', api,
    *(source_api.HERE/'abi'/(name+'.java') for name in names))

for entry, inventory in [('Direct', ['Direct']), ('Collection', ['Collection', 'Shelf'])]:
    package = 'org.yomifold.' + entry.lower()
    with tempfile.TemporaryDirectory(dir=out) as tmp:
        root = Path(tmp)
        classes = root / 'classes'
        classes.mkdir()
        run('javac', '--release', '8', '-proc:none', '-g:none', '-cp',
            os.pathsep.join(map(str, (api, *deps))), '-d', classes, here/(entry+'.java'))
        run(tools/'d8', '--min-api', '26', '--lib', android, '--output', root, *sorted(classes.rglob('*.class')))
        manifest = root/'AndroidManifest.xml'
        manifest.write_text(f'''<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="{package}" android:versionName="1.6.1" android:versionCode="1">
<uses-feature android:name="tachiyomi.extension"/><application android:label="Offline catalogue">
<meta-data android:name="tachiyomi.extension.class" android:value=".{entry}"/></application></manifest>''')
        unsigned = root/'unsigned.apk'
        run(tools/'aapt2','link','--manifest',manifest,'--min-sdk-version','26','--target-sdk-version','36','-I',android,'-o',unsigned)
        with zipfile.ZipFile(unsigned,'a') as apk:
            if entry == 'Collection':
                # Resource-heavy APK, unchanged reviewed code inventory.
                apk.writestr('assets/padding.bin', bytes(480 * 1024))
            apk.write(root/'classes.dex','classes.dex')
        run(tools/'zipalign','4',unsigned,root/'aligned.apk')
        password = secrets.token_hex(16)
        key = root/'key.p12'
        run('keytool','-genkeypair','-alias','test','-keystore',key,'-storepass',password,'-keyalg','RSA','-dname','CN=Disposable')
        run('keytool','-exportcert','-alias','test','-keystore',key,'-storepass',password,'-file',root/'cert')
        signed = out/(entry+'.apk')
        run(tools/'apksigner','sign','--ks',key,'--ks-pass','pass:'+password,'--out',signed,root/'aligned.apk')
        run(tools/'apksigner','verify',signed)
        def digest(path):
            return hashlib.sha256(path.read_bytes()).hexdigest()
        records.append(dict(package=package, entry=entry, signer=digest(root/'cert'), sha=digest(signed),
                            size=signed.stat().st_size, dex=digest(root/'classes.dex'), inventory=inventory))
(out/'profiles.json').write_text(json.dumps(records))
