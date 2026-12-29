use rayon::iter::ParallelIterator;
use shipyard::{Component, EntitiesViewMut, IntoIter, View, ViewMut, World};
use std::{env, error::Error, fs, hint::black_box, time::Instant};

#[derive(Component)]
struct Velocity(i32);
#[derive(Component)]
struct Position(i32);
#[derive(Component)]
struct Health(i32);

fn main() -> Result<(), Box<dyn Error>> {
    let args: Vec<_> = env::args_os().collect();
    if args.len() != 2 {
        return Err("usage: shipyard-bench.exe <fixture.bin>".into());
    }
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
    let world = World::new();
    let mut ids = Vec::with_capacity(universe);
    {
        let (mut entities, mut a, mut b, mut c) = world.borrow::<(
            EntitiesViewMut, ViewMut<Velocity>, ViewMut<Position>, ViewMut<Health>,
        )>()?;
        for id in 0..universe {
            let entity = entities.add_entity((), ());
            if entity.index() as usize != id {
                return Err("unexpected Shipyard entity numbering".into());
            }
            ids.push(entity);
        }
        for &(id, value) in &columns[0] {
            entities.add_component(ids[id], &mut a, Velocity(value));
        }
        for &(id, value) in &columns[1] {
            entities.add_component(ids[id], &mut b, Position(value));
        }
        for &(id, value) in &columns[2] {
            entities.add_component(ids[id], &mut c, Health(value));
        }
    }
    let build_ns = start.elapsed().as_nanos();
    let (a, b, c) = world.borrow::<(View<Velocity>, View<Position>, View<Health>)>()?;
    let hits = (&a, &b, &c).par_iter().count();
    let query = || {
        black_box((&a, &b, &c))
            .par_iter()
            .with_id()
            .map(|(entity, (x, y, z))| {
                i64::from(x.0) * i64::from(y.0) + i64::from(z.0) + entity.index() as i64 + 1
            })
            .reduce(|| 0i64, i64::wrapping_add)
    };
    for _ in 0..3 {
        black_box(query());
    }
    for round in 0..15 {
        let before = Instant::now();
        let checksum = black_box(query());
        let query_ns = before.elapsed().as_nanos();
        println!("Shipyard,{build_ns},{hits},{round},{query_ns},{checksum}");
    }
    Ok(())
}
