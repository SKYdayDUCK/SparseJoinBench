"""将本进程绑定到四个逻辑 CPU，再启动继承亲和性的命令。"""

import argparse
import os
import subprocess
import sys


if sys.platform == "win32":
    import ctypes

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.GetCurrentProcess.restype = ctypes.c_void_p
    kernel.GetProcessAffinityMask.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_size_t),
                                              ctypes.POINTER(ctypes.c_size_t)]
    kernel.SetProcessAffinityMask.argtypes = [ctypes.c_void_p, ctypes.c_size_t]


def current_cpus() -> list[int]:
    if sys.platform == "win32":
        mask, system = ctypes.c_size_t(), ctypes.c_size_t()
        if not kernel.GetProcessAffinityMask(kernel.GetCurrentProcess(), ctypes.byref(mask), ctypes.byref(system)):
            raise ctypes.WinError(ctypes.get_last_error())
        return [cpu for cpu in range(mask.value.bit_length()) if mask.value & (1 << cpu)]
    return sorted(os.sched_getaffinity(0))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cpus", required=True, help="四个逻辑 CPU 编号，例如 0,2,4,6")
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if len(args.command) < 2 or args.command[0] != "--":
        parser.error("请在 -- 后指定启动命令")
    try:
        cpus = sorted(map(int, args.cpus.split(",")))
    except ValueError:
        parser.error("--cpus 需要逗号分隔的整数")
    if len(cpus) != 4 or len(set(cpus)) != 4 or not set(cpus).issubset(current_cpus()):
        parser.error("--cpus 需要四个不同且当前可用的逻辑 CPU 编号")
    if sys.platform == "win32":
        if not kernel.SetProcessAffinityMask(kernel.GetCurrentProcess(), sum(1 << cpu for cpu in cpus)):
            raise ctypes.WinError(ctypes.get_last_error())
    else:
        os.sched_setaffinity(0, cpus)
    if current_cpus() != cpus:
        parser.error("实际 CPU 亲和性与请求不符")
    sys.exit(subprocess.call(args.command[1:]))


if __name__ == "__main__":
    main()
