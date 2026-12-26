import hashlib
import json
from pathlib import Path
import socket
import subprocess
import sys
import tempfile

root, fixtures = (Path(p).resolve() for p in sys.argv[1:])
apk = (fixtures / "v1.apk").read_bytes()
signer = json.loads((fixtures / "public-fixture.json").read_text())["signers"]["trusted"]
command = [root / "runtime/bin/java", "-XX:+DisableAttachMechanism", "-XX:+UseSerialGC",
           "-XX:-UsePerfData", "-XX:ActiveProcessorCount=2", "-Xmx256m", "-cp", ".:apksig.jar",
           "VerifyPackage", signer, "org.yomifold.synthetic.fixture", "1", "1.4.1"]


def check(extra=()):
    result = subprocess.run(command, cwd=root, env={"LANG": "C.UTF-8"}, input=apk,
                            capture_output=True, pass_fds=extra, timeout=20)
    if extra:
        assert result.returncode == 1 and not result.stdout, result
    else:
        assert result.returncode == 0 and result.stdout.decode() == hashlib.sha256(apk).hexdigest(), result


# Parent can create sockets and open files. An inherited capability must fail closed.
check()
with tempfile.TemporaryDirectory() as scratch, socket.socket() as listener:
    path = Path(scratch) / "server-secret"
    path.write_bytes(b"synthetic")
    listener.bind(("127.0.0.1", 0))
    listener.listen()
    with path.open("rb") as secret:
        check((secret.fileno(),))
    check((listener.fileno(),))
check()
print("Passed signed verification with filter probes and denied inherited file and socket controls.")
