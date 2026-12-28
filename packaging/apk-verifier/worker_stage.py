"""Assemble only the pinned classes used by the isolated source profile."""
import json
from pathlib import Path
import shutil
import sys
import tempfile
import zipfile

HERE = Path(__file__).resolve().parent
WORK = HERE.parents[1] / "prototypes/native-extension-worker"
sys.path.insert(0, str(WORK))
import build_converter
import source_api
import stock_probe


def stage_worker(jdk, stage):
    javac = (jdk / "bin" / ("javac.exe" if sys.platform == "win32" else "javac")).resolve()
    lock = HERE / "worker-maven.json"
    extra = json.loads(lock.read_bytes())
    inputs = {**source_api.WORKER, **extra}
    with tempfile.TemporaryDirectory(dir=stage.parent) as work:
        cache = Path(work)
        build_converter.build(javac, cache, cache / "build")
        shutil.copyfile(cache / "build/converter.jar", stage / "converter.jar")
        source_api.http_inputs(cache, {**source_api.HTTP, **inputs})
        for coord in (*source_api.HTTP, *source_api.WORKER):
            name = coord.split("/")[-1] + ".jar"
            shutil.copyfile(cache / name, stage / ("kotlin.jar" if "kotlin-stdlib" in name else name))
        pins = {key.split("/")[-1]+".jar": value[0] for key, value in extra.items()}
        stock_probe.prepare(stage, cache, javac, pins)
        for coord in source_api.HTTP:
            (stage / (coord.split("/")[-1] + ".jar")).unlink()
        legal = stage / "worker-legal"
        legal.mkdir()
        shutil.copyfile(HERE / "WORKER-NOTICE.txt", legal / "NOTICE.txt")
        shutil.copyfile(cache / "build/ASM-LICENSE.txt", legal / "ASM-LICENSE.txt")
        shutil.copyfile(WORK / "CONVERTER-NOTICE.txt", legal / "CONVERTER-NOTICE.txt")
        shutil.copyfile(cache / "build/converter-sources.zip", legal / "converter-sources.zip")
        with zipfile.ZipFile(legal / "sources.zip", "x") as kit:
            for file in [lock, Path(__file__), WORK / "source_api.py", WORK / "stock_probe.py",
                         WORK / "StockProbe.java", WORK / "StockConversion.java"]:
                kit.writestr(zipfile.ZipInfo(file.name), file.read_bytes())
            for file in sorted((WORK / "abi").glob("*.java")):
                if file.name != "SyntheticSource.java":
                    kit.writestr(zipfile.ZipInfo("abi/" + file.name), file.read_bytes())
            for coord in sorted(inputs):
                base = coord.split("/")[-1]
                for suffix in ("-sources.jar", ".pom"):
                    kit.writestr(zipfile.ZipInfo(base + suffix), (cache / (base + suffix)).read_bytes())
                dest = stage / ("kotlin.jar" if "kotlin-stdlib" in base else base + ".jar")
                # Exclude resources (notably public suffix data) and upstream socket client.
                with zipfile.ZipFile(cache / (base + ".jar")) as jar, zipfile.ZipFile(dest, "w") as out:
                    if base.startswith("jsoup-"):
                        (legal / "jsoup-LICENSE.txt").write_bytes(jar.read("META-INF/jsoup/LICENSE"))
                    for name in sorted(jar.namelist()):
                        if name.startswith(("okhttp3/OkHttpClient$", "okhttp3/OkHttpClient.class")):
                            continue
                        if name.endswith(".class") and name.startswith(("org/jsoup/", "kotlinx/coroutines/",
                                "kotlin/", "kotlinx/serialization/", "okhttp3/", "okio/")):
                            out.writestr(zipfile.ZipInfo(name), jar.read(name), compress_type=zipfile.ZIP_DEFLATED)
