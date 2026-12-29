package main

import (
	"log"
	"syscall"
	"unsafe"
)

var (
	kernel32  = syscall.MustLoadDLL("kernel32.dll")
	counter   = kernel32.MustFindProc("QueryPerformanceCounter")
	frequency = readCounter(kernel32.MustFindProc("QueryPerformanceFrequency"))
)

func readCounter(proc *syscall.Proc) int64 {
	var value int64
	ok, _, err := proc.Call(uintptr(unsafe.Pointer(&value)))
	if ok == 0 {
		log.Fatalf("%s: %v", proc.Name, err)
	}
	return value
}

func ticks() int64 { return readCounter(counter) }

func elapsedNS(start int64) int64 {
	delta := ticks() - start
	return delta/frequency*1e9 + delta%frequency*1e9/frequency
}
