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
sys.path.insert(0, str(check.parent))
from catalogue_manifest import compile_reviews
reviews = []


def route(host, path, language=False, sparse=False):
    return dict(host=host, path=path, includeLanguage=language, omitDefaults=sparse)


for profile, entry, inventory in zip(records, ['Direct', 'Collection'], [['Direct'], ['Collection', 'Shelf']], strict=True):
    package = 'org.yomifold.' + entry.lower()
    if profile['entry'] != entry or profile['package'] != package or profile['inventory'] != inventory:
        raise ValueError('Unexpected profile')
    if not all(re.fullmatch('[0-9a-f]{64}', profile[k]) for k in ['sha', 'signer', 'dex']):
        raise ValueError('Malformed digest')
    if profile['dex'] != {
        'Direct': 'dc3a9dcdd9523319ba5af7b025bd58adc63407b3c4e9547196cb583523d4dbd7',
        'Collection': '2c2ef132696f505ee6076f9651ef8ad698cdf5866ba64a1f79bb5c8c14e1cf8b'
    }[entry]:
        raise ValueError('Unreviewed test DEX')
    apk = inputs/(entry+'.apk')
    if apk.stat().st_size > 512 * 1024 or hashlib.sha256(apk.read_bytes()).hexdigest() != profile['sha']:
        raise ValueError('Fixture changed')
    names = sorted(package.replace('.','/')+'/'+x for x in inventory)
    operations = (dict(popular=route("catalogue.example.org", "/popular"), latest=None,
                       search=route("catalogue.example.org", "/search")) if entry == "Direct" else
                  dict(popular=None, latest=route("harbor.example.org", "/catalog/latest", True),
                       search=route("harbor.example.org", "/catalog/search", True, True)))
    reviews.append(dict(profile, entry=package+'.'+entry, inventory=names, code=1, version="1.6.1",
                        library="1.6", operations=operations, filters=True))
payload, generated = compile_reviews(reviews)
pins = ['final class ProfilePins { static String[] require(String sha) {']
for digest, dex in [
    ('9b4db1d74811a61dc3a1e6051eec9123205793d99dbf1e6971edb5152c1006b7', '75619cce1961265bbe35e8a00cebc57c2ee336105599f66140959d9f5d22d5cb'),
    ('477762ecb7579319e6fb93725d36818b54e391779ddb677364fb90fbd48cd46b', 'f0f2918aedf12c6151744530d7d3578a3544978e41706bf5662b21ea3bdab7d2')]:
    pins.append('if (sha.equals("'+digest+'")) return new String[]{"'+dex+'","keiyoushi.source.Generated","89","783a0a0c920acf536c39f4489fdc45ec797f4ad69676e9a6cd6c6e53f517e0d5"};')
pins.append('throw new SecurityException(); }}')
source = inputs/'ProfilePins.java'
shutil.copytree(base,output)
# The stock batch fixture is test-only. Direct and factory use the release compiler.
(output/'catalogues.json').write_bytes(payload)
compiled = generated.decode().replace('final class FactoryInventory {',
    'final class FactoryInventory { static final Class<?> PINS = ProfilePins.class;').replace(
    'throw new SecurityException("No reviewed catalogue for this digest");', 'return ProfilePins.require(sha);')
source.write_text(compiled + '\n'.join(pins))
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
