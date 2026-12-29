use rayon::prelude::*;
use specs::{Builder, Component, DenseVecStorage, Entity, Join, ParJoin, World, WorldExt};
use std::{env, error::Error, fs, hint::black_box, time::Instant};

struct Velocity(i32);
struct Position(i32);
struct Health(i32);

impl Component for Velocity {
    type Storage = DenseVecStorage<Self>;
}
impl Component for Position {
    type Storage = DenseVecStorage<Self>;
}
impl Component for Health {
    type Storage = DenseVecStorage<Self>;
}

fn main() -> Result<(), Box<dyn Error>> {
    let args: Vec<_> = env::args_os().collect();
    let (engine, parallel) = match (args.len(), args.get(2).and_then(|s| s.to_str())) {
        (3, Some("join")) => ("SpecsJoin", false),
        (3, Some("par_join")) => ("SpecsParJoin", true),
        _ => return Err("usage: specs-bench.exe <fixture.bin> <join|par_join>".into()),
    };
    let data = fs::read(&args[1])?;
    if data.len() < 16 || data.len() % 4 != 0 {
        return Err("invalid fixture length".into());
    }
    let mut words = data.chunks_exact(4).map(|b| i32::from_le_bytes(b.try_into().unwrap()));
    let universe = words.next().unwrap() as usize;
    let counts = [(); 3].map(|_| words.next().unwrap() as usize);
    if universe > (1 << 21) || counts.iter().any(|&n| n > universe)
        || words.len() != 2 * counts.iter().sum::<usize>()
    {
        return Err("invalid fixture header or payload length".into());
    }
    let mut columns = [Vec::new(), Vec::new(), Vec::new()];
    for (column, count) in columns.iter_mut().zip(counts) {
        let mut seen = vec![false; universe];
        column.reserve(count);
        for _ in 0..count {
            let id = words.next().unwrap() as usize;
            if id >= universe || seen[id] {
                return Err("invalid or duplicate entity ID".into());
            }
            seen[id] = true;
            column.push((id, words.next().unwrap()));
        }
    }

    let start = Instant::now();
    let mut world = World::new();
    world.register::<Velocity>();
    world.register::<Position>();
    world.register::<Health>();
    let mut ids = Vec::with_capacity(universe);
    for id in 0..universe {
        let entity = world.create_entity().build();
        if entity.id() as usize != id {
            return Err("unexpected Specs entity numbering".into());
        }
        ids.push(entity);
    }
    {
        let mut a = world.write_storage::<Velocity>();
        let mut b = world.write_storage::<Position>();
        let mut c = world.write_storage::<Health>();
        for &(id, value) in &columns[0] {
            a.insert(ids[id], Velocity(value))?;
        }
        for &(id, value) in &columns[1] {
            b.insert(ids[id], Position(value))?;
        }
        for &(id, value) in &columns[2] {
            c.insert(ids[id], Health(value))?;
        }
    }
    let build_ns = start.elapsed().as_nanos();
    let entities = world.entities();
    let a = world.read_storage::<Velocity>();
    let b = world.read_storage::<Position>();
    let c = world.read_storage::<Health>();
    let hits = (&entities, &a, &b, &c).join().count();
    let query = || {
        let input = black_box((&entities, &a, &b, &c));
        let value = |(e, x, y, z): (Entity, &Velocity, &Position, &Health)| {
            i64::from(x.0) * i64::from(y.0) + i64::from(z.0) + i64::from(e.id()) + 1
        };
        if parallel {
            input.par_join().map(value).sum::<i64>()
        } else {
            input.join().map(value).sum::<i64>()
        }
    };
    for _ in 0..3 {
        black_box(query());
    }
    for round in 0..15 {
        let before = Instant::now();
        let checksum = black_box(query());
        let query_ns = before.elapsed().as_nanos();
        println!("{engine},{build_ns},{hits},{round},{query_ns},{checksum}");
    }
    Ok(())
}
