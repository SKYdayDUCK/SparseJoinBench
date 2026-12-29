"""记录单个被测进程从启动到退出的墙钟时间、用户与内核 CPU 时间及峰值驻留内存。"""

import os
import subprocess
import sys
import tempfile
from time import perf_counter_ns


if sys.platform == "win32":
    import ctypes
    from ctypes import wintypes

    class ProcessMemoryCounters(ctypes.Structure):
        _fields_ = [
            ("cb", wintypes.DWORD),
            ("PageFaultCount", wintypes.DWORD),
            ("PeakWorkingSetSize", ctypes.c_size_t),
            ("WorkingSetSize", ctypes.c_size_t),
            ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
            ("QuotaPagedPoolUsage", ctypes.c_size_t),
            ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
            ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
            ("PagefileUsage", ctypes.c_size_t),
            ("PeakPagefileUsage", ctypes.c_size_t),
        ]

    get_times = ctypes.WinDLL("kernel32", use_last_error=True).GetProcessTimes
    get_times.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
    get_times.restype = wintypes.BOOL
    get_memory = ctypes.WinDLL("psapi", use_last_error=True).GetProcessMemoryInfo
    get_memory.argtypes = [wintypes.HANDLE, ctypes.POINTER(ProcessMemoryCounters), wintypes.DWORD]
    get_memory.restype = wintypes.BOOL

    def windows_metrics(handle):
        creation, exit_time, kernel, user = (wintypes.FILETIME() for _ in range(4))
        if not get_times(handle, ctypes.byref(creation), ctypes.byref(exit_time),
                         ctypes.byref(kernel), ctypes.byref(user)):
            raise ctypes.WinError(ctypes.get_last_error())
        counters = ProcessMemoryCounters()
        counters.cb = ctypes.sizeof(counters)
        if not get_memory(handle, ctypes.byref(counters), counters.cb):
            raise ctypes.WinError(ctypes.get_last_error())
        # FILETIME 单位为 100 纳秒。受系统计时粒度影响，短进程 CPU 时间可能为零。
        ticks = sum((t.dwHighDateTime << 32) | t.dwLowDateTime for t in (kernel, user))
        return ticks / 10_000, counters.PeakWorkingSetSize


def run(command, env) -> tuple[str, float, float, int]:
    """返回 UTF-8 标准输出、墙钟毫秒、CPU 总毫秒和峰值字节（Windows 工作集，Unix RSS）。"""
    if sys.platform not in ("win32", "linux", "darwin"):
        raise NotImplementedError(f"不支持采集该平台的进程指标：{sys.platform}")

    # wait4 必须亲自回收指定子进程。将输出写入文件，避免等待退出时管道写满。
    with tempfile.TemporaryFile() as output:
        start = perf_counter_ns()
        with subprocess.Popen(command, stdout=output, env=env) as process:
            if sys.platform == "win32":
                process.wait()
            else:
                _, status, usage = os.wait4(process.pid, 0)
                process.returncode = os.waitstatus_to_exitcode(status)
            wall_ms = (perf_counter_ns() - start) / 1_000_000
            output.seek(0)
            stdout = output.read().decode("utf-8")
            if process.returncode:
                raise subprocess.CalledProcessError(process.returncode, command, output=stdout)
            if sys.platform == "win32":
                # 进程退出后仍保留 Popen 持有的原始句柄，避免按 PID 重新打开进程。
                cpu_ms, peak_bytes = windows_metrics(process._handle)
            else:
                cpu_ms = (usage.ru_utime + usage.ru_stime) * 1000
                peak_bytes = usage.ru_maxrss * (1024 if sys.platform == "linux" else 1)
            return stdout, wall_ms, cpu_ms, peak_bytes
