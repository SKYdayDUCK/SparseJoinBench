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

func main() {
	log.SetFlags(0)
	if len(os.Args) != 3 {
		log.Fatal("usage: goke.exe <fixture.bin> <iterations>")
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
