import { readFileSync } from "node:fs";
import { hrtime } from "node:process";
import { Command, Descriptor, Inspector, Schema } from "@typeonce/ritmo";

const limit = 1 << 21;

function readFixture(path) {
  const data = readFileSync(path);
  if (data.length < 16) throw new Error("invalid fixture length");
  const universe = data.readUInt32LE(0);
  const counts = [4, 8, 12].map(offset => data.readUInt32LE(offset));
  if (universe > limit || counts.some(n => n > universe) ||
      data.length !== 16 + 8 * (counts[0] + counts[1] + counts[2])) {
    throw new Error("invalid fixture header or payload length");
  }
  const seen = new Uint8Array(universe);
  let offset = 16;
  const columns = counts.map(count => {
    seen.fill(0);
    const entries = new Int32Array(count * 2);
    for (let i = 0; i < entries.length; i += 2, offset += 8) {
      const id = data.readUInt32LE(offset);
      const value = data.readInt32LE(offset + 4);
      if (id >= universe || seen[id]) throw new Error("invalid or duplicate entity ID");
      if (Math.abs(value) >= limit) throw new Error("component magnitude must be below 2^21");
      seen[id] = 1;
      entries[i] = id;
      entries[i + 1] = value;
    }
    return entries;
  });
  return { universe, columns };
}

function build({ universe, columns }) {
  const Original = Descriptor.TransientComponent(0)("Bench/Original");
  const X = Descriptor.TransientComponent(0)("Bench/X");
  const Y = Descriptor.TransientComponent(0)("Bench/Y");
  const Z = Descriptor.TransientComponent(0)("Bench/Z");
  const game = Schema.bind(Schema.fragment({ components: { Original, X, Y, Z } }), Schema.defineRoot("Bench"));
  const made = game.Runtime.make({ services: game.Runtime.services() });
  if (!made.ok) throw new Error("Ritmo runtime creation failed", { cause: made.error });
  const world = made.value;

  // 分批提交延迟命令，避免同时保留数百万条命令及其闭包。
  function apply(name, permission, count, write) {
    const size = 16384;
    let start = 0;
    const system = game.System(name, { commands: Command.allow(permission) }, ({ commands }) => {
      const end = Math.min(start + size, count);
      for (let i = start; i < end; i++) write(commands, i);
    });
    const schedule = game.Schedule(system, game.Schedule.applyDeferred());
    for (; start < count; start += size) {
      const result = world.tick(schedule);
      if (!result.ok) throw new Error(`Ritmo failed at ${name} offset ${start}`, { cause: result.error });
    }
  }

  const entities = new Uint32Array(universe);
  if (columns) {
    apply("Bench/Spawn", Command.spawns(Original), universe, (commands, id) => {
      entities[id] = commands.spawn(game.Command.spawn([Original, id]));
    });
    for (const [index, component] of [X, Y, Z].entries()) {
      const column = columns[index];
      apply(`Bench/Insert${index}`, Command.inserts(component), column.length / 2, (commands, i) => {
        commands.insert(entities[column[2 * i]], [component, column[2 * i + 1]]);
      });
    }
  } else {
    apply("Bench/Spawn", Command.spawns(Original, X, Y, Z), universe, (commands, id) => {
      entities[id] = commands.spawn(game.Command.spawn(
        [Original, id], [X, id % 251 + 1], [Y, id % 241 + 1], [Z, id % 239 + 1]));
    });
  }

  const all = game.Query({ selection: {
    original: game.Query.read(Original),
    x: game.Query.read(X),
    y: game.Query.read(Y),
    z: game.Query.read(Z),
  } });
  const countHits = game.Inspector("Bench/Count", { queries: { all } }, ({ queries }) => {
    let hits = 0;
    for (const { count } of queries.all.each()) hits += count;
    return hits;
  });
  const query = game.Inspector("Bench/Query", { queries: { all } }, ({ queries }) => {
    let total = 0n;
    for (const { count, original, x, y, z } of queries.all.each()) {
      // 各项绝对值小于 2^42 + 2^22，512 项仍可由 Number 精确表示。
      for (let start = 0; start < count; start += 512) {
        const end = Math.min(count, start + 512);
        let sum = 0;
        for (let i = start; i < end; i++) sum += x[i] * y[i] + z[i] + original[i] + 1;
        total += BigInt(sum);
      }
    }
    return total;
  });
  if (columns) return { world, countHits, query };
  return { world, countHits, query, game, entities, X, Z };
}

function mutation() {
  const { world, countHits, query, game, entities, X, Z } = build({ universe: 1 << 20 });
  let phase = 0;
  const edit = game.System("Bench/Edit", {
    queries: { values: game.Query({ selection: { x: game.Query.write(X) } }) },
    commands: Command.allow(Command.removes(Z), Command.inserts(Z)),
  }, ({ queries, commands }) => {
    const stride = phase === 0 ? 1 : 32768;
    for (let i = 0; i < 32; i++) {
      const id = 512 + stride * i;
      // remove 需要本次系统运行的查询匹配。X 在移除和恢复 Z 时始终存在。
      const match = queries.values.get(entities[id]);
      if (!match.ok) throw new Error(`missing X for ${id}`, { cause: match.error });
      if (phase < 2) {
        queries.values.write(match.value, "x", queries.values.read(match.value, "x") + 1);
      } else if (phase === 2) {
        commands.remove(match.value, Z);
      } else {
        commands.insert(match.value, [Z, id % 239 + 1]);
      }
    }
  });
  const schedule = game.Schedule(edit, game.Schedule.applyDeferred());
  for (let step = 0; step < 16; step++) {
    phase = step % 4;
    const start = hrtime.bigint();
    const result = world.tick(schedule);
    if (!result.ok) throw new Error(`Ritmo failed at step ${step}`, { cause: result.error });
    const writeNs = hrtime.bigint() - start;
    const batches = [1, 8, 64].map(k => {
      const before = hrtime.bigint();
      const checksum = batch(world, query, k);
      return [k, hrtime.bigint() - before, checksum];
    });
    const hits = Inspector.run(world, countHits);
    for (const [k, readNs, checksum] of batches)
      console.log(`Ritmo,${step},${k},${writeNs},0,${readNs},${hits},${checksum}`);
  }
}

function batch(world, query, iterations) {
  let checksum = 0n;
  for (let i = 0; i < iterations; i++) checksum += Inspector.run(world, query);
  return BigInt.asIntN(64, checksum);
}

const [, , path, text] = process.argv;
if (process.argv.length === 3 && path === "--mutation") {
  mutation();
} else {
  const iterations = Number(text);
  if (process.argv.length !== 4 || !/^\d+$/.test(text) || iterations < 1 || iterations > 4096) {
    throw new Error("usage: node main.mjs <fixture.bin> <iterations: 1..4096> | --mutation");
  }
  const fixture = readFixture(path);
  const start = hrtime.bigint();
  const { world, countHits, query } = build(fixture);
  const buildNs = hrtime.bigint() - start;
  const hits = Inspector.run(world, countHits);
  for (let i = 0; i < 3; i++) batch(world, query, iterations);
  for (let round = 0; round < 15; round++) {
    const before = hrtime.bigint();
    const checksum = batch(world, query, iterations);
    const batchNs = hrtime.bigint() - before;
    console.log(`Ritmo,${buildNs},${hits},${round},${batchNs},${iterations},${checksum}`);
  }
}
