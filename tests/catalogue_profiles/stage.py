"""Make a non-release copy of a verified worker, compiled for locally generated APKs."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import zipfile

here = Path(__file__).resolve().parent
base, inputs, output = map(Path, sys.argv[1:])
check = here.parents[1] / 'packaging/apk-verifier/check_stage.py'
subprocess.run([sys.executable, check, base], check=True)
records = json.loads((inputs/'profiles.json').read_text())
pins = ['final class FactoryInventory { static final Class<?> PINS = ProfilePins.class; static String[] require(String sha) { return ProfilePins.require(sha); }}',
        'final class ProfilePins { static String[] require(String sha) {']
for profile, entry, inventory in zip(records, ['Direct', 'Collection'], [['Direct'], ['Collection', 'Shelf']], strict=True):
    package = 'org.yomifold.' + entry.lower()
    if profile['entry'] != entry or profile['package'] != package or profile['inventory'] != inventory:
        raise ValueError('Unexpected profile')
    if not all(re.fullmatch('[0-9a-f]{64}', profile[k]) for k in ['sha', 'signer', 'dex']):
        raise ValueError('Malformed digest')
    if profile['dex'] != {
        'Direct': 'c81f11984be0e0a3a6ef8d39a0221134d2ed600b3aaf91eb30aa566955895d2a',
        'Collection': '6088249d3257319cf11800becf63afc28ab8ed8ae094f8f196c5fe0e6ab03292'
    }[entry]:
        raise ValueError('Unreviewed test DEX')
    apk = inputs/(entry+'.apk')
    if apk.stat().st_size > 512 * 1024 or hashlib.sha256(apk.read_bytes()).hexdigest() != profile['sha']:
        raise ValueError('Fixture changed')
    args = [profile['dex'], package+'.'+entry] + [package.replace('.','/')+'/'+x for x in inventory]
    pins.append('if (sha.equals("'+profile['sha']+'")) return new String[]{'+','.join(map(json.dumps,args))+'};')
pins.append('throw new SecurityException(); }}')
source = inputs/'ProfilePins.java'
shutil.copytree(base,output)
# Only the deny-all inventory is substituted. Load both classes before isolation.
source.write_text('\n'.join(pins))
subprocess.run([Path(os.environ['JAVA_HOME'])/'bin/javac','--release','21','-proc:none',
                '-cp', output,'-d',output,source],check=True)
if (base/'FactoryCatalogue.class').read_bytes() != (output/'FactoryCatalogue.class').read_bytes():
    raise ValueError('Release catalogue loader changed')
with zipfile.ZipFile(output/'worker-legal/sources.zip','a') as kit:
    kit.write(source,'offline/'+source.name)
with (output/'files.sha256').open('w',newline='\n') as manifest:
    for file in sorted(output.rglob('*')):
        if file.is_file() and file.name != 'files.sha256':
            print(hashlib.sha256(file.read_bytes()).hexdigest(),file.relative_to(output).as_posix(),file=manifest)
subprocess.run([sys.executable,check,output],check=True)
