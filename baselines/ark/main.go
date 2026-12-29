package main

import (
	"bytes"
	"encoding/binary"
	"fmt"
	"log"
	"os"
	"strconv"

	"github.com/mlange-42/ark/ecs"
)

type entry struct {
	ID    int32
	Value int32
}

type velocity struct{ value int32 }
type position struct{ value int32 }
type health struct{ value int32 }

func load(path string) (int32, [3][]entry) {
	data, err := os.ReadFile(path)
	if err != nil {
		log.Fatal(err)
	}
	reader := bytes.NewReader(data)
	var header [4]int32
	if err := binary.Read(reader, binary.LittleEndian, &header); err != nil {
		log.Fatal("invalid fixture header: ", err)
	}
	universe := header[0]
	if universe < 0 || universe > 1<<21 {
		log.Fatal("invalid universe")
	}
	var columns [3][]entry
	for i, count := range header[1:] {
		if count < 0 || count > universe {
			log.Fatal("invalid column length")
		}
		columns[i] = make([]entry, count)
		if err := binary.Read(reader, binary.LittleEndian, columns[i]); err != nil {
			log.Fatal("truncated column: ", err)
		}
		seen := make([]bool, universe)
		for _, row := range columns[i] {
			if row.ID < 0 || row.ID >= universe || seen[row.ID] {
				log.Fatal("invalid or duplicate entity ID")
			}
			seen[row.ID] = true
		}
	}
	if reader.Len() != 0 {
		log.Fatal("trailing fixture data")
	}
	return universe, columns
}

// 每次调用都从 Ark 获取新迭代器，读取本次查询的实体和三列组件。
//go:noinline
func query(filter *ecs.Filter3[velocity, position, health], base uint32) uint64 {
	var sum uint64
	q := filter.Query()
	for q.NextTable() {
		entities := q.Entities()
		x, y, z := q.GetColumns()
		for i, entity := range entities {
			sum += uint64(int64(x[i].value)*int64(y[i].value) + int64(z[i].value) + int64(entity.ID()-base) + 1)
		}
	}
	return sum
}

func mutation() {
	const size = 1 << 20
	world := ecs.NewWorld()
	all := ecs.NewMap3[velocity, position, health](world)
	x := ecs.NewMap1[velocity](world)
	z := ecs.NewMap1[health](world)
	ids := make([]ecs.Entity, size)
	for id := range ids {
		ids[id] = all.NewEntity(&velocity{int32(id%251 + 1)}, &position{int32(id%241 + 1)}, &health{int32(id%239 + 1)})
		if ids[id].ID() != ids[0].ID()+uint32(id) {
			log.Fatal("unexpected Ark entity numbering")
		}
	}
	base := ids[0].ID()
	filter := ecs.NewFilter3[velocity, position, health](world).Register()
	batches := [...]int{1, 8, 64}
	for step := 0; step < 16; step++ {
		phase, stride := step%4, 32768
		if phase == 0 {
			stride = 1
		}
		start := ticks()
		for i := 0; i < 32; i++ {
			id := 512 + stride*i
			switch phase {
			case 0, 1:
				x.Get(ids[id]).value++
			case 2:
				z.Remove(ids[id])
			case 3:
				z.Add(ids[id], &health{int32(id%239 + 1)})
			}
		}
		writeNS := elapsedNS(start)
		var sums [3]uint64
		var readNS [3]int64
		for batch, k := range batches {
			start = ticks()
			for i := 0; i < k; i++ {
				sums[batch] += query(filter, base)
			}
			readNS[batch] = elapsedNS(start)
		}
		counter := filter.Query()
		hits := counter.Count()
		counter.Close()
		for batch, k := range batches {
			fmt.Printf("Ark,%d,%d,%d,0,%d,%d,%d\n", step, k, writeNS, readNS[batch], hits, int64(sums[batch]))
		}
	}
}

func main() {
	log.SetFlags(0)
	if len(os.Args) == 2 && os.Args[1] == "--mutation" {
		mutation()
		return
	}
	if len(os.Args) != 3 {
		log.Fatal("usage: ark.exe <fixture.bin> <iterations> | --mutation")
	}
	iterations, err := strconv.Atoi(os.Args[2])
	if err != nil || iterations < 1 || iterations > 4096 {
		log.Fatal("iterations must be an integer from 1 to 4096")
	}
	universe, columns := load(os.Args[1])
	start := ticks()
	world := ecs.NewWorld()
	a := ecs.NewMap1[velocity](world)
	b := ecs.NewMap1[position](world)
	c := ecs.NewMap1[health](world)
	ids := make([]ecs.Entity, universe)
	var base uint32
	for i := range ids {
		ids[i] = world.NewEntity()
		if i == 0 {
			base = ids[i].ID()
		}
		if ids[i].ID() != base+uint32(i) {
			log.Fatal("unexpected Ark entity numbering")
		}
	}
	for _, row := range columns[0] {
		a.Add(ids[row.ID], &velocity{row.Value})
	}
	for _, row := range columns[1] {
		b.Add(ids[row.ID], &position{row.Value})
	}
	for _, row := range columns[2] {
		c.Add(ids[row.ID], &health{row.Value})
	}
	filter := ecs.NewFilter3[velocity, position, health](world).Register()
	buildNS := elapsedNS(start)
	counter := filter.Query()
	hits := counter.Count()
	counter.Close()
	batch := func() int64 {
		var sum uint64
		for i := 0; i < iterations; i++ {
			sum += query(filter, base)
		}
		return int64(sum)
	}
	for i := 0; i < 3; i++ {
		batch()
	}
	for round := 0; round < 15; round++ {
		before := ticks()
		checksum := batch()
		elapsed := elapsedNS(before)
		fmt.Printf("Ark,%d,%d,%d,%d,%d,%d\n", buildNS, hits, round, elapsed, iterations, checksum)
	}
}
