import hashlib
import json
from pathlib import Path
import socket
import resource
import time
import subprocess
import sys
import tempfile

image = sys.argv[2] if sys.argv[1] == "--image" else None
root = Path("/app/apk-verifier") if image else Path(sys.argv[1]).resolve()
fixtures = Path(sys.argv[-1]).resolve()
apk = (fixtures / "v1.apk").read_bytes()
signer = json.loads((fixtures / "public-fixture.json").read_text())["signers"]["trusted"]
command = [root / "runtime/bin/java", "-XX:+DisableAttachMechanism", "-XX:+UseSerialGC",
           "-XX:-UsePerfData", "-XX:ActiveProcessorCount=2", "-Xmx256m", "-XX:MaxMetaspaceSize=64m",
           "-Xshare:off", "-XX:ReservedCodeCacheSize=32m", "-XX:CompressedClassSpaceSize=32m",
           "-Xss512k", "-XX:+ExitOnOutOfMemoryError", "-XX:-CreateCoredumpOnCrash", "-cp", ".:apksig.jar",
           "VerifyPackage", signer, "org.yomifold.synthetic.fixture", "1", "1.4.1"]


environment = {"LANG": "C.UTF-8", "MALLOC_ARENA_MAX": "1"}


if image:
    # Keep the image's own USER and default seccomp policy. No host mounts.
    base = ["docker", "run", "--rm", "-i", "--network", "none", "--read-only",
            "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--memory", "768m", "--pids-limit", "160", "--workdir", str(root),
            "--env", "MALLOC_ARENA_MAX=1", "--entrypoint", str(command[0]), image]
    for data in (apk, apk[:100]):
        result = subprocess.run(base + command[1:], input=data, capture_output=True, timeout=45)
        if data == apk:
            assert result.returncode == 0 and result.stdout.decode() == hashlib.sha256(apk).hexdigest(), result
        else:
            assert result.returncode == 1 and not result.stdout, result
    print("Image accepted the signed fixture and rejected a truncated APK.")
    sys.exit(0)


def check_dynamic_fixture():
    # Run only in the separate test copy. The production stage has no probe classes.
    import select
    with tempfile.TemporaryDirectory() as folder, socket.socket() as listener:
        secret = Path(folder) / "server-private"
        secret.write_text("synthetic")
        listener.bind(("127.0.0.1", 0))
        listener.listen()
        listener.settimeout(2)
        probe = command[:command.index("VerifyPackage")] + [
            "WindowsProbe", str(secret), str(listener.getsockname()[1])]
        for mode, expected in [("control", b"read=true,write=true,connect=true"),
                               ("linux-isolated", b"read=false,write=false,connect=false")]:
            result = subprocess.run(probe + [mode], cwd=root, env=environment,
                                    input=b"", capture_output=True, timeout=25)
            assert result.returncode == 0 and result.stdout == expected, (mode, result)
            if mode == "control":
                listener.accept()[0].close()
            else:
                assert not select.select([listener], [], [], 0)[0]
            assert secret.read_text() == "synthetic"
    print("Dynamically loaded fixture denied server file and loopback access.")


if "--probe" in sys.argv:
    check_dynamic_fixture()
    sys.exit(0)


def check_limits():
    # Keep stdin empty until the child has applied all limits.
    with subprocess.Popen(command, cwd=root, env=environment, stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE) as child:
        try:
            deadline = time.monotonic() + 15
            while True:
                assert child.poll() is None and time.monotonic() < deadline
                status = Path(f"/proc/{child.pid}/status").read_text()
                filters = int(status.split("Seccomp_filters:")[1].split()[0])
                parent = int(Path("/proc/self/status").read_text().split("Seccomp_filters:")[1].split()[0])
                if filters > parent:
                    break
                time.sleep(.05)
            for kind, maximum in [(resource.RLIMIT_AS, 512 * 1024**2), (resource.RLIMIT_CPU, 20),
                                  (resource.RLIMIT_CORE, 0)]:
                soft, hard = resource.prlimit(child.pid, kind)
                assert 0 <= soft <= hard <= maximum, (kind, soft, hard)
            output, errors = child.communicate(apk, timeout=20)
            assert child.returncode == 0 and output.decode() == hashlib.sha256(apk).hexdigest(), errors
        finally:
            if child.poll() is None:
                child.kill()
    print("Verified child address space, CPU and core limits before APK input.")


def check(extra=()):
    result = subprocess.run(command, cwd=root, env=environment, input=apk,
                            capture_output=True, pass_fds=extra, timeout=20)
    if extra:
        assert result.returncode == 1 and not result.stdout, result
    else:
        assert result.returncode == 0 and result.stdout.decode() == hashlib.sha256(apk).hexdigest(), result


check_limits()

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
