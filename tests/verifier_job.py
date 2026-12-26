"""Run the synthetic suite inside a Windows job. This limits resources, not access."""
import ctypes as c
from ctypes import wintypes as w
from pathlib import Path
import runpy


class Basic(c.Structure):
    _fields_ = [("processTime", c.c_longlong), ("jobTime", c.c_longlong), ("flags", w.DWORD),
                ("minimum", c.c_size_t), ("maximum", c.c_size_t), ("active", w.DWORD),
                ("affinity", c.c_size_t), ("priority", w.DWORD), ("scheduling", w.DWORD)]


class Extended(c.Structure):
    _fields_ = [("basic", Basic), ("io", c.c_ulonglong * 6), ("processMemory", c.c_size_t),
                ("jobMemory", c.c_size_t), ("peakProcess", c.c_size_t), ("peakJob", c.c_size_t)]


kernel = c.WinDLL("kernel32", use_last_error=True)


def api(name, result, *args):
    fn = getattr(kernel, name)
    fn.argtypes = args
    fn.restype = result
    return fn


def check(value):
    if not value:
        raise c.WinError(c.get_last_error())
    return value


job = check(api("CreateJobObjectW", w.HANDLE, c.c_void_p, w.LPCWSTR)(None, None))
limits = Extended()
# ACTIVE_PROCESS | PROCESS_MEMORY | JOB_MEMORY | KILL_ON_JOB_CLOSE
limits.basic.flags = 0x8 | 0x100 | 0x200 | 0x2000
limits.basic.active = 10
limits.processMemory = 512 * 1024**2
limits.jobMemory = 768 * 1024**2
set_info = api("SetInformationJobObject", w.BOOL, w.HANDLE, c.c_int, c.c_void_p, w.DWORD)
check(set_info(job, 9, c.byref(limits), c.sizeof(limits)))
current = api("GetCurrentProcess", w.HANDLE)()
check(api("AssignProcessToJobObject", w.BOOL, w.HANDLE, w.HANDLE)(job, current))
# Non-inheritable job handle lives until the test process exits. Its children
# inherit membership and cannot request breakaway under these limits.
try:
    runpy.run_path(str(Path(__file__).with_name("native_extension_repository_smoke.py")), run_name="__main__")
finally:
    query = api("QueryInformationJobObject", w.BOOL, w.HANDLE, c.c_int, c.c_void_p, w.DWORD, c.c_void_p)
    check(query(job, 9, c.byref(limits), c.sizeof(limits), None))
    print("Peak job commit bytes", limits.peakJob, "peak process commit bytes", limits.peakProcess, flush=True)
