package main

import (
	"bytes"
	"encoding/binary"
	"fmt"
	"log"
	"os"
	"strconv"
	"time"

	"github.com/kjkrol/goke/v3"
	"github.com/kjkrol/uid"
)

type entry struct {
	ID    int32
	Value int32
}

type velocity struct{ Value int32 }
type position struct{ Value int32 }
type health struct{ Value int32 }
type fixtureEntity struct{}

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

type join struct {
	q *goke.Query
	x goke.Comp[velocity]
	y goke.Comp[position]
	z goke.Comp[health]
}

//go:noinline
func (j *join) query() uint64 {
	var sum uint64
	j.q.All()
	for j.q.Next() {
		cur := j.q.Cursor()
		x, y, z := j.x.Slice(cur), j.y.Slice(cur), j.z.Slice(cur)
		for i, entity := range cur.IDs {
			sum += uint64(int64(x[i].Value)*int64(y[i].Value) + int64(z[i].Value) + int64(entity.Index()) + 1)
		}
	}
	return sum
}

func mutation() {
	const size = 1 << 20
	world := goke.New(goke.WithEntityCap(size))
	world.RegComp[velocity]()
	world.RegComp[position]()
	zID := world.RegComp[health]()
	ids := make([]uid.UID64, size)
	var j join
	var phase int
	system := world.RegSys(goke.SystemFn{
		OnInit: func(si *goke.SysInit) {
			var x goke.Comp[velocity]
			var y goke.Comp[position]
			var z goke.Comp[health]
			factory := si.NewFactory(&x, &y, &z)
			factory.Create(size)
			id := 0
			for factory.Next() {
				xs, ys, zs := x.Slice(&factory.Cursor), y.Slice(&factory.Cursor), z.Slice(&factory.Cursor)
				for i, entity := range factory.IDs {
					if entity.Index() != uint32(id) {
						log.Fatal("unexpected GOKe entity numbering")
					}
					ids[id] = entity
					xs[i].Value = int32(id%251 + 1)
					ys[i].Value = int32(id%241 + 1)
					zs[i].Value = int32(id%239 + 1)
					id++
				}
			}
			j.q = si.NewQueryBuilder(&j.x, &j.y, &j.z).Build()
		},
		OnUpdate: func(cb *goke.CmdBuf, _ time.Duration) {
			stride := 32768
			if phase == 0 {
				stride = 1
			}
			for i := 0; i < 32; i++ {
				id := 512 + stride*i
				switch phase {
				case 0, 1:
					if !j.q.Seek(ids[id]) {
						log.Fatal("missing GOKe entity")
					}
					j.x.At(j.q.Cursor()).Value++
				case 2:
					cb.RemoveCompOne(ids[id], zID)
				case 3:
					cb.AddOne(ids[id], zID, health{int32(id%239 + 1)})
				}
			}
		},
	})
	world.SetPlan(func(ctx goke.RunCtx, d time.Duration) {
		ctx.Run(system, d)
		// 结构变更在 Sync 后才可见，同步成本计入本步写入。
		if err := ctx.Sync(); err != nil {
			log.Fatal(err)
		}
	})
	batches := [...]int{1, 8, 64}
	for step := 0; step < 16; step++ {
		phase = step % 4
		start := ticks()
		world.Tick(0)
		writeNS := elapsedNS(start)
		var sums [3]uint64
		var readNS [3]int64
		for batch, k := range batches {
			start = ticks()
			for i := 0; i < k; i++ {
				sums[batch] += j.query()
			}
			readNS[batch] = elapsedNS(start)
		}
		hits := 0
		j.q.All()
		for j.q.Next() {
			hits += len(j.q.Cursor().IDs)
		}
		for batch, k := range batches {
			fmt.Printf("Goke,%d,%d,%d,0,%d,%d,%d\n", step, k, writeNS, readNS[batch], hits, int64(sums[batch]))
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
		log.Fatal("usage: goke.exe <fixture.bin> <iterations> | --mutation")
	}
	iterations, err := strconv.Atoi(os.Args[2])
	if err != nil || iterations < 1 || iterations > 4096 {
		log.Fatal("iterations must be an integer from 1 to 4096")
	}
	universe, columns := load(os.Args[1])
	start := ticks()
	world := goke.New(goke.WithEntityCap(int(universe)))
	world.RegComp[fixtureEntity]()
	a := world.RegComp[velocity]()
	b := world.RegComp[position]()
	c := world.RegComp[health]()
	var ids []uid.UID64
	var j join
	// Setup 在每个系统结束时同步命令，逐列按输入顺序写入。
	world.Setup(
		goke.SystemFn{OnInit: func(si *goke.SysInit) {
			// GOKe 3.10.0 的空原型未绑定 ID 分配器。零大小标签让工厂创建独立原型。
			ids = si.NewFactory(&goke.Comp[fixtureEntity]{}).SpawnAll(int(universe))
			for i, entity := range ids {
				if entity.Index() != uint32(i) {
					log.Fatal("unexpected GOKe entity numbering")
				}
			}
		}},
		goke.SystemFn{OnUpdate: func(cb *goke.CmdBuf, _ time.Duration) {
			for _, row := range columns[0] {
				cb.AddOne(ids[row.ID], a, velocity{row.Value})
			}
		}},
		goke.SystemFn{OnUpdate: func(cb *goke.CmdBuf, _ time.Duration) {
			for _, row := range columns[1] {
				cb.AddOne(ids[row.ID], b, position{row.Value})
			}
		}},
		goke.SystemFn{OnUpdate: func(cb *goke.CmdBuf, _ time.Duration) {
			for _, row := range columns[2] {
				cb.AddOne(ids[row.ID], c, health{row.Value})
			}
		}},
		goke.SystemFn{OnInit: func(si *goke.SysInit) {
			j.q = si.NewQueryBuilder(&j.x, &j.y, &j.z).Build()
		}},
	)
	buildNS := elapsedNS(start)
	hits := 0
	j.q.All()
	for j.q.Next() {
		hits += len(j.q.Cursor().IDs)
	}
	batch := func() int64 {
		var sum uint64
		for i := 0; i < iterations; i++ {
			sum += j.query()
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
		fmt.Printf("Goke,%d,%d,%d,%d,%d,%d\n", buildNS, hits, round, elapsed, iterations, checksum)
	}
}
